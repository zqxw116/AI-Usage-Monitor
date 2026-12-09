using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UsageMonitor;

internal static class Program
{
    private const string Account = "b91a030a-82bb-4484-940b-86e2d945e905";
    private const string Organization = "b7ee2e9a-2e56-4859-90f2-758a86b47701";
    private static int failed, passed;

    private static void Check(bool value, string name)
    {
        if (value) passed++; else failed++;
        Console.WriteLine((value ? "PASS " : "FAIL ") + name);
    }

    private static int Main()
    {
        string root = Path.Combine(Path.GetTempPath(), "AIUsageMonitor-auth-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            CheckDesktopPriority(root);
            CheckDesktopPlansAsync(root).GetAwaiter().GetResult();
            CheckAccounts(Path.Combine(root, "accounts"));
            ClaudeConnectionChecks.Run(Path.Combine(root, "legacy"), Check);
            string key = "acct:" + Account + "|9d1c250a-e61b-44d9-88ed-5944d1962f5e:" + Organization + ":https://api.anthropic.com:";
            var entries = new Dictionary<string, object?>
            {
                [key + "user:inference user:profile user:file_upload"] = new { token = "synthetic-sign-in", expiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds() }
            };
            using (var cache = JsonDocument.Parse(JsonSerializer.Serialize(entries)))
                Check(ClaudeDesktopAuth.ParseTokenCache(cache.RootElement, Account, Organization, DateTimeOffset.UtcNow) == "synthetic-sign-in",
                    "최신 Desktop의 순서가 다른 동일 OAuth 스코프 허용");
            entries[key + "user:inference user:profile user:file_upload unexpected:scope"] = entries.Values.First();
            entries.Remove(key + "user:inference user:profile user:file_upload");
            using (var cache = JsonDocument.Parse(JsonSerializer.Serialize(entries)))
                Check(ClaudeDesktopAuth.ParseTokenCache(cache.RootElement, Account, Organization, DateTimeOffset.UtcNow) is null,
                    "예상하지 않은 OAuth 권한은 계속 거부");

            string profile = Path.Combine(root, "desktop");
            WriteProfile(profile);
            Check(ReadProfile(profile)?.Bearer == "synthetic-profile-token", "쿠키 파일이 없어도 유효한 독립 앱 OAuth 인증 사용");
            using (var writer = new FileStream(Path.Combine(profile, "config.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
                Check(ReadProfile(profile)?.Bearer == "synthetic-profile-token", "실행 중인 앱이 설정 파일을 쓰기용으로 열어도 인증 읽기 허용");
            File.WriteAllText(Path.Combine(profile, "Cookies"), "synthetic invalid database");
            Check(ReadProfile(profile)?.Bearer == "synthetic-profile-token", "쿠키 조회 형식 오류가 유효한 앱 OAuth를 차단하지 않음");
            CheckRecovery(root, profile);
            File.WriteAllText(Path.Combine(profile, "config.json"), "{\"lastKnownAccountUuid\":\"" + Account + "\",\"oauth:tokenCacheV2\":null}");
            Check(ReadProfile(profile) is null, "로그아웃으로 제거된 OAuth 캐시를 되살리지 않음");

            string cli = Path.Combine(root, "cli");
            Directory.CreateDirectory(cli);
            using var client = new HttpClient(new ForbiddenHandler());
            using var source = new UsageSource(true, client, cli, () => new ClaudeDesktopCredential { SessionKey = "synthetic-session", Organization = Organization });
            source.TickAsync(true).GetAwaiter().GetResult();
            Check(source.Failed && source.Status.Contains("접근 제한") && !source.Status.Contains("로그인"), "403 접근 차단을 재로그인 필요로 오인하지 않음");
        }
        finally
        {
            // This directory is created above with a random name under the system temp directory.
            Directory.Delete(root, true);
        }
        Console.WriteLine($"RESULT passed={passed} failed={failed}");
        return failed == 0 ? 0 : 1;
    }

    private sealed class PlanHandler : HttpMessageHandler
    {
        internal int UsageCalls, MetadataCalls;
        internal bool FailMetadata, UsageHasPlan;
        internal string ProfileOrganization = Organization;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/usage"))
            {
                UsageCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                    "{\"five_hour\":{\"utilization\":23},\"seven_day\":{\"utilization\":12}" + (UsageHasPlan ? ",\"subscription_type\":\"pro\"}" : "}")) });
            }
            MetadataCalls++;
            if (FailMetadata) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            string plan = request.Headers.Authorization?.Parameter == "synthetic-plan-second" ? "claude_pro" : "claude_team";
            string body = path == "/api/oauth/profile"
                ? "{\"account\":{},\"organization\":{\"uuid\":\"" + ProfileOrganization + "\",\"organization_type\":\"" + plan + "\"}}"
                : "[{\"uuid\":\"" + Guid.NewGuid() + "\",\"subscription_type\":\"pro\"},{\"uuid\":\"" + Organization + "\",\"subscription_type\":\"team\"}]";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private static async Task CheckDesktopPlansAsync(string root)
    {
        var credential = new ClaudeDesktopCredential { Bearer = "synthetic-plan-first", Organization = Organization };
        var handler = new PlanHandler();
        using var client = new HttpClient(handler);
        using (var source = new UsageSource(true, client, root, () => credential, true))
        {
            await source.TickAsync(true);
            Check(!source.Failed && source.Data?.PlanLabel == "Team", "사용량에 없는 Desktop 요금제를 현재 조직의 profile에서 확인");
            await source.TickAsync(true);
            Check(handler.UsageCalls == 2 && handler.MetadataCalls == 1 && source.Data?.PlanLabel == "Team", "같은 인증의 요금제는 캐시하여 매 새로고침에 추가 요청하지 않음");
            credential = new ClaudeDesktopCredential { Bearer = "synthetic-plan-second", Organization = Organization };
            await source.TickAsync(true);
            Check(source.Data?.PlanLabel == "Pro" && handler.MetadataCalls == 2, "인증이 바뀌면 이전 요금제를 제거하고 새 계정 요금제 조회");
            credential = new ClaudeDesktopCredential { Bearer = "synthetic-plan-third", Organization = Organization };
            handler.FailMetadata = true;
            await source.TickAsync(true);
            Check(!source.Failed && source.Data?.PlanLabel is null && source.Detail?.Contains("요금제") == true,
                "새 인증의 요금제 조회가 실패해도 이전 계정 요금제를 재사용하지 않음");
            await source.TickAsync(true);
            Check(handler.MetadataCalls == 3 && source.Detail?.Contains("요금제") == true,
                "같은 인증의 요금제 실패도 매번 재요청하지 않고 실패 설명 유지");
        }
        handler = new PlanHandler { FailMetadata = true };
        using var failingClient = new HttpClient(handler);
        using (var source = new UsageSource(true, failingClient, root, () => credential, true))
        {
            await source.TickAsync(true);
            Check(!source.Failed && source.Data?.FiveHour?.Used == 23 && source.Data.PlanLabel is null && source.Detail?.Contains("요금제") == true,
                "요금제 조회 실패는 사용량을 유지하고 확인 실패를 명시");
            handler.FailMetadata = false;
            await source.RefreshAsync();
            Check(source.Data?.PlanLabel == "Team" && handler.MetadataCalls == 2,
                "수동 새로고침은 이전에 실패한 요금제 조회를 다시 시도");
        }
        handler = new PlanHandler { ProfileOrganization = Guid.NewGuid().ToString() };
        using var mismatchClient = new HttpClient(handler);
        using (var source = new UsageSource(true, mismatchClient, root, () => credential, true))
        {
            await source.TickAsync(true);
            Check(!source.Failed && source.Data?.PlanLabel is null, "profile이 현재 Desktop 조직과 다르면 그 요금제를 사용하지 않음");
        }
        handler = new PlanHandler();
        using var sessionClient = new HttpClient(handler);
        using (var source = new UsageSource(true, sessionClient, root, () => new ClaudeDesktopCredential { SessionKey = "synthetic-plan-session", Organization = Organization }, true))
        {
            await source.TickAsync(true);
            Check(source.Data?.PlanLabel == "Team" && handler.MetadataCalls == 1, "여러 조직 중 현재 Desktop 조직과 일치하는 요금제만 선택");
        }
        handler = new PlanHandler { UsageHasPlan = true };
        using var completeClient = new HttpClient(handler);
        using (var source = new UsageSource(true, completeClient, root, () => credential, true))
        {
            await source.TickAsync(true);
            Check(source.Data?.PlanLabel == "Pro" && handler.MetadataCalls == 0, "사용량 응답에 요금제가 있으면 추가 메타데이터 요청 생략");
        }
    }

    private sealed class ForbiddenHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
    }

    private sealed class PriorityHandler : HttpMessageHandler
    {
        public HttpStatusCode DesktopStatus = HttpStatusCode.OK, CodeStatus = HttpStatusCode.OK;
        public int DesktopCalls, CodeCalls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            bool desktop = request.Headers.Authorization?.Parameter == "synthetic-desktop-priority" || request.Headers.Contains("Cookie");
            if (desktop) DesktopCalls++; else CodeCalls++;
            var response = new HttpResponseMessage(desktop ? DesktopStatus : CodeStatus);
            if (response.StatusCode == HttpStatusCode.OK)
                response.Content = new StringContent("{\"five_hour\":{\"utilization\":29,\"resets_at\":null}}");
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(3150));
            return Task.FromResult(response);
        }
    }

    private static void CheckDesktopPriority(string root)
    {
        string cli = Path.Combine(root, "priority-cli");
        Directory.CreateDirectory(cli);
        File.WriteAllText(Path.Combine(cli, ".credentials.json"), "{\"claudeAiOauth\":{\"accessToken\":\"synthetic-code-priority\"}}");
        var handler = new PriorityHandler { CodeStatus = HttpStatusCode.TooManyRequests };
        using var client = new HttpClient(handler);
        ClaudeDesktopCredential desktop = new() { Bearer = "synthetic-desktop-priority" };
        using (var source = new UsageSource(true, client, cli, () => desktop))
        {
            source.TickAsync(true).GetAwaiter().GetResult();
            Check(!source.Failed && source.Data is not null && source.Status.EndsWith("앱") && handler.CodeCalls == 0,
                "CLI 조회 제한이 있어도 처음부터 유효한 데스크톱 인증을 우선 선택");
            Check(ScheduledAfter(source, 60), "Claude OAuth 성공 후 15초마다 다시 조회하지 않고 60초 간격 유지");
        }
        handler.DesktopStatus = HttpStatusCode.TooManyRequests;
        handler.CodeStatus = HttpStatusCode.OK;
        handler.DesktopCalls = handler.CodeCalls = 0;
        using (var source = new UsageSource(true, client, cli, () => desktop))
        {
            source.TickAsync(true).GetAwaiter().GetResult();
            source.TickAsync().GetAwaiter().GetResult();
            Check(source.Failed && source.Status.Contains("조회 제한") && handler.DesktopCalls == 1 && handler.CodeCalls == 0,
                "선택한 앱 인증이 429이면 CLI로 우회하지 않고 서버 대기를 준수");
        }
        handler.DesktopStatus = HttpStatusCode.Unauthorized;
        handler.DesktopCalls = handler.CodeCalls = 0;
        using (var source = new UsageSource(true, client, cli, () => desktop))
        {
            source.TickAsync(true).GetAwaiter().GetResult();
            Check(!source.Failed && source.Status.EndsWith("Code") && handler.DesktopCalls == 1 && handler.CodeCalls == 1,
                "앱 인증이 실제 거부되면 기존 CLI 인증으로 자동 연결");
        }
        using (var source = new UsageSource(true, client, cli, () => throw new InvalidOperationException("synthetic profile read failure")))
        {
            source.TickAsync(true).GetAwaiter().GetResult();
            Check(!source.Failed && source.Status.EndsWith("Code"), "앱 프로필을 읽지 못해도 유효한 CLI 로그인으로 연결");
        }
        handler.DesktopStatus = HttpStatusCode.OK;
        using (var source = new UsageSource(true, client, cli, () => new ClaudeDesktopCredential { SessionKey = "synthetic-session", Organization = Organization }))
        {
            source.TickAsync(true).GetAwaiter().GetResult();
            Check(!source.Failed && ScheduledAfter(source, 60), "Claude 웹 세션 성공 후에는 60초 간격으로 자동 조회");
        }
    }

    private sealed class TokenHandler : HttpMessageHandler
    {
        public readonly Dictionary<string, HttpStatusCode> Status = new();
        public readonly Dictionary<string, int> Calls = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            string token = request.Headers.Authorization?.Parameter ?? "";
            // Accounts tick concurrently; Dictionary is not thread-safe.
            lock (Calls) Calls[token] = Calls.GetValueOrDefault(token) + 1;
            var response = new HttpResponseMessage(Status.GetValueOrDefault(token, HttpStatusCode.OK));
            if (response.StatusCode == HttpStatusCode.OK)
                response.Content = new StringContent("{\"five_hour\":{\"utilization\":" + (token == "synthetic-code-b" ? 40 : 20) + ",\"resets_at\":null}}");
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(600));
            return Task.FromResult(response);
        }
    }

    private static void WriteGlobalConfig(string file, string? organizationName, string? displayName, string? accountUuid, string? organizationUuid, bool padding = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var root = new Dictionary<string, object?>
        {
            // Unrelated fields that reuse the same names must not be picked up.
            ["projects"] = new Dictionary<string, object> { ["C:/synthetic"] = new { organizationName = "Wrong Nested", displayName = "Wrong Nested", history = padding ? Enumerable.Range(0, 20000).Select(i => "entry " + i).ToArray() : Array.Empty<string>() } }
        };
        if (organizationName is not null || displayName is not null || accountUuid is not null || organizationUuid is not null)
            root["oauthAccount"] = new { accountUuid, emailAddress = "synthetic.user@example.invalid", organizationUuid, organizationName, displayName, extra = new { nested = true } };
        File.WriteAllText(file, JsonSerializer.Serialize(root));
    }

    private static void CheckAccounts(string root)
    {
        // Discovery: 0 / 1 / 2 folders and CLAUDE_CONFIG_DIR duplicates.
        string home = Path.Combine(root, "home");
        string team = Path.Combine(home, ".claude"), personal = Path.Combine(home, ".claude-sky"), work = Path.Combine(root, "work-profile");
        Directory.CreateDirectory(home);
        var found = ClaudeAccounts.Discover(home, null);
        Check(found.Count == 1 && ClaudeAccounts.SamePath(found[0].Directory, team), "로그인 폴더가 없으면 기존 기본 폴더(~/.claude) 하나로 로그인 필요 표시");
        found = ClaudeAccounts.Discover(home, work);
        Check(found.Count == 1 && ClaudeAccounts.SamePath(found[0].Directory, work), "로그인 폴더가 없으면 CLAUDE_CONFIG_DIR 기본값 유지");
        Directory.CreateDirectory(personal);
        File.WriteAllText(Path.Combine(personal, ".credentials.json"), "{\"claudeAiOauth\":{\"accessToken\":\"synthetic-code-b\"}}");
        found = ClaudeAccounts.Discover(home, null);
        Check(found.Count == 1 && found[0].Key == "personal", "로그인 폴더가 하나면 그 폴더 하나만 사용");
        Directory.CreateDirectory(team);
        File.WriteAllText(Path.Combine(team, ".credentials.json"), "{\"claudeAiOauth\":{\"accessToken\":\"synthetic-code-a\"}}");
        found = ClaudeAccounts.Discover(home, null);
        Check(found.Select(account => account.Key).SequenceEqual(new[] { "team", "personal" }) &&
            found[0].ConfigFile == Path.Combine(home, ".claude.json") && found[1].ConfigFile == Path.Combine(personal, ".claude.json"),
            "두 폴더 발견 순서와 계정 설정 파일 위치(~/.claude → ~/.claude.json, 그 외 → 폴더/.claude.json)");
        Check(ClaudeAccounts.Discover(home, personal.ToUpperInvariant() + "\\").Count == 2 && ClaudeAccounts.Discover(home, team + "/").Count == 2,
            "CLAUDE_CONFIG_DIR가 기존 폴더와 같으면(대소문자·끝 구분자 무시) 중복 추가하지 않음");
        Check(ClaudeAccounts.Discover(home, work).Count == 2, "로그인하지 않은 CLAUDE_CONFIG_DIR 폴더는 추가하지 않음");
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, ".credentials.json"), "{\"claudeAiOauth\":{\"accessToken\":\"synthetic-code-c\"}}");
        found = ClaudeAccounts.Discover(home, work);
        Check(found.Count == 3 && found[2].FallbackLabel == "work-profile" && found[2].Key.StartsWith("dir:") &&
            found[2].ConfigFile == Path.Combine(work, ".claude.json"), "다른 CLAUDE_CONFIG_DIR 로그인 폴더는 폴더 이름 라벨로 추가");
        File.Delete(Path.Combine(work, ".credentials.json"));

        // Labels: organization, display name, folder fallback, e-mail shapes and shared accounts.
        var labels = new List<string>();
        string L(ClaudeAccountInfo? info, string fallback) { var label = ClaudeAccounts.Label(info, fallback); labels.Add(label); return label; }
        Check(L(new("Synth Org", "Synth Person", null, null), "팀") == "Synth Org", "라벨은 조직명 우선");
        Check(L(new(null, "Synth Person", null, null), "팀") == "Synth Person" && L(new("  ", "Synth Person", null, null), "팀") == "Synth Person", "조직명이 없으면 표시 이름 사용");
        Check(L(ClaudeAccountInfo.Empty, "팀") == "팀" && L(null, "개인") == "개인" && L(null, "work-profile") == "work-profile", "계정 정보가 없으면 팀·개인·폴더 이름 라벨");
        Check(L(new("synthetic.user@example.invalid's Organization", "Synth Person", null, null), "개인") == "Synth Person" &&
            L(new("Synthetic User\u2019s Organization", "Synth Person", null, null), "개인") == "Synth Person" &&
            L(new("synthetic.user@example.invalid", "Synth Person", null, null), "개인") == "Synth Person", "이메일 형태·개인 조직명은 표시 이름으로 대체");
        Check(L(new("synthetic.user@example.invalid's Organization", null, null, null), "개인") == "개인" &&
            L(new("synthetic.user@example.invalid's Organization", "synthetic.user@example.invalid", null, null), "개인") == "개인", "이메일 형태 조직명에 표시 이름이 없거나 이메일이면 폴더 라벨");
        string longLabel = L(new("Synthetic Very Long Organization Name", null, null, null), "팀");
        Check(longLabel.Length <= ClaudeAccounts.MaxLabelLength && longLabel.EndsWith('…'), "긴 조직명은 칸에 맞게 말줄임");
        var pair = new[] { new ClaudeAccount(team, "팀", "team", ""), new ClaudeAccount(personal, "개인", "personal", "") };
        var shared = ClaudeAccounts.Labels(pair, new ClaudeAccountInfo?[] { new("Synth Org", null, "same-account", "org-1"), new("Synth Org", null, "SAME-ACCOUNT", "org-1") });
        labels.AddRange(shared);
        Check(shared.SequenceEqual(new[] { "Synth Org (팀)", "Synth Org (개인)" }), "같은 계정이 두 폴더에 있으면 폴더 라벨을 덧붙여 구분");
        Check(labels.All(label => !label.Contains('@')), "어떤 경우에도 라벨에 이메일(@) 미포함");

        // Streaming read of a large global config; nested look-alike fields are ignored.
        string teamConfig = Path.Combine(home, ".claude.json"), personalConfig = Path.Combine(personal, ".claude.json");
        WriteGlobalConfig(teamConfig, "Synth Team", "Team Person", "00000000-0000-4000-8000-0000000000a1", "00000000-0000-4000-8000-0000000000f1", padding: true);
        WriteGlobalConfig(personalConfig, "synthetic.user@example.invalid's Organization", "Sky", "00000000-0000-4000-8000-0000000000a2", "00000000-0000-4000-8000-0000000000f2");
        var info = ClaudeAccounts.ReadInfo(teamConfig);
        Check(info?.OrganizationName == "Synth Team" && info.DisplayName == "Team Person" && new FileInfo(teamConfig).Length > 200_000, "큰 전역 설정에서 oauthAccount 필드만 읽음");
        Check(ClaudeAccounts.ReadInfo(Path.Combine(root, "missing.json")) is null, "설정 파일이 없으면 읽기 실패로 처리해 마지막 값 유지");
        using (var locked = new FileStream(teamConfig, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            Check(ClaudeAccounts.ReadInfo(teamConfig)?.OrganizationName == "Synth Team", "Claude Code가 설정 파일을 쓰기용으로 열어도 읽기 허용");

        // Live label updates through the watcher, keeping the last good label on partial writes.
        var desktop = new ClaudeDesktopCredential { Bearer = "synthetic-desktop", Organization = "00000000-0000-4000-8000-0000000000F1" };
        ClaudeDesktopCredential? current = desktop;
        var handler = new TokenHandler();
        using var client = new HttpClient(handler);
        var (sources, set) = ClaudeAccounts.CreateSources(ClaudeAccounts.Discover(home, null), () => current, client,
            (_, _) => Task.CompletedTask, debounce: TimeSpan.Zero);
        try
        {
            using var accountSet = set;
            Check(sources.Length == 2 && sources[0].DisplayName == "Claude · Synth Team" && sources[1].DisplayName == "Claude · Sky", "계정별 소스 생성과 라벨 적용");
            int changed = 0;
            sources[0].Changed += () => changed++;
            void Settle() { SpinWait.SpinUntil(() => set!.Dirty, 5000); set!.RefreshIfDirtyAsync().GetAwaiter().GetResult(); }
            File.WriteAllText(teamConfig, "{\"oauthAccount\":{\"organizationName\":\"Half");
            Settle();
            Check(sources[0].AccountLabel == "Synth Team", "쓰는 중인 불완전한 설정 파일은 마지막 라벨 유지");
            WriteGlobalConfig(teamConfig, "Switched Org", null, "00000000-0000-4000-8000-0000000000a3", "00000000-0000-4000-8000-0000000000f1");
            Settle();
            Check(sources[0].AccountLabel == "Switched Org" && changed > 0, "다른 계정으로 로그인하면 설정 파일 변경 감지 후 라벨과 화면 갱신 알림");
            WriteGlobalConfig(teamConfig, null, null, null, null);
            Settle();
            Check(sources[0].AccountLabel == "팀", "로그아웃(계정 정보 제거)되면 폴더 라벨로 표시");
            WriteGlobalConfig(teamConfig, "Synth Team", "Team Person", "00000000-0000-4000-8000-0000000000a1", "00000000-0000-4000-8000-0000000000f1");
            Settle();

            // Desktop credential: only the account whose organization matches uses it.
            Task.WhenAll(sources.Select(source => source.TickAsync(true))).GetAwaiter().GetResult();
            Check(sources[0].Status.EndsWith("앱") && sources[1].Status.EndsWith("Code") && handler.Calls.GetValueOrDefault("synthetic-desktop") >= 1 &&
                handler.Calls.GetValueOrDefault("synthetic-code-b") == 1 && handler.Calls.GetValueOrDefault("synthetic-code-a") == 0,
                "데스크톱 앱 인증은 조직이 일치하는 계정 하나에만 사용");
            current = new ClaudeDesktopCredential { Bearer = "synthetic-desktop", Organization = "00000000-0000-4000-8000-0000000000ff" };
            handler.Calls.Clear();
            Task.WhenAll(sources.Select(source => source.TickAsync(true))).GetAwaiter().GetResult();
            Check(sources.All(source => source.Status.EndsWith("Code")) && handler.Calls.GetValueOrDefault("synthetic-desktop") == 0,
                "데스크톱 조직과 일치하는 계정이 없으면 모든 계정이 각자의 Code 인증 사용");
            current = new ClaudeDesktopCredential { Bearer = "synthetic-desktop" };
            handler.Calls.Clear();
            Task.WhenAll(sources.Select(source => source.TickAsync(true))).GetAwaiter().GetResult();
            Check(sources.All(source => source.Status.EndsWith("Code")) && handler.Calls.GetValueOrDefault("synthetic-desktop") == 0,
                "데스크톱 조직 정보가 없으면 어느 계정에도 붙이지 않음");
            var infos = new ClaudeAccountInfo?[] { new(null, null, null, "org-1"), new(null, null, null, "ORG-1") };
            Check(!ClaudeAccounts.DesktopBelongsTo(0, infos, "org-1") && !ClaudeAccounts.DesktopBelongsTo(1, infos, "org-1"), "두 계정이 같은 조직이면 데스크톱 인증 미사용");        }
        finally { foreach (var source in sources) source.Dispose(); }

        // Independence: one account failing or rate limited never blocks the other one.
        var (pairSources, pairSet) = ClaudeAccounts.CreateSources(ClaudeAccounts.Discover(home, null), () => throw new InvalidOperationException("synthetic desktop failure"),
            client, (_, _) => Task.CompletedTask);
        try
        {
            using var _ = pairSet;
            handler.Status["synthetic-code-a"] = HttpStatusCode.Unauthorized;
            Task.WhenAll(pairSources.Select(source => source.TickAsync(true))).GetAwaiter().GetResult();
            Check(pairSources[0].Failed && pairSources[0].Data is null && !pairSources[1].Failed && pairSources[1].Data?.FiveHour?.Remaining == 60,
                "한 계정 인증 실패·데스크톱 읽기 오류가 다른 계정 표시를 막지 않음");
            handler.Status["synthetic-code-a"] = HttpStatusCode.TooManyRequests;
            handler.Calls.Clear();
            Task.WhenAll(pairSources.Select(source => source.TickAsync(true))).GetAwaiter().GetResult();
            Task.WhenAll(pairSources.Select(source => source.TickAsync(true))).GetAwaiter().GetResult();
            Check(pairSources[0].Status.Contains("조회 제한") && handler.Calls.GetValueOrDefault("synthetic-code-a") == 1 &&
                handler.Calls.GetValueOrDefault("synthetic-code-b") == 2 && !pairSources[1].Failed, "한 계정의 조회 제한 대기는 다른 계정 갱신에 영향 없음");
        }
        finally { foreach (var source in pairSources) source.Dispose(); }
    }

    private static bool ScheduledAfter(UsageSource source, int seconds)
    {
        var next = (DateTimeOffset)typeof(UsageSource).GetField("nextRequest", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(source)!;
        double delay = (next - DateTimeOffset.UtcNow).TotalSeconds;
        return delay >= seconds - 5 && delay <= seconds + 1;
    }

    private sealed class RecoveryHandler : HttpMessageHandler
    {
        public bool CodeForbidden;
        public string? LastBearer;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            LastBearer = request.Headers.Authorization?.Parameter;
            return Task.FromResult(LastBearer == "synthetic-code-expired" ? new HttpResponseMessage(CodeForbidden ? HttpStatusCode.Forbidden : HttpStatusCode.Unauthorized) :
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"five_hour\":{\"utilization\":29,\"resets_at\":null}}") });
        }
    }

    private static void CheckRecovery(string root, string profile)
    {
        string cli = Path.Combine(root, "expired-cli");
        Directory.CreateDirectory(cli);
        File.WriteAllText(Path.Combine(cli, ".credentials.json"), "{\"claudeAiOauth\":{\"accessToken\":\"synthetic-code-expired\"}}");
        var handler = new RecoveryHandler();
        using var client = new HttpClient(handler);
        using var source = new UsageSource(true, client, cli, () => ReadProfile(profile));
        source.TickAsync(true).GetAwaiter().GetResult();
        Check(!source.Failed && source.Data?.FiveHour?.Remaining == 71 && source.Status.EndsWith("앱"), "만료 CLI와 쿠키 장애가 함께 있어도 실제 앱 캐시 경로로 자동 연결");
        WriteProfile(profile, "synthetic-rotated-profile-token");
        source.TickAsync(true).GetAwaiter().GetResult();
        Check(!source.Failed && handler.LastBearer == "synthetic-rotated-profile-token", "앱이 갱신한 새 토큰을 다음 조회에서 자동으로 다시 읽음");
        handler.CodeForbidden = true;
        source.TickAsync(true).GetAwaiter().GetResult();
        Check(!source.Failed && source.Data is not null, "CLI 사용량 접근 제한 시 유효한 앱 인증으로 연결");
        WriteProfile(profile, expiry: DateTimeOffset.UtcNow.AddHours(-1));
        handler.CodeForbidden = false;
        source.TickAsync(true).GetAwaiter().GetResult();
        Check(source.Failed && source.Status.Contains("갱신 대기"), "만료 앱 OAuth와 쿠키 장애가 겹쳐도 갱신 대기를 유지");
        File.Delete(Path.Combine(profile, "Cookies"));
        source.TickAsync(true).GetAwaiter().GetResult();
        Check(source.Failed && source.Data is null && source.Status.Contains("갱신 대기") && !source.Status.Contains("로그인 필요"), "앱 토큰 만료를 로그아웃으로 단정하지 않고 자동 갱신 대기");
        File.WriteAllText(Path.Combine(profile, "config.json"), "{\"lastKnownAccountUuid\":\"" + Account + "\",\"oauth:tokenCacheV2\":null}");
        source.TickAsync(true).GetAwaiter().GetResult();
        Check(source.Failed && source.Data is null && source.Status.Contains("브라우저 로그인"), "CLI 인증 거부와 앱 캐시 제거가 함께 확인되면 로그인 안내");
        WriteProfile(profile);
        source.TickAsync(true).GetAwaiter().GetResult();
        Check(!source.Failed && source.Data is not null, "앱 로그인 복구 후 모니터 재시작이나 브라우저 버튼 없이 자동 복구");
    }

    private static ClaudeDesktopCredential? ReadProfile(string path)
    {
        try
        {
            var method = typeof(ClaudeDesktopAuth).GetMethod("ReadProfile", BindingFlags.NonPublic | BindingFlags.Static)!;
            var result = method.Invoke(null, new object[] { path });
            return result is ValueTuple<ClaudeDesktopCredential, string?> pair ? pair.Item1 : null;
        }
        catch (TargetInvocationException error) when (error.InnerException is InvalidOperationException)
        { throw (InvalidOperationException)error.InnerException; }
        catch (TargetInvocationException error) when (error.InnerException is IOException) { return null; }
    }

    private static void WriteProfile(string directory, string token = "synthetic-profile-token", DateTimeOffset? expiry = null)
    {
        Directory.CreateDirectory(directory);
        byte[] key = RandomNumberGenerator.GetBytes(32), nonce = RandomNumberGenerator.GetBytes(12);
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["acct:" + Account + "|9d1c250a-e61b-44d9-88ed-5944d1962f5e:" + Organization + ":https://api.anthropic.com:user:inference user:file_upload user:profile"] =
                new { token, expiresAt = (expiry ?? DateTimeOffset.UtcNow.AddHours(1)).ToUnixTimeMilliseconds() }
        });
        byte[] cipher = new byte[plain.Length], tag = new byte[16];
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, plain, cipher, tag);
        byte[] blob = "v10"u8.ToArray().Concat(nonce).Concat(cipher).Concat(tag).ToArray();
        File.WriteAllText(Path.Combine(directory, "config.json"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["lastKnownAccountUuid"] = Account, ["oauth:tokenCacheV2"] = Convert.ToBase64String(blob)
        }));
        File.WriteAllText(Path.Combine(directory, "Local State"), JsonSerializer.Serialize(new
        {
            os_crypt = new { encrypted_key = Convert.ToBase64String("DPAPI"u8.ToArray().Concat(Protect(key)).ToArray()) }
        }));
        CryptographicOperations.ZeroMemory(key);
        CryptographicOperations.ZeroMemory(plain);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Length; public IntPtr Data; }
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr pointer);

    private static byte[] Protect(byte[] value)
    {
        var input = new Blob { Length = value.Length, Data = Marshal.AllocHGlobal(value.Length) };
        try
        {
            Marshal.Copy(value, 0, input.Data, value.Length);
            if (!CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var output))
                throw new InvalidOperationException("합성 테스트 키 암호화 실패");
            try
            {
                byte[] result = new byte[output.Length];
                Marshal.Copy(output.Data, result, 0, result.Length);
                return result;
            }
            finally { LocalFree(output.Data); }
        }
        finally
        {
            for (int i = 0; i < value.Length; i++) Marshal.WriteByte(input.Data, i, 0);
            Marshal.FreeHGlobal(input.Data);
        }
    }
}
