using System.Net;

namespace UsageMonitor;

internal static class ServiceConnectionChecks
{
    private sealed class Handler : HttpMessageHandler
    {
        public int Calls;
        public Func<CancellationToken, Task<HttpResponseMessage>> Reply = _ => Task.FromResult(Response());
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        { Calls++; return Reply(cancellation); }
    }

    private static HttpResponseMessage Response() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("{\"five_hour\":{\"utilization\":29,\"resets_at\":null},\"seven_day\":null}")
    };

    internal static void Run(string directory, Action<bool, string> assert)
    {
        var fixture = Path.Combine(directory, "서비스 연결 합성 검증");
        Directory.CreateDirectory(fixture);
        string settingsFile = Path.Combine(fixture, "settings.json");
        var settings = new MonitorSettings { CodexEnabled = false, ClaudeEnabled = true };
        settings.Save(settingsFile);
        var restored = MonitorSettings.Load(settingsFile);
        assert(!restored.CodexEnabled && restored.ClaudeEnabled, "서비스별 활성화 선택을 파일에 저장하고 복원");
        File.WriteAllText(settingsFile, "invalid json");
        restored = MonitorSettings.Load(settingsFile);
        assert(restored.CodexEnabled && restored.ClaudeEnabled, "손상된 설정은 기본값으로 복구");
        File.WriteAllText(settingsFile, "{\"ClaudeEnabled\":false}");
        restored = MonitorSettings.Load(settingsFile);
        assert(restored.CodexEnabled && !restored.ClaudeEnabled, "일부 설정만 있어도 나머지 서비스 기본 활성화 유지");

        var handler = new Handler();
        using var http = new HttpClient(handler);
        using var source = new UsageSource(true, http, fixture, () => new ClaudeDesktopCredential { Bearer = "synthetic-desktop" });
        source.SetEnabled(false);
        source.TickAsync(true).GetAwaiter().GetResult();
        assert(handler.Calls == 0 && source.Data is null && !source.Failed && source.Status == "비활성", "비활성 서비스는 강제 갱신에도 인증·API 조회 중지");
        source.SetEnabled(true);
        source.TickAsync().GetAwaiter().GetResult();
        assert(handler.Calls == 1 && source.Data?.FiveHour?.Remaining == 71, "다시 활성화하면 기존 로그인으로 즉시 조회");
        source.SetConnecting(true);
        source.TickAsync(true).GetAwaiter().GetResult();
        assert(handler.Calls == 1 && source.Data is null && source.Connecting, "수동 로그인 중에는 기존 계정 수치와 자동 조회 중지");
        source.SetConnecting(false);
        source.TickAsync(true).GetAwaiter().GetResult();
        string connectedStatus = source.Status;
        source.SetConnecting(false);
        assert(handler.Calls == 2 && !source.Failed && source.Status == connectedStatus, "로그인 완료 후 조회 복구 및 중복 종료 처리로 상태 덮어쓰기 방지");

        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var arrived = new ManualResetEventSlim();
        bool cancelled = false;
        handler.Reply = token => { token.Register(() => cancelled = true); arrived.Set(); return pending.Task; };
        Task request = source.TickAsync(true);
        assert(arrived.Wait(TimeSpan.FromSeconds(3)), "비동기 인증 이후 합성 HTTP 요청 도착 확인");
        source.SetEnabled(false);
        source.SetEnabled(true);
        pending.SetResult(Response());
        request.GetAwaiter().GetResult();
        assert(cancelled && source.Data is null && !source.Failed && source.Status == "연결 중", "조회 도중 껐다 켜도 이전 응답이 새 활성 상태를 덮어쓰지 않음");
        handler.Reply = _ => Task.FromResult(Response());
        source.TickAsync().GetAwaiter().GetResult();
        assert(source.Data is not null && !source.Failed, "취소된 조회 이후 다음 자동 조회 정상 복구");
        using var codex = new UsageSource(false, http);
        codex.SetEnabled(false);
        int before = handler.Calls;
        codex.TickAsync(true).GetAwaiter().GetResult();
        assert(handler.Calls == before && source.Enabled && source.Data is not null, "Codex만 꺼도 Claude 활성 상태와 사용량 유지");

        var home = Path.Combine(fixture, "home");
        var roaming = Path.Combine(fixture, "roaming");
        var bin = Path.Combine(fixture, "tools with spaces & symbols");
        Directory.CreateDirectory(bin);
        string executable = Path.Combine(bin, "codex.exe");
        File.WriteAllBytes(executable, Array.Empty<byte>());
        var command = OfficialLogin.FindCommand(false, new[] { bin }, home, roaming)!;
        var start = OfficialLogin.CreateStartInfo(command, home);
        assert(start.FileName == executable && !start.UseShellExecute && start.CreateNoWindow && start.RedirectStandardError,
            "공백·특수문자 경로의 공식 실행 파일을 셸 없이 숨김 실행");
        assert(start.ArgumentList.SequenceEqual(new[] { "-c", "cli_auth_credentials_store=\"file\"", "login" }), "Codex는 파일 저장 설정과 로그인 명령만 실행");
        File.WriteAllBytes(Path.Combine(bin, "claude.exe"), Array.Empty<byte>());
        command = OfficialLogin.FindCommand(true, new[] { bin }, home, roaming)!;
        assert(command.Arguments.SequenceEqual(new[] { "auth", "login" }), "Claude는 로그인 전용 명령만 실행");
        assert(OfficialLogin.FindCommand(false, Array.Empty<string>(), home, roaming) is null, "미설치 상태에서 임의 명령 실행 없이 미발견 반환");
        assert(OfficialLogin.ParseLoginUrl("https://auth.openai.com/oauth/authorize?state=synthetic") is not null &&
            OfficialLogin.ParseLoginUrl("https://claude.com/cai/oauth/authorize?state=synthetic") is not null, "공식 브라우저 로그인 URL만 인식");
        assert(OfficialLogin.ParseLoginUrl("https://auth.openai.com.attacker.example/oauth/authorize") is null &&
            OfficialLogin.ParseLoginUrl("https://attacker@auth.openai.com/oauth/authorize") is null &&
            OfficialLogin.ParseLoginUrl("http://auth.openai.com/oauth/authorize") is null &&
            OfficialLogin.ParseLoginUrl("https://auth.openai.com/oauth/token?access_token=synthetic") is null,
            "위조 도메인·사용자정보·HTTP·토큰 응답 URL을 로그인 링크로 사용하지 않음");
        CheckLoginProcess(assert);
    }

    private static void CheckLoginProcess(Action<bool, string> assert)
    {
        string shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        const string output = "[Console]::Out.WriteLine('https://auth.openai.com/oauth/authorize?state=synthetic');";
        var command = new OfficialLogin.LoginCommand(shell, new[] { "-NoProfile", "-NonInteractive", "-Command", output + "exit 0" });
        using (var login = new OfficialLogin())
        {
            int observed = 0;
            bool success = login.RunCommandAsync(command, _ => observed++, CancellationToken.None).GetAwaiter().GetResult();
            assert(success && observed == 1, "모의 로그인 프로세스 출력에서 공식 URL을 감지하고 정상 종료 처리");
        }
        command = new OfficialLogin.LoginCommand(shell, new[] { "-NoProfile", "-NonInteractive", "-Command", output + "Start-Sleep -Seconds 30" });
        foreach (bool dispose in new[] { false, true })
        {
            using var login = new OfficialLogin();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<bool> running = login.RunCommandAsync(command, _ => ready.TrySetResult(true), cancellation.Token);
            bool started = ready.Task.Wait(8000);
            if (dispose) login.Dispose();
            else cancellation.Cancel();
            bool cancelled = false;
            try { running.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { cancelled = true; }
            assert(started && cancelled, dispose ? "연결 창 종료 시 자신이 시작한 로그인 프로세스 취소·종료" : "로그인 취소 시 자신이 시작한 프로세스 취소·종료");
        }
    }

    internal static void RunVisual(string directory, Action<bool, string> assert)
    {
        using var codex = new UsageSource(false);
        using var claude = new UsageSource(true);
        using var monitor = new MonitorForm(codex, claude, false);
        monitor.Opacity = 0;
        monitor.Show();
        Application.DoEvents();
        var original = monitor.ClientSize;
        var menu = monitor.ButtonBounds(8);
        IntPtr point = (IntPtr)(((int)(menu.Y + menu.Height / 2) << 16) | (int)(menu.X + menu.Width / 2));
        MonitorForm.SendMessage(monitor.Handle, 0x201, (IntPtr)1, point);
        assert(monitor.ToolsExpanded && monitor.ClientSize.Width == original.Width + 94 && monitor.ClientSize.Height == original.Height,
            "실제 메뉴 버튼 클릭으로 창 높이 유지하며 조작 목록 펼치기");
        menu = monitor.ButtonBounds(8);
        point = (IntPtr)(((int)(menu.Y + menu.Height / 2) << 16) | (int)(menu.X + menu.Width / 2));
        MonitorForm.SendMessage(monitor.Handle, 0x201, (IntPtr)1, point);
        assert(!monitor.ToolsExpanded && monitor.ClientSize == original, "같은 메뉴 버튼을 다시 누르면 목록 접기 및 원래 크기 복원");
        using var dialog = new ConnectionForm(codex, claude, monitor.SetServiceEnabled) { Opacity = 0 };
        dialog.Show();
        Application.DoEvents();
        var layout = dialog.Controls.OfType<TableLayoutPanel>().Single();
        var checks = layout.Controls.OfType<CheckBox>().ToArray();
        var loginButtons = layout.Controls.OfType<Button>().Where(button => button.Text == "브라우저 로그인").ToArray();
        assert(checks.Length == 2 && checks.All(check => check.Checked) && loginButtons.Length == 2 && loginButtons.All(button => button.Enabled),
            "연결 관리에 두 서비스 선택과 브라우저 로그인 버튼 표시");
        checks.Single(check => check.Text == "Claude").Checked = false;
        assert(codex.Enabled && !claude.Enabled && loginButtons.Count(button => button.Enabled) == 1,
            "화면에서 Claude만 비활성화하면 해당 로그인 버튼과 조회만 중지");
        assert(monitor.DesignSize == new Size(530, 50) && monitor.ClientSize == new Size(530, 50), "Claude를 끄면 해당 칸이 사라지고 Codex 한 칸으로 창 축소");
        checks.Single(check => check.Text == "Codex").Checked = false;
        assert(!codex.Enabled && !claude.Enabled && loginButtons.All(button => !button.Enabled), "두 서비스 모두 비활성화 허용");
        assert(monitor.DesignSize == new Size(290, 50) && MonitorForm.WithinDesktop(monitor.Bounds), "두 서비스가 꺼져도 작은 안내와 메뉴를 화면 안에 유지");
        using (var screenshot = new Bitmap(monitor.Width, monitor.Height))
        {
            monitor.DrawToBitmap(screenshot, new Rectangle(Point.Empty, monitor.Size));
            screenshot.Save(Path.Combine(directory, "두 서비스 비활성.png"));
        }
        checks.Single(check => check.Text == "Claude").Checked = true;
        assert(!codex.Enabled && claude.Enabled && loginButtons.Count(button => button.Enabled) == 1, "화면에서 Claude만 다시 활성화 가능");
        assert(monitor.DesignSize == new Size(530, 50) && monitor.ClientSize == new Size(530, 50), "Codex가 꺼져 있으면 Claude만 한 칸으로 표시");
        using (var screenshot = new Bitmap(monitor.Width, monitor.Height))
        {
            monitor.DrawToBitmap(screenshot, new Rectangle(Point.Empty, monitor.Size));
            screenshot.Save(Path.Combine(directory, "Claude만 표시.png"));
        }
        monitor.ToggleLayout();
        assert(monitor.DesignSize == new Size(530, 50), "세로 모드에서도 서비스가 하나면 한 줄 높이 유지");
        checks.Single(check => check.Text == "Codex").Checked = true;
        assert(monitor.DesignSize == new Size(530, 100), "세로 모드에서 두 번째 서비스를 켜면 두 줄로 확장");
        monitor.SetServiceEnabled(codex, false);
        assert(monitor.DesignSize == new Size(530, 50), "세로 모드에서 서비스 하나를 끄면 빈 줄 제거");
        monitor.ClientSize = new Size(424, 40);
        monitor.ToggleTools();
        assert(monitor.ClientSize == new Size(499, 40), "작게 조절한 단일 서비스 창에서도 배율 유지하며 메뉴 펼치기");
        monitor.ToggleTools();
        assert(monitor.ClientSize == new Size(424, 40), "메뉴를 접으면 기존 축소 배율과 높이 복원");
        using (var screenshot = new Bitmap(dialog.Width, dialog.Height))
        {
            dialog.DrawToBitmap(screenshot, new Rectangle(Point.Empty, dialog.Size));
            screenshot.Save(Path.Combine(directory, "서비스 연결 관리.png"));
        }
        dialog.Close();
    }

    private sealed class AccountHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            string? token = request.Headers.Authorization?.Parameter;
            string At(double hours) => DateTimeOffset.UtcNow.AddHours(hours).ToString("o");
            string body = token == "synthetic-team-token"
                ? "{\"five_hour\":{\"utilization\":35,\"resets_at\":\"" + At(2.5) + "\"},\"seven_day\":{\"utilization\":62,\"resets_at\":\"" + At(51) + "\"},\"subscription_type\":\"team\"}"
                : "{\"five_hour\":{\"utilization\":12,\"resets_at\":\"" + At(4.2) + "\"},\"seven_day\":{\"utilization\":48,\"resets_at\":\"" + At(99) + "\"},\"subscription_type\":\"max\",\"limits\":[{\"kind\":\"weekly_scoped\",\"group\":\"weekly\",\"percent\":5,\"percent_precise\":4.9,\"resets_at\":\"" + At(115) + "\",\"scope\":{\"model\":{\"id\":null,\"display_name\":\"Fable\"},\"surface\":null},\"is_active\":false}]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private static void WriteAccount(string file, string organizationName, string displayName, string accountUuid, string organizationUuid) =>
        File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new
        {
            numStartups = 3,
            projects = new { synthetic = new { allowedTools = Array.Empty<string>() } },
            oauthAccount = new { accountUuid, emailAddress = "synthetic.user@example.invalid", organizationUuid, organizationName, displayName }
        }));

    /// <summary>Several Claude Code folders: panels, layout, per-account toggles and live labels, all on synthetic fixtures.</summary>
    internal static void RunClaudeAccounts(string directory, Action<bool, string> assert)
    {
        var fixture = Path.Combine(directory, "Claude 다중 계정 합성 검증");
        if (Directory.Exists(fixture)) Directory.Delete(fixture, true);
        string home = Path.Combine(fixture, "home"), singleHome = Path.Combine(fixture, "single-home");
        foreach (var folder in new[] { Path.Combine(home, ".claude"), Path.Combine(home, ".claude-sky"), Path.Combine(singleHome, ".claude") })
            Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(home, ".claude", ".credentials.json"), "{\"claudeAiOauth\":{\"accessToken\":\"synthetic-team-token\"}}");
        File.WriteAllText(Path.Combine(home, ".claude-sky", ".credentials.json"), "{\"claudeAiOauth\":{\"accessToken\":\"synthetic-personal-token\"}}");
        File.WriteAllText(Path.Combine(singleHome, ".claude", ".credentials.json"), "{\"claudeAiOauth\":{\"accessToken\":\"synthetic-team-token\"}}");
        WriteAccount(Path.Combine(home, ".claude.json"), "Synth Team", "Team Tester", "00000000-0000-4000-8000-000000000001", "00000000-0000-4000-8000-0000000000a1");
        WriteAccount(Path.Combine(home, ".claude-sky", ".claude.json"), "synthetic.user@example.invalid's Organization", "Sky",
            "00000000-0000-4000-8000-000000000002", "00000000-0000-4000-8000-0000000000a2");
        using var http = new HttpClient(new AccountHandler());
        Func<string, CancellationToken, Task> noRenewal = (_, _) => Task.CompletedTask;

        // One logged-in folder: identical single Claude panel.
        var (single, singleSet) = ClaudeAccounts.CreateSources(ClaudeAccounts.Discover(singleHome, null), () => null, http, noRenewal);
        using (var codex = new UsageSource(false, http))
        using (var form = new MonitorForm(codex, single[0], false, new MonitorSettings { ClaudeAccounts = new() { ["team"] = false } }))
        {
            form.CreateTray();
            assert(singleSet is null && single.Length == 1 && single[0].AccountLabel is null && single[0].DisplayName == "Claude" && single[0].Enabled,
                "Claude 계정 폴더가 하나면 계정 표시 없이 기존 Claude 한 칸·ClaudeEnabled 사용");
            assert(form.DesignSize == new Size(1030, 50) && form.TrayServiceTexts.SequenceEqual(new[] { "Codex 활성화", "Claude 활성화" }),
                "단일 계정의 창 크기와 트레이 활성화 항목은 기존과 동일");
        }
        foreach (var source in single) source.Dispose();

        var accounts = ClaudeAccounts.Discover(home, null);
        var (claudes, set) = ClaudeAccounts.CreateSources(accounts, () => null, http, noRenewal, debounce: TimeSpan.Zero);
        using var accountSet = set;
        try
        {
            assert(claudes.Length == 2 && claudes[0].DisplayName == "Claude · Synth Team" && claudes[1].DisplayName == "Claude · Sky" &&
                claudes.All(source => !source.DisplayName.Contains('@')), "두 계정 폴더는 조직명·표시 이름 기반 라벨로 구분하고 이메일은 표시하지 않음");
            // Ticks run without the UI synchronization context; both accounts read their own synthetic login.
            Task.Run(() => Task.WhenAll(claudes.Select(source => source.TickAsync(true)))).GetAwaiter().GetResult();
            assert(claudes.All(source => !source.Failed && source.Data is not null) && claudes[0].Data!.FiveHour!.Remaining == 65 &&
                claudes[1].Data!.FiveHour!.Remaining == 88, "두 계정이 각자의 인증으로 별도 사용량 조회");
            assert(claudes[0].Data!.ScopedWeekly.Count == 0 && claudes[1].Data!.ScopedWeekly is [{ Label: "Fable" } fable] && Math.Abs(fable.Quota.Remaining - 95.1) < 1e-9,
                "모델별 주간 한도(Fable)는 제공한 계정에만 저장");
            // Real path: claude-dashboard's status-line cache (no `limits`) is newer than the API data and replaces the snapshot.
            string dashboard = Path.Combine(home, ".cache", "claude-dashboard");
            Directory.CreateDirectory(dashboard);
            claudes[1].DashboardHome = home;
            Task.Run(() => claudes[1].TickAsync(true)).GetAwaiter().GetResult();
            string cacheId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("synthetic-personal-token")))[..16].ToLowerInvariant();
            File.WriteAllText(Path.Combine(dashboard, "cache-" + cacheId + ".json"),
                "{\"data\":{\"five_hour\":{\"utilization\":20,\"resets_at\":\"" + DateTimeOffset.UtcNow.AddHours(2).ToString("O") +
                "\"},\"seven_day\":{\"utilization\":30,\"resets_at\":\"" + DateTimeOffset.UtcNow.AddDays(3).ToString("O") +
                "\"},\"seven_day_fable\":{\"utilization\":7,\"resets_at\":\"" + DateTimeOffset.UtcNow.AddDays(3).ToString("O") +
                "\"}},\"timestamp\":" + DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds() + "}");
            Task.Run(() => claudes[1].TickAsync(false)).GetAwaiter().GetResult();
            assert(claudes[1].Data!.FiveHour!.Remaining == 80 && claudes[1].Data!.ScopedWeekly is [{ Label: "Fable" }],
                "claude-dashboard 캐시로 갱신돼도 모델별 주간 한도(Fable) 줄 유지");
            var settings = new MonitorSettings();
            using var codex = new UsageSource(false, http);
            using var form = new MonitorForm(codex, claudes[0], false, settings, additionalClaude: claudes.Skip(1).ToArray());
            form.Opacity = 0;
            form.Show();
            Application.DoEvents();
            void Capture(string name)
            {
                form.ClientSize = form.DesignSize;
                using var image = new Bitmap(form.ClientSize.Width, form.ClientSize.Height);
                form.DrawToBitmap(image, new Rectangle(Point.Empty, form.ClientSize));
                image.Save(Path.Combine(directory, name));
            }
            assert(form.DesignSize == new Size(500 * 3 + 30, 50), "두 Claude 계정 가로 배치: 서비스 칸 너비 합만큼 확장");
            Capture("Claude 2계정 가로.png");
            form.ToggleLayout();
            assert(form.DesignSize == new Size(530, 50 * 3), "두 Claude 계정 세로 배치: 칸 수만큼 줄 높이 확장");
            Capture("Claude 2계정 세로.png");
            using (var image = new Bitmap(form.ClientSize.Width, form.ClientSize.Height))
            {
                form.DrawToBitmap(image, new Rectangle(Point.Empty, form.ClientSize));
                // Weekly column outline rows: count outline-colored pixels on a row of the right half of the panel.
                // (DrawToBitmap renders the half-pixel outline as two blended rows.)
                int Outline(int row) => Enumerable.Range(290, 190).Count(px => image.GetPixel(px, row) is { R: 87, G: 96, B: 110 } or { R: 82, G: 91, B: 104 });
                assert(Outline(50 + 31) > 150 && Outline(50 + 40) > 150 && Outline(50 + 17) < 20,
                    "Fable 없는 계정의 주간 게이지는 기존 위치(한 막대) 그대로");
                assert(new[] { 19, 25, 40, 46 }.All(row => Outline(100 + row) > 150) && Outline(100 + 32) < 20 && Outline(100 + 48) < 20 && Outline(100 + 17) < 20,
                    "Fable 있는 계정은 주간·Fable 두 막대가 마지막 줄 안에 잘림 없이 위아래로 표시");
            }
            form.ToggleLayout();
            form.CreateTray();
            assert(form.TrayServiceTexts.SequenceEqual(new[] { "Codex 활성화", "Claude · Synth Team 활성화", "Claude · Sky 활성화" }),
                "트레이에 계정별 Claude 활성화 항목 표시");

            using var dialog = new ConnectionForm(new[] { codex }.Concat(claudes), form.SetServiceEnabled) { Opacity = 0 };
            dialog.Show();
            Application.DoEvents();
            var checks = dialog.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<CheckBox>().ToArray();
            assert(checks.Select(check => check.Text).SequenceEqual(new[] { "Codex", "Claude · Synth Team", "Claude · Sky" }), "정보 창에 계정별 Claude 행 표시");
            checks[2].Checked = false;
            assert(claudes[0].Enabled && !claudes[1].Enabled && claudes[0].Data is not null && form.DesignSize == new Size(1030, 50),
                "정보 창에서 한 계정만 끄면 그 칸만 사라지고 다른 계정 표시 유지");
            assert(settings.ClaudeEnabled && settings.ClaudeAccounts?["personal"] == false && !settings.ClaudeAccounts.ContainsKey("team"),
                "계정 활성화는 폴더 키로 저장하고 기존 ClaudeEnabled는 변경하지 않음");
            string settingsFile = Path.Combine(fixture, "settings.json");
            settings.Save(settingsFile);
            var restored = MonitorSettings.Load(settingsFile);
            assert(restored.IsClaudeAccountEnabled("team") && !restored.IsClaudeAccountEnabled("personal"), "계정별 활성화 설정 저장·복원");
            using (var otherCodex = new UsageSource(false, http))
            using (var reopened = new MonitorForm(otherCodex, claudes[0], false, restored, additionalClaude: claudes.Skip(1).ToArray()))
                assert(claudes[0].Enabled && !claudes[1].Enabled && reopened.DesignSize == new Size(1030, 50), "복원한 설정으로 꺼진 계정 칸 없이 시작");
            form.ClickTrayService(2);
            assert(claudes[1].Enabled && settings.ClaudeAccounts!["personal"], "트레이 항목으로 해당 계정만 다시 켜기");
            form.ClickTrayService(1);
            assert(!claudes[0].Enabled && claudes[1].Enabled && form.DesignSize == new Size(1030, 50), "트레이 항목으로 다른 계정만 끄기");
            form.ClickTrayService(1);
            File.WriteAllText(settingsFile, "{\"ClaudeEnabled\":false,\"CodexEnabled\":true}");
            restored = MonitorSettings.Load(settingsFile);
            assert(restored.ClaudeAccounts is null && !restored.IsClaudeAccountEnabled("team") && !restored.IsClaudeAccountEnabled("personal"),
                "계정별 설정이 없는 기존 설정 파일은 ClaudeEnabled를 기본값으로 사용");

            // Logging another account into the team folder updates the label everywhere without a restart.
            WriteAccount(Path.Combine(home, ".claude.json"), "Renamed Org", "Other", "00000000-0000-4000-8000-000000000003", "00000000-0000-4000-8000-0000000000a3");
            assert(SpinWait.SpinUntil(() => set!.Dirty, 5000), "계정 설정 파일 변경 감지");
            var refresh = set!.RefreshIfDirtyAsync();
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (!refresh.IsCompleted && waited.ElapsedMilliseconds < 5000) Application.DoEvents();
            Application.DoEvents();
            assert(claudes[0].DisplayName == "Claude · Renamed Org" && form.TrayServiceTexts[1] == "Claude · Renamed Org 활성화" &&
                checks[1].Text == "Claude · Renamed Org", "계정 변경 후 패널·트레이·정보 창 라벨 갱신");
            Capture("Claude 2계정 라벨 갱신.png");
            dialog.Close();
        }
        finally { foreach (var source in claudes) source.Dispose(); }
    }
}
