using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Diagnostics;
using DisplayLimits = UsageMonitor.DesktopBounds;

namespace UsageMonitor;

internal sealed partial class MonitorForm : Form
{
    private const int ServiceWidth = 500;
    private const int RowHeight = 50;
    private const int ExpandedToolsWidth = 94;
    private const int MenuWidth = 30;
    private static readonly Color Background = Color.FromArgb(32, 38, 46);
    private static readonly Color LabelColor = Color.FromArgb(220, 228, 236);
    private static readonly Color TimeColor = Color.FromArgb(207, 217, 228);
    private static readonly Color Muted = Color.FromArgb(149, 161, 174);
    private readonly Icon applicationIcon = LoadApplicationIcon();
    private readonly Bitmap gptLogo = LoadLogo("GptLogo.png");
    private readonly Bitmap claudeLogo = LoadLogo("ClaudeLogo.png");
    private readonly Bitmap geminiLogo = LoadLogo("GeminiLogo.png");
    private readonly UsageSource[] sources;
    private readonly MonitorSettings settings;
    private ConnectionForm? connections;
    private UpdateNotice? updateNotice;
    private readonly string? noticeDirectory;
    internal bool HasUnreadUpdate => updateNotice is { IsRead: false };
    internal int BlinkingNoticeButton => !HasUnreadUpdate ? -1 : toolsExpanded ? 7 : 8;
    private Color NoticeInk => Color.FromArgb((int)(80 + 175 * (.5 + .5 * Math.Sin(EffectTime * Math.PI / 1.4))), 255, 210, 135);
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer orangeTimer = new() { Interval = 33 };
    private OrangeWalker orange = new(OrangeWalker.Characters[0]);
    private OutsideCharacterForm? outsideCharacter;
    private double? visitStarted;
    private double visitAnimationTime;
    private bool visitFromOutside;
    private readonly CharacterRoaming roaming = new();
    private bool roamingInitialized;
    private double roamingTime;
    private bool trackReverse;
    private bool DesktopCharacter => settings.CharacterDisplay is CharacterDisplay.FreeRoam or CharacterDisplay.FollowMouse;
    internal bool CharacterVisitActive => visitStarted is not null;
    private readonly ContextMenuStrip characterMenu = new() { ImageScalingSize = new Size(24, 24) };
    private readonly List<Image> characterIcons = new();
    private int selectedCharacter;
    private NotifyIcon? trayIcon;
    private ContextMenuStrip? trayMenu;
    private readonly Stopwatch orangeClock = new();
    private readonly long[] refreshStarts;
    private readonly bool[] refreshObserved;
    private bool interactiveMove;
    private readonly bool liveAnimation;
    private double orangeDistance, orangeTime;
    private readonly (double Period, double Offset)[] iconMotion = Enumerable.Range(0, 8)
        .Select(i => (3.4 + Random.Shared.NextDouble() * .6, i * .75 + Random.Shared.NextDouble() * .35)).ToArray();
    private double EffectTime => orangeTime;
    private readonly Font planFont = new("Segoe UI", 8.5f, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly Font accountFont = new("맑은 고딕", 8.5f, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly ToolTip tooltip = new() { AutoPopDelay = 20000, InitialDelay = 300, ReshowDelay = 100 };
    // 픽셀 글꼴과 단일 배율로 모든 요소를 함께 확대·축소합니다.
    private readonly Font labelFont = new("맑은 고딕", 11.5f, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly Font valueFont = new("맑은 고딕", 12.5f, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly Font timeFont = new("맑은 고딕", 12f, FontStyle.Regular, GraphicsUnit.Pixel);
    private readonly Font brandFont = new("Segoe UI", 11f, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly Dictionary<(string Name, int Color), (Bitmap Image, float Width)[]> brandGlyphs = new();
    private float brandRasterScale;
    private readonly StringFormat brandFormat = (StringFormat)StringFormat.GenericTypographic.Clone();
    private readonly Font buttonFont = new("맑은 고딕", 12f, FontStyle.Regular, GraphicsUnit.Pixel);
    private bool vertical;
    private bool toolsExpanded;
    private Size displayedDesign;
    private int hoverPart = -1;
    private int EnabledCount => sources is null ? 2 : sources.Count(source => source.Enabled);
    private bool compactCodex;
    private int PanelWidth(UsageSource s) => s.Kind == ServiceKind.Codex && compactCodex ? ServiceWidth - 210 : ServiceWidth;
    private int ServiceAreaWidth => sources is null ? ServiceWidth * 2 : EnabledCount == 0 ? 260 :
        vertical ? ActiveSources.Max(PanelWidth) : ActiveSources.Sum(PanelWidth);
    private IEnumerable<(UsageSource Source, Rectangle Bounds)> Panels()
    {
        int x = 0, y = 0;
        foreach (var s in ActiveSources)
        {
            int width = PanelWidth(s);
            yield return (s, new Rectangle(x, y, width, RowHeight));
            if (vertical) y += RowHeight; else x += width;
        }
    }
    private int ToolsWidth => MenuWidth + (toolsExpanded ? ExpandedToolsWidth : 0);
    internal bool ToolsExpanded => toolsExpanded;
    internal Size DesignSize => new(ServiceAreaWidth + ToolsWidth, RowHeight * (vertical ? Math.Max(1, EnabledCount) : 1));
    private IEnumerable<UsageSource> ActiveSources
    {
        get { return sources.Where(source => source.Enabled); }
    }
    internal int OrangeFrame => orange.FrameAt(characterAnimationTime);
    internal int OrangeAngle => (int)orange.PoseAt(orangeDistance, DesignSize).Angle;
    internal float OrangeHeight => orange.Height(DesignSize);
    internal int SelectedCharacter => selectedCharacter;
    internal bool TrayVisible => trayIcon?.Visible == true;
    internal bool TrayUsesApplicationIcon => ReferenceEquals(trayIcon?.Icon, applicationIcon);
    internal static Rectangle[] WorkAreas => Screen.AllScreens.Select(screen => screen.WorkingArea).ToArray();
    internal static bool WithinDesktop(Rectangle rectangle) => DisplayLimits.Area(rectangle, WorkAreas).Contains(rectangle);

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle Rectangle => Rectangle.FromLTRB(Left, Top, Right, Bottom);
        public NativeRect(Rectangle rectangle) { Left = rectangle.Left; Top = rectangle.Top; Right = rectangle.Right; Bottom = rectangle.Bottom; }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo { public NativePoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize; }

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] internal static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    public MonitorForm(UsageSource codex, UsageSource claude, bool live = true, MonitorSettings? settings = null, UsageSource? gemini = null,
        UpdateNotice? notice = null, string? noticeDirectory = null, IReadOnlyList<UsageSource>? additionalClaude = null)
    {
        // Additional Claude accounts sit right after the first one: Codex, Claude accounts, then Gemini.
        sources = new[] { codex, claude }.Concat(additionalClaude ?? Array.Empty<UsageSource>())
            .Concat(gemini is null ? Array.Empty<UsageSource>() : new[] { gemini }).ToArray();
        refreshStarts = Enumerable.Repeat(-1L, sources.Length).ToArray();
        refreshObserved = new bool[sources.Length];
        this.settings = settings ?? (live ? MonitorSettings.Load() : new MonitorSettings());
        if (!Enum.IsDefined(this.settings.CharacterDisplay)) this.settings.CharacterDisplay = CharacterDisplay.Inside;
        this.noticeDirectory = noticeDirectory;
        updateNotice = notice ?? (live ? UpdateNoticeStore.LoadForCurrentVersion(AppUpdater.CurrentVersion, noticeDirectory) : null);
        foreach (var source in sources) source.SetEnabled(this.settings.IsEnabled(source));
        liveAnimation = live;
        UpdateCodexWidth();
        Text = "AI 사용량 모니터";
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = false;
        displayedDesign = DesignSize;
        if (this.settings.CharacterDisplay == CharacterDisplay.Both) this.settings.CharacterDisplay = CharacterDisplay.Inside;
        orangeDistance = this.settings.CharacterTrackDistance * orange.Perimeter(DesignSize);
        trackReverse = this.settings.CharacterFacingLeft;
        ClientSize = displayedDesign;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Background;
        DoubleBuffered = true;
        ShowInTaskbar = false;
        TopMost = true;
        Icon = applicationIcon;
        AccessibleName = "AI 서비스 사용량 모니터";
        foreach (var source in sources) source.Changed += RefreshDisplay;
        for (int i = 0; i < OrangeWalker.Characters.Length; i++)
        {
            int selection = i;
            using var preview = new OrangeWalker(OrangeWalker.Characters[i]);
            var icon = preview.Thumbnail();
            characterIcons.Add(icon);
            var item = new ToolStripMenuItem(OrangeWalker.Characters[i].Name, icon) { Checked = i == selectedCharacter };
            item.Click += (_, _) => SelectCharacter(selection);
            characterMenu.Items.Add(item);
        }
        characterMenu.Items.Add(new ToolStripSeparator());
        characterMenu.Items.Add(CreateCharacterDisplayMenu());
        LocationChanged += (_, _) => UpdateOutsideCharacter();
        ClientSizeChanged += (_, _) => UpdateOutsideCharacter();
        VisibleChanged += (_, _) => { if (!Visible) { ClearCharacterHover(); CancelCharacterPress(); } UpdateOutsideCharacter(); };
        FormClosing += (_, _) => { CancelCharacterPress(); SaveCharacterPlacement(); };
        Deactivate += (_, _) => { if (characterPress is not null && !dragWasOutside && !updatingCharacterOverlay) CancelCharacterPress(); };
        if (live) CreateTray();
        orangeTimer.Tick += (_, _) =>
        {

            var before = orange.PoseAt(orangeDistance, DesignSize).Bounds;
            double now = orangeClock.Elapsed.TotalSeconds;
            AdvanceCharacter(now, Cursor.Position);
            var after = orange.PoseAt(orangeDistance, DesignSize).Bounds;
            var damage = RectangleF.Union(before, after);
            var reactionBounds = RectangleF.Empty;
            if (CurrentCharacterEffect != CharacterEffect.None)
            {
                var reactionPose = orange.PoseAt(orangeDistance, DesignSize);
                reactionBounds = CharacterVisual.Bounds(reactionPose.Center, orange.Height(DesignSize), reactionPose.Angle,
                    CurrentCharacterEffect, CurrentCharacterReactionProgress);
                damage = RectangleF.Union(damage, reactionBounds);
            }
            if (!reactionDamage.IsEmpty) damage = RectangleF.Union(damage, reactionDamage);
            reactionDamage = CurrentCharacterEffect == CharacterEffect.None ? RectangleF.Empty : reactionBounds;
            float sx = ClientSize.Width / (float)DesignSize.Width, sy = ClientSize.Height / (float)DesignSize.Height;
            var region = Rectangle.Ceiling(new RectangleF(damage.X * sx, damage.Y * sy, damage.Width * sx, damage.Height * sy));
            region.Inflate(2, 2);
            if (this.settings.CharacterDisplay.HasFlag(CharacterDisplay.Inside)) Invalidate(region);
            if (BlinkingNoticeButton is var noticeButton && noticeButton >= 0)
            {
                var box = ButtonBounds(noticeButton);
                Invalidate(Rectangle.Ceiling(new RectangleF(box.X * sx, box.Y * sy, box.Width * sx, box.Height * sy)));
            }
            if (this.settings.VisualEffects || sources.Any(source => RefreshSpinActive(source)))
            {
                foreach (var panel in Panels())
                {
                    var box = panel.Bounds;
                    Invalidate(Rectangle.Ceiling(new RectangleF((box.X + 18) * sx, (box.Y + 3) * sy, 36 * sx, 29 * sy)));
                    if (this.settings.VisualEffects)
                        Invalidate(Rectangle.Ceiling(new RectangleF((box.X + 3) * sx, (box.Y + 26) * sy, 66 * sx, 22 * sy)));
                    if (this.settings.VisualEffects && panel.Source.Data is not null)
                        Invalidate(Rectangle.Ceiling(new RectangleF((box.X + 79) * sx, (box.Y + 30) * sy, (box.Width - 88) * sx, 12 * sy)));
                }
            }
        };
        timer.Tick += async (_, _) =>
        {
            if (Environment.TickCount64 >= nextUpdateCheck) ScheduleUpdateCheck();
            if (!interactiveMove) Invalidate();
            await Task.WhenAll(sources.Select(source => source.TickAsync()));
        };
        if (live) Shown += async (_, _) =>
        {
            timer.Start();
            orangeClock.Start();
            orangeTimer.Start();
            ScheduleUpdateCheck();
            await Task.WhenAll(sources.Select(source => source.TickAsync(true)));
        };
    }

    private void RefreshDisplay()
    {
        if (IsDisposed) return;
        foreach (var source in sources)
        {
            int index = SourceIndex(source);
            if (source.Refreshing && !refreshObserved[index]) refreshStarts[index] = Environment.TickCount64;
            refreshObserved[index] = source.Refreshing;
        }
        UpdateCodexWidth();
        RefreshLayout();
        Invalidate();
        hoverPart = -1;
    }

    private void UpdateCodexWidth()
    {
        var codex = sources[0];
        if (codex.Data is { } d && !codex.Failed)
            compactCodex = d.CodexPro && d.FiveHour is null && d.Weekly is not null;
    }

    internal void ToggleLayout()
    {
        vertical = !vertical;
        RefreshLayout();
    }

    internal void ToggleTools()
    {
        toolsExpanded = !toolsExpanded;
        RefreshLayout();
    }

    private void RefreshLayout()
    {
        var size = DesignSize;
        if (size == displayedDesign) return;
        double scale = displayedDesign.Width > 0 ? ClientSize.Width / (double)displayedDesign.Width : 1;
        double fraction = displayedDesign.Width > 0 ? orangeDistance / orange.Perimeter(displayedDesign) : 0;
        displayedDesign = size;
        SetBounds(Left, Top, (int)Math.Round(size.Width * scale), (int)Math.Round(size.Height * scale));
        orangeDistance = fraction * orange.Perimeter(size);
        UpdateOutsideCharacter();
        hoverPart = -1;
        Invalidate();
    }

    internal void ChangeOrangeSize(int delta)
    {
        double fraction = orangeDistance / orange.Perimeter(DesignSize);
        orange.ChangeSize(delta, DesignSize);
        orangeDistance = fraction * orange.Perimeter(DesignSize);
        UpdateOutsideCharacter();
        Invalidate();
    }

    internal void SelectCharacter(int index)
    {
        if (selectedCharacter == index) return;
        ClearCharacterHover();
        CancelCharacterPress();
        double fraction = orangeDistance / orange.Perimeter(DesignSize);
        var replacement = new OrangeWalker(OrangeWalker.Characters[index], orange.PreferredSize);
        orange.Dispose();
        orange = replacement;
        selectedCharacter = index;
        orangeDistance = fraction * orange.Perimeter(DesignSize);
        for (int i = 0; i < OrangeWalker.Characters.Length; i++) ((ToolStripMenuItem)characterMenu.Items[i]).Checked = i == index;
        if (trayIcon is not null) trayIcon.Text = "AI 사용량 · " + OrangeWalker.Characters[index].Name;
        UpdateOutsideCharacter();
        BeginCharacterVisit();
        Invalidate();
    }

    private ToolStripMenuItem CreateCharacterDisplayMenu()
    {
        var menu = new ToolStripMenuItem("캐릭터 표시 위치");
        foreach (var (mode, name) in new[] { (CharacterDisplay.None, "끔"), (CharacterDisplay.Inside, "내부만"),
            (CharacterDisplay.Outside, "외부만"),
            (CharacterDisplay.FreeRoam, "자유 이동"), (CharacterDisplay.FollowMouse, "마우스 따라가기") })
        {
            var item = new ToolStripMenuItem(name) { Tag = mode };
            item.Click += (_, _) => SetCharacterDisplay(mode);
            menu.DropDownItems.Add(item);
        }
        menu.DropDownOpening += (_, _) =>
        {
            foreach (ToolStripMenuItem item in menu.DropDownItems)
                item.Checked = (CharacterDisplay)item.Tag! == settings.CharacterDisplay;
        };
        return menu;
    }

    internal void SetCharacterDisplay(CharacterDisplay mode)
    {
        if (!Enum.IsDefined(mode)) return;
        if (mode == CharacterDisplay.Both) mode = CharacterDisplay.Inside;
        ClearCharacterHover();
        CancelCharacterPress();
        visitStarted = null;
        outsideCharacter?.ReleaseVisitSurface();
        roamingInitialized = false;
        settings.CharacterDisplay = mode;
        if (mode is CharacterDisplay.FreeRoam or CharacterDisplay.FollowMouse) settings.CharacterDesktopMovement = mode;
        UpdateOutsideCharacter();
        Invalidate();
        try { if (liveAnimation) settings.Save(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { MessageBox.Show(this, "캐릭터 표시 설정을 저장하지 못했습니다."); }
    }

    private void UpdateOutsideCharacter(Point? screenPointer = null)
    {
        if (Disposing || IsDisposed) return;
        if (visitStarted is { } started && orangeTime - started >= CharacterVisit.Duration)
        {
            visitStarted = null;
            outsideCharacter?.ReleaseVisitSurface();
            roamingTime = orangeTime;
            Invalidate();
        }
        if (!Visible || (!draggingCharacter && !CharacterVisitActive && !DesktopCharacter && !settings.CharacterDisplay.HasFlag(CharacterDisplay.Outside)))
        {
            outsideCharacter?.Hide();
            return;
        }
        if (outsideCharacter is null)
        {
            outsideCharacter = new OutsideCharacterForm();
            outsideCharacter.PointerPressed += point => BeginCharacterPress(point, fromOutside: true);
            outsideCharacter.PointerMoved += MoveCharacterPress;
            outsideCharacter.PointerReleased += EndCharacterPress;
            outsideCharacter.PointerCanceled += CancelCharacterPress;
            outsideCharacter.BodyHoverChanged += SetCharacterHover;
        }
        outsideCharacter.ClickThrough = false;
        if (draggingCharacter)
        {
            outsideCharacter.UpdatePose(this, orange, dragCenter, orange.Height(DesignSize) * ClientSize.Width / DesignSize.Width,
                0, DesktopCharacter ? roaming.AnimationSeconds : orangeTime, SystemInformation.VirtualScreen, smooth: true,
                mirrorX: dragFacingLeft, effect: CurrentCharacterEffect, reactionProgress: CurrentCharacterReactionProgress);
            return;
        }
        if (DesktopCharacter && !roamingInitialized)
        {
            var start = settings.CharacterDesktopX is float savedX && settings.CharacterDesktopY is float savedY
                ? new PointF(savedX, savedY) : PointToScreen(new Point(ClientSize.Width / 2, 0));
            roaming.Reset(start);
            roaming.Relocate(start, settings.CharacterFacingLeft);
            roaming.Step(.001, Screen.FromControl(this).WorkingArea, orange.Height(DesignSize) * ClientSize.Width / DesignSize.Width);
            roamingTime = orangeTime;
            roamingInitialized = true;
        }
        if (CharacterVisitActive)
        {
            var design = DesignSize;
            float scale = ClientSize.Width / (float)design.Width;
            var pose = AttachedCharacterPose(visitFromOutside);
            var origin = PointToScreen(Point.Empty);
            var center = new PointF(origin.X + pose.Center.X * scale, origin.Y + pose.Center.Y * scale);
            float spriteSize = orange.Height(design) * scale;
            if (DesktopCharacter)
            {
                center = roaming.Position;
                pose = pose with { Angle = 0 };
                roamingTime = orangeTime;
            }
            var area = Screen.FromPoint(Point.Round(center)).WorkingArea;
            var visit = CharacterVisit.PoseAt(orangeTime - visitStarted!.Value, center, spriteSize, pose.Angle, area, orange.Face,
                mirrorX: DesktopCharacter ? roaming.FacingLeft : trackReverse);
            outsideCharacter.UpdatePose(this, orange, visit.Center, visit.Size, visit.Angle, visitAnimationTime, area, smooth: true, visiting: true,
                mirrorX: DesktopCharacter ? roaming.FacingLeft : trackReverse);
        }
        else if (DesktopCharacter)
        {
            PointF? pointer = settings.CharacterDisplay == CharacterDisplay.FollowMouse ? screenPointer ?? Cursor.Position : null;
            var area = pointer is not null && !roaming.Nearby ? DisplayLimits.Envelope(WorkAreas) : Screen.FromPoint(Point.Round(roaming.Position)).WorkingArea;
            float spriteSize = orange.Height(DesignSize) * ClientSize.Width / DesignSize.Width;
            Rectangle? pointerArea = pointer is { } cursor ? Screen.FromPoint(Point.Round(cursor)).WorkingArea : null;
            var center = characterPress is null && !CharacterHoverPaused ? roaming.Step(orangeTime - roamingTime, area, spriteSize, pointer, pointerArea,
                orange.NormalizedBodyBounds) : roaming.Position;
            if (CurrentCharacterEffect != CharacterEffect.None && !CharacterHoverPaused)
            {
                center = CharacterVisual.FitCenter(center, spriteSize, 0, CurrentCharacterEffect,
                    Screen.FromPoint(Point.Round(center)).WorkingArea, CurrentCharacterReactionProgress);
                roaming.ConstrainPosition(center);
            }
            roamingTime = orangeTime;
            outsideCharacter.UpdatePose(this, orange, center, spriteSize, 0, roaming.AnimationSeconds, SystemInformation.VirtualScreen, smooth: true,
                mirrorX: roaming.FacingLeft, effect: CurrentCharacterEffect, reactionProgress: CurrentCharacterReactionProgress);
        }
        else
        {
            float scale = ClientSize.Width / (float)DesignSize.Width;
            var pose = AttachedCharacterPose(true);
            var origin = PointToScreen(Point.Empty);
            outsideCharacter.UpdatePose(this, orange, new PointF(origin.X + pose.Center.X * scale, origin.Y + pose.Center.Y * scale),
                orange.Height(DesignSize) * scale, pose.Angle, characterAnimationTime, SystemInformation.VirtualScreen, mirrorX: trackReverse,
                effect: CurrentCharacterEffect, reactionProgress: CurrentCharacterReactionProgress);
        }
    }

    internal bool BeginCharacterVisit(bool fromOutside = false)
    {
        if (!Visible || settings.CharacterDisplay == CharacterDisplay.None || CharacterVisitActive) return false;
        visitAnimationTime = DesktopCharacter ? roaming.AnimationSeconds : characterAnimationTime;
        ClearCharacterHover();
        visitStarted = orangeTime;
        visitFromOutside = fromOutside || settings.CharacterDisplay == CharacterDisplay.Outside;
        UpdateOutsideCharacter();
        Invalidate();
        return true;
    }

    private bool HitInsideCharacter(PointF point)
    {
        if (CharacterVisitActive || !settings.CharacterDisplay.HasFlag(CharacterDisplay.Inside)) return false;
        for (int button = toolsExpanded ? 0 : 8; button < 9; button++)
            if (ButtonBounds(button).Contains(point)) return false;
        var pose = orange.PoseAt(orangeDistance, DesignSize);
        return orange.HitTestSprite(point, pose.Center, pose.Angle, characterAnimationTime, orange.Height(DesignSize), mirrorX: trackReverse,
            effect: CurrentCharacterEffect, reactionProgress: CurrentCharacterReactionProgress);
    }

    internal void CreateTray()
    {
        if (trayIcon is not null) return;
        trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("창 표시 / 숨기기", null, (_, _) => { if (Visible) HideToTray(); else RestoreFromTray(); });
        var pin = new ToolStripMenuItem("최상단 고정");
        pin.Click += (_, _) => { TogglePin(); pin.Checked = TopMost; };
        trayMenu.Items.Add(pin);
        var characters = new ToolStripMenuItem("캐릭터 선택");
        for (int i = 0; i < OrangeWalker.Characters.Length; i++)
        {
            int selection = i;
            characters.DropDownItems.Add(OrangeWalker.Characters[i].Name, null, (_, _) => SelectCharacter(selection));
        }
        trayMenu.Items.Add(characters);
        trayMenu.Items.Add(CreateCharacterDisplayMenu());
        var effects = new ToolStripMenuItem("아이콘·바 애니메이션") { Checked = settings.VisualEffects };
        effects.Click += (_, _) =>
        {
            settings.VisualEffects = !settings.VisualEffects;
            try { settings.Save(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                settings.VisualEffects = !settings.VisualEffects;
                MessageBox.Show(this, "애니메이션 설정을 저장하지 못했습니다.");
            }
            effects.Checked = settings.VisualEffects;
            Invalidate();
        };
        trayMenu.Items.Add(effects);
        var serviceItems = new List<(UsageSource Source, ToolStripMenuItem Item)>();
        foreach (var source in sources)
        {
            var item = new ToolStripMenuItem(ServiceMenuText(source)) { Checked = source.Enabled };
            item.Click += (_, _) => SetServiceEnabled(source, !source.Enabled);
            trayMenu.Items.Add(item);
            serviceItems.Add((source, item));
        }
        trayMenu.Items.Add("정보…", null, (_, _) => ShowConnections());
        trayMenu.Items.Add("최신 버전 업데이트…", null, async (_, _) => await UpdateAppAsync());
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("종료", null, (_, _) => Close());
        trayMenu.Opening += (_, _) =>
        {
            pin.Checked = TopMost;
            foreach (var service in serviceItems)
            {
                service.Item.Checked = service.Source.Enabled;
                service.Item.Text = ServiceMenuText(service.Source);
            }
            for (int i = 0; i < characters.DropDownItems.Count; i++) ((ToolStripMenuItem)characters.DropDownItems[i]).Checked = selectedCharacter == i;
        };
        trayServiceItems = serviceItems;
        trayIcon = new NotifyIcon { Icon = applicationIcon, Text = "AI 사용량 모니터", ContextMenuStrip = trayMenu, Visible = true };
        trayIcon.DoubleClick += (_, _) => RestoreFromTray();
    }

    private List<(UsageSource Source, ToolStripMenuItem Item)>? trayServiceItems;
    private static string ServiceMenuText(UsageSource source) => source.DisplayName + (source.Gemini ? " 활성화 · 실험적" : " 활성화");
    /// <summary>Tray service toggle texts in menu order, refreshed the same way as when the menu opens.</summary>
    internal string[] TrayServiceTexts => trayServiceItems?.Select(service => ServiceMenuText(service.Source)).ToArray() ?? Array.Empty<string>();
    internal void ClickTrayService(int index) => trayServiceItems![index].Item.PerformClick();
    private int SourceIndex(UsageSource source) => Array.IndexOf(sources, source);

    private bool updatingApp;
    private long nextUpdateCheck = long.MaxValue;
    private readonly CancellationTokenSource updateLifetime = new();

    private void ScheduleUpdateCheck()
    {
        nextUpdateCheck = Environment.TickCount64 + (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        _ = UpdateAppAsync(automatic: true);
    }

    private async Task UpdateAppAsync(bool automatic = false)
    {
        if (updatingApp) return;
        updatingApp = true;
        if (connections is { IsDisposed: false }) connections.SetUpdateStatus("확인 중…");
        try
        {
            var token = updateLifetime.Token;
            if (updateNotice is null)
            {
                // Older installers did not save notes. Recover the current release on first launch.
                try
                {
                    var current = await AppUpdater.GetCurrentReleaseAsync(AppUpdater.CurrentVersion, token);
                    if (current is not null && UpdateNoticeStore.Save(current, noticeDirectory))
                    {
                        updateNotice = UpdateNoticeStore.LoadForCurrentVersion(AppUpdater.CurrentVersion, noticeDirectory);
                        if (connections is { IsDisposed: false }) connections.SetReleaseNotice(updateNotice);
                        Invalidate();
                    }
                }
                catch (Exception error) when (error is HttpRequestException or IOException or System.Text.Json.JsonException or OperationCanceledException) { }
            }
            var release = await AppUpdater.CheckAsync(token);
            token.ThrowIfCancellationRequested();
            Form owner = connections is { IsDisposed: false, Visible: true } ? connections : this;
            if (release is null)
            {
                if (!automatic) MessageBox.Show(owner, $"현재 버전 {AppUpdater.CurrentVersion}입니다. 설치할 새 릴리스가 없습니다.", "업데이트");
                return;
            }
            if (!automatic && MessageBox.Show(owner, $"{release.Version} 버전을 설치하고 모니터를 다시 시작할까요?",
                "업데이트", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            if (connections is { IsDisposed: false }) connections.SetUpdateStatus("다운로드 중…");
            if (trayIcon is not null) trayIcon.Text = "AI 사용량 모니터 · 업데이트 다운로드 중";
            await AppUpdater.InstallAsync(release, token);
            UpdateNoticeStore.Save(release, noticeDirectory);
            Application.Exit();
        }
        catch (Exception ex)
        {
            if (!automatic && !IsDisposed && !Disposing) MessageBox.Show(this, ex.Message, "업데이트 실패", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            updatingApp = false;
            if (connections is { IsDisposed: false }) connections.SetUpdateStatus(null);
            if (!IsDisposed && trayIcon is not null) trayIcon.Text = "AI 사용량 모니터";
        }
    }

    internal void SetServiceEnabled(UsageSource source, bool enabled)
    {
        bool previous = source.Enabled;
        // Several Claude accounts are toggled per folder; a single account keeps using ClaudeEnabled.
        string? accountKey = source.Claude ? source.AccountKey : null;
        bool? previousAccount = accountKey is null ? null : settings.ClaudeAccountSetting(accountKey);
        if (accountKey is null) settings.SetEnabled(source.Kind, enabled);
        else settings.SetClaudeAccountEnabled(accountKey, enabled);
        try { if (liveAnimation) settings.Save(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (accountKey is null) settings.SetEnabled(source.Kind, previous);
            else settings.SetClaudeAccountEnabled(accountKey, previousAccount);
            MessageBox.Show(this, "활성화 설정을 저장하지 못했습니다. 저장 폴더 권한을 확인해 주세요.", "설정 저장 실패", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        source.SetEnabled(enabled);
        if (enabled && liveAnimation) _ = source.TickAsync(true);
    }

    internal void ShowConnections(bool acknowledgeUpdate = false)
    {
        foreach (var source in sources.Where(source => source.Enabled)) _ = source.RefreshAsync();
        if (connections is { IsDisposed: false }) connections.Activate();
        else
        {
            connections = new ConnectionForm(sources, SetServiceEnabled) { TopMost = TopMost };
            connections.SetReleaseNotice(updateNotice);
            connections.UpdateRequested += async (_, _) => await UpdateAppAsync();
            connections.Show(this);
        }
        if (acknowledgeUpdate && HasUnreadUpdate && UpdateNoticeStore.Acknowledge(AppUpdater.CurrentVersion, noticeDirectory))
        {
            updateNotice = updateNotice! with { IsRead = true };
            Invalidate();
        }
    }

    internal void HideToTray()
    {
        visitStarted = null;
        outsideCharacter?.ReleaseVisitSurface();
        orangeTimer.Stop();
        orangeClock.Stop();
        Hide();
    }

    internal async void RestoreFromTray()
    {
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Show(); Activate(); BringToFront();
        if (!liveAnimation) return;
        orangeClock.Start(); orangeTimer.Start();
        await Task.WhenAll(sources.Select(source => source.TickAsync(true)));
    }

    internal void PreviewOrange(double fraction, double seconds)
    {
        orangeDistance = fraction * orange.Perimeter(DesignSize);
        orangeTime = seconds;
        characterAnimationTime = seconds;
        UpdateOutsideCharacter();
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (!liveAnimation || orangeTimer is null || !Visible || interactiveMove) return;
        if (WindowState == FormWindowState.Minimized) HideToTray();
        else { orangeClock.Start(); orangeTimer.Start(); }
    }

    internal void TogglePin()
    {
        TopMost = !TopMost;
        UpdateOutsideCharacter();
        hoverPart = -1;
        Invalidate();
    }

    internal static Rectangle FitBounds(Rectangle proposed, Rectangle area, Size design, int edge = 0)
    {
        double maxScale = Math.Min(area.Width / (double)design.Width, area.Height / (double)design.Height);
        double scale = edge is 3 or 6 ? proposed.Height / (double)design.Height : proposed.Width / (double)design.Width;
        scale = Math.Clamp(scale, Math.Min(0.65, maxScale), maxScale);
        int width = Math.Max(1, Math.Min(area.Width, (int)Math.Round(design.Width * scale)));
        int height = Math.Max(1, Math.Min(area.Height, (int)Math.Round(design.Height * scale)));
        int x = edge is 1 or 4 or 7 ? proposed.Right - width : proposed.Left;
        int y = edge is 3 or 4 or 5 ? proposed.Bottom - height : proposed.Top;
        x = Math.Clamp(x, area.Left, area.Right - width);
        y = Math.Clamp(y, area.Top, area.Bottom - height);
        return new Rectangle(x, y, width, height);
    }

    protected override void SetBoundsCore(int x, int y, int width, int height, BoundsSpecified specified)
    {
        if (width > 0 && height > 0 && WindowState == FormWindowState.Normal)
        {
            var proposed = new Rectangle(x, y, width, height);
            var fitted = DisplayLimits.Fit(proposed, WorkAreas, DesignSize);
            x = fitted.X; y = fitted.Y; width = fitted.Width; height = fitted.Height;
            specified = BoundsSpecified.All;
        }
        base.SetBoundsCore(x, y, width, height, specified);
    }

    protected override void SetClientSizeCore(int width, int height)
    {
        if (width > 0 && height > 0 && WindowState == FormWindowState.Normal)
        {
            var proposed = new Rectangle(Left, Top, width, height);
            var fitted = DisplayLimits.Fit(proposed, WorkAreas, DesignSize);
            width = fitted.Width;
            height = fitted.Height;
        }
        base.SetClientSizeCore(width, height);
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x231) // WM_ENTERSIZEMOVE
        {
            interactiveMove = true;
            orangeTimer.Stop();
            orangeClock.Stop();
        }
        if (message.Msg is 0x214 or 0x216) // WM_SIZING / WM_MOVING
        {
            var proposed = Marshal.PtrToStructure<NativeRect>(message.LParam).Rectangle;
            var fitted = DisplayLimits.Fit(proposed, WorkAreas, DesignSize,
                message.Msg == 0x214 ? message.WParam.ToInt32() : 0);
            Marshal.StructureToPtr(new NativeRect(fitted), message.LParam, false);
            message.Result = (IntPtr)1;
            return;
        }
        base.WndProc(ref message);
        if (message.Msg == 0x232) // WM_EXITSIZEMOVE, including a cancelled drag
        {
            interactiveMove = false;
            if (liveAnimation && Visible && WindowState == FormWindowState.Normal)
            {
                orangeClock.Start();
                orangeTimer.Start();
            }
            Invalidate();
        }
        if (message.Msg == 0x84 && WindowState == FormWindowState.Normal) // WM_NCHITTEST
        {
            long packed = message.LParam.ToInt64();
            var point = PointToClient(new Point(unchecked((short)(packed & 0xffff)), unchecked((short)((packed >> 16) & 0xffff))));
            const int grip = 4;
            bool left = point.X < grip, right = point.X >= ClientSize.Width - grip;
            bool top = point.Y < grip, bottom = point.Y >= ClientSize.Height - grip;
            int hit = top && left ? 13 : top && right ? 14 : bottom && left ? 16 : bottom && right ? 17 :
                left ? 10 : right ? 11 : top ? 12 : bottom ? 15 : 1;
            if (characterPress is not null || HitInsideCharacter(LogicalPoint(point))) hit = 1;
            message.Result = (IntPtr)hit;
        }
        else if (message.Msg == 0x24) // WM_GETMINMAXINFO
        {
            var info = Marshal.PtrToStructure<MinMaxInfo>(message.LParam);
            var area = DisplayLimits.Envelope(WorkAreas);
            var design = DesignSize;
            double maxScale = Math.Min(area.Width / (double)design.Width, area.Height / (double)design.Height);
            double minScale = Math.Min(0.65, maxScale);
            info.MinTrackSize = new NativePoint { X = (int)Math.Round(design.Width * minScale), Y = (int)Math.Round(design.Height * minScale) };
            info.MaxTrackSize = new NativePoint { X = (int)Math.Round(design.Width * maxScale), Y = (int)Math.Round(design.Height * maxScale) };
            Marshal.StructureToPtr(info, message.LParam, false);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        var size = DesignSize;
        g.ScaleTransform(ClientSize.Width / (float)size.Width, ClientSize.Height / (float)size.Height);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        using var divider = new Pen(Color.FromArgb(80, 93, 107));
        foreach (var (source, bounds) in Panels())
        {
            if (bounds.X != 0 || bounds.Y != 0)
            {
                if (vertical) g.DrawLine(divider, 10, bounds.Y, ServiceAreaWidth - 8, bounds.Y);
                else g.DrawLine(divider, bounds.X, 8, bounds.X, RowHeight - 8);
            }
            DrawService(g, source, bounds.X, bounds.Y,
                RemainingColor(100, source.Kind), source.Name);
        }
        if (!draggingCharacter && !CharacterVisitActive && settings.CharacterDisplay.HasFlag(CharacterDisplay.Inside))
        {
            var pose = orange.PoseAt(orangeDistance, size);
            orange.DrawSprite(g, pose.Center, pose.Angle, characterAnimationTime, orange.Height(size), mirrorX: trackReverse,
                effect: CurrentCharacterEffect, reactionProgress: CurrentCharacterReactionProgress,
                alertClip: new RectangleF(PointF.Empty, size));
        }
        if (toolsExpanded)
        {
            DrawButton(g, 0, "", TopMost);
            DrawButton(g, 1, vertical ? "↔" : "↕", vertical);
            DrawButton(g, 2, "＋", false);
            DrawButton(g, 3, "×", false);
            DrawButton(g, 4, "−", false);
            DrawButton(g, 5, "−", false);
            DrawButton(g, 6, "", false);
            DrawButton(g, 7, "", connections is { IsDisposed: false });
        }
        DrawButton(g, 8, "", toolsExpanded);
        var menu = ButtonBounds(8);
        using (var icon = new Pen(BlinkingNoticeButton == 8 ? NoticeInk : LabelColor, 1.5f))
        {
            if (toolsExpanded)
            {
                g.DrawLine(icon, menu.X + 8, menu.Y + 14, menu.X + 14, menu.Y + 20);
                g.DrawLine(icon, menu.X + 14, menu.Y + 20, menu.X + 8, menu.Y + 26);
            }
            else for (int line = 0; line < 3; line++) g.DrawLine(icon, menu.X + 6, menu.Y + 14 + line * 5, menu.X + 16, menu.Y + 14 + line * 5);
        }
        using var border = new Pen(Color.White, 3);
        g.DrawRectangle(border, 1.5f, 1.5f, size.Width - 3, size.Height - 3);
    }

    internal RectangleF ButtonBounds(int button)
    {
        if (button == 8) return new RectangleF(DesignSize.Width - MenuWidth + 4, 5, 22, 40);
        int toolsX = DesignSize.Width - ToolsWidth;
        return new RectangleF(toolsX + 5 + (button >= 6 ? 3 : button % 3) * 22, button < 3 || button == 6 ? 5 : 27, 18, 18);
    }

    private void DrawButton(Graphics g, int button, string label, bool active)
    {
        var area = ButtonBounds(button);
        bool notice = BlinkingNoticeButton == button;
        using var background = new SolidBrush(active ? Color.FromArgb(51, 81, 72) : Color.FromArgb(36, 43, 51));
        using var outline = new Pen(notice ? NoticeInk : button is 2 or 5 ? Color.FromArgb(166, 119, 81) : active ? Color.FromArgb(112, 181, 156) : Color.FromArgb(73, 88, 102));
        g.FillRectangle(background, area);
        g.DrawRectangle(outline, area.X, area.Y, area.Width, area.Height);
        Color ink = notice ? NoticeInk : active ? Color.FromArgb(160, 224, 194) : LabelColor;
        if (button is not (0 or 6 or 7))
        {
            if (label.Length > 0) DrawText(g, label, buttonFont, ink, area, true);
            return;
        }
        var saved = g.Save();
        g.TranslateTransform(area.X + 9, area.Y + 9);
        using var pen = new Pen(ink, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        if (button == 0)
        {
            g.RotateTransform(30);
            g.DrawPolygon(pen, new PointF[] { new(-3,-5), new(3,-5), new(2,-1), new(4,2), new(-4,2), new(-2,-1) });
            g.DrawLine(pen, 0, 2, 0, 6);
        }
        else if (button == 6)
        {
            using var paw = new SolidBrush(ink);
            g.FillEllipse(paw, -3.6f, -.5f, 7.2f, 5.7f);
            g.FillEllipse(paw, -5.6f, -3, 2.8f, 3.6f);
            g.FillEllipse(paw, -1.5f, -5.7f, 3, 4);
            g.FillEllipse(paw, 2.8f, -3, 2.8f, 3.6f);
        }
        else
        {
            g.DrawEllipse(pen, -6, -6, 12, 12);
            g.DrawLine(pen, 0, -3, 0, .5f);
            using var dot = new SolidBrush(ink);
            g.FillEllipse(dot, -1, 2.5f, 2, 2);
        }
        g.Restore(saved);
    }

    private static Icon LoadApplicationIcon()
    {
        using var stream = typeof(MonitorForm).Assembly.GetManifestResourceStream("AppIcon.ico")!;
        using var icon = new Icon(stream, 32, 32);
        return (Icon)icon.Clone();
    }

    private static Bitmap LoadLogo(string resource)
    {
        using var stream = typeof(MonitorForm).Assembly.GetManifestResourceStream(resource)!;
        using var image = Image.FromStream(stream);
        return new Bitmap(image, 64, 64);
    }

    private bool RefreshSpinActive(UsageSource source) => source.Refreshing ||
        SourceIndex(source) is var index && index >= 0 && refreshStarts[index] >= 0 && Environment.TickCount64 - refreshStarts[index] < 800;

    internal static RectangleF ServiceIconBounds(Rectangle panel) => new(panel.X + 18, panel.Y + 3, 36, 27);

    private void DrawBrand(Graphics g, string name, Color color, RectangleF area, double phase, bool hasPlan)
    {
        if (!settings.VisualEffects) { DrawText(g, name, brandFont, color, area, true); return; }
        using var transform = g.Transform;
        var elements = transform.Elements;
        float scale = Math.Max(MathF.Sqrt(elements[0] * elements[0] + elements[1] * elements[1]),
            MathF.Sqrt(elements[2] * elements[2] + elements[3] * elements[3]));
        float rasterScale = Math.Max(1, MathF.Ceiling(scale * 4) / 4);
        if (brandRasterScale != rasterScale)
        {
            ClearBrandGlyphs();
            brandRasterScale = rasterScale;
        }
        const int padding = 2;
        var key = (name, color.ToArgb());
        if (!brandGlyphs.TryGetValue(key, out var glyphs))
        {
            glyphs = name.Select(character => character.ToString())
                .Select(glyph =>
                {
                    float width = g.MeasureString(glyph, brandFont, PointF.Empty, brandFormat).Width;
                    var image = new Bitmap((int)Math.Ceiling((width + padding * 2) * rasterScale),
                        (int)Math.Ceiling((brandFont.GetHeight(g) + padding * 2) * rasterScale), System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    image.SetResolution(g.DpiX, g.DpiY);
                    using var raster = Graphics.FromImage(image);
                    raster.ScaleTransform(rasterScale, rasterScale);
                    raster.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                    using var brush = new SolidBrush(color);
                    raster.DrawString(glyph, brandFont, brush, new PointF(padding, padding), brandFormat);
                    return (image, width);
                }).ToArray();
            brandGlyphs.Add(key, glyphs);
        }
        float x = area.X + (area.Width - glyphs.Sum(glyph => glyph.Width)) / 2;
        float y = area.Y + (area.Height - brandFont.GetHeight(g)) / 2;
        var saved = g.Save();
        // Rasterize once, then interpolate coverage between pixels instead of snapping DrawString to its grid.
        g.InterpolationMode = InterpolationMode.Bilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        // Keep the interpolated lower edge above the plan's first ink row.
        if (hasPlan) g.SetClip(new RectangleF(area.X, area.Y - 3, area.Width, 15), CombineMode.Intersect);
        for (int index = 0; index < glyphs.Length; index++)
        {
            float offset = (hasPlan ? 1.3f : 2f) * (float)-Math.Sin(phase * Math.PI * 2 / 1.8 - index * .65);
            var image = glyphs[index].Image;
            g.DrawImage(image, new RectangleF(x - padding, y + offset - padding, image.Width / rasterScale, image.Height / rasterScale),
                new RectangleF(0, 0, image.Width, image.Height), GraphicsUnit.Pixel);
            x += glyphs[index].Width;
        }
        g.Restore(saved);
    }

    private void ClearBrandGlyphs()
    {
        foreach (var glyphs in brandGlyphs.Values)
            foreach (var glyph in glyphs) glyph.Image.Dispose();
        brandGlyphs.Clear();
    }

    private void DrawService(Graphics g, UsageSource source, int x, int y, Color accent, string name)
    {
        var saved = g.Save();
        g.InterpolationMode = InterpolationMode.Bilinear;
        var motion = iconMotion[Math.Max(0, SourceIndex(source)) % iconMotion.Length];
        double cycle = (EffectTime + motion.Offset) / motion.Period;
        double t = Math.Min(1, (cycle - Math.Floor(cycle)) / .82);
        g.TranslateTransform(x + 36, y + 17);
        if (RefreshSpinActive(source))
        {
            double elapsed = Math.Max(0, Environment.TickCount64 - refreshStarts[SourceIndex(source)]);
            // Clockwise full turns have no scale change during a requested refresh.
            g.RotateTransform((float)(elapsed % 800 / 800 * 360));
            g.ScaleTransform(.76f, .76f);
        }
        else if (settings.VisualEffects)
        {
            float pulse = (float)Math.Sin(t * Math.PI);
            g.RotateTransform((float)(360 * t * t * (3 - 2 * t)) * ((long)cycle % 2 == 0 ? 1 : -1));
            float scale = 1 - .45f * pulse;
            g.ScaleTransform(scale, scale);
        }
        g.DrawImage(source.Gemini ? geminiLogo : source.Claude ? claudeLogo : gptLogo, new Rectangle(-13, -13, 26, 26));
        g.Restore(saved);
        string? plan = source.Data?.PlanLabel;
        string? account = source.AccountLabel;
        bool secondLine = plan is not null || account is not null;
        DrawBrand(g, name, accent, new RectangleF(x + 3, y + (secondLine ? 28 : 31), 66, 13),
            EffectTime + motion.Offset, secondLine);
        if (account is not null)
        {
            // Several Claude accounts: the account label goes under the brand, with the plan when it still fits.
            var area = new RectangleF(x + 2, y + 39, 68, 8);
            string text = plan is null ? account : account + " · " + plan;
            if (plan is not null && g.MeasureString(text, accountFont, PointF.Empty, StringFormat.GenericTypographic).Width > area.Width) text = account;
            DrawText(g, text, accountFont, TimeColor, area, true);
        }
        else if (plan is not null) DrawText(g, source.Gemini ? "CLI · " + plan : plan, planFont, TimeColor, new RectangleF(x + 2, y + 39, 68, 8), true);
        if (!source.Enabled || source.Connecting)
        {
            DrawText(g, source.Enabled ? "브라우저 로그인 대기 중" : "비활성 · 연결 관리에서 켜기", valueFont,
                source.Enabled ? LabelColor : Muted, new RectangleF(x + 79, y + 10, 400, 30));
            return;
        }
        bool outdated = source.Failed || source.Data is null || DateTimeOffset.UtcNow - source.Data.Retrieved > TimeSpan.FromMinutes(2);
        using var dot = new SolidBrush(outdated ? Color.FromArgb(211, 157, 92) : accent);
        g.FillEllipse(dot, x + 70, y + 34, 4, 4);
        bool pro = UsesPremiumPalette(source.Kind, source.Data);
        bool weeklyOnly = PanelWidth(source) < ServiceWidth;
        if (!weeklyOnly)
            DrawQuota(g, source.Data?.FiveHour, x + 79, y, source.Data?.PrimaryLabel ?? (source.Gemini ? "모델1" : "5시간"), source.Kind, outdated, 200, pro);
        string weeklyTitle = source.Data?.SecondaryLabel ?? (source.Gemini ? "모델2" : "주간");
        if (source.Claude && source.Data is { ScopedWeekly.Count: > 0 } scopedData)
            DrawScopedWeekly(g, scopedData.Weekly, weeklyTitle, scopedData.ScopedWeekly[0], x + (weeklyOnly ? 79 : 289), y, source.Kind, outdated, pro);
        else
            DrawQuota(g, source.Data?.Weekly, x + (weeklyOnly ? 79 : 289), y, weeklyTitle, source.Kind, outdated, 200, pro);
    }

    /// <summary>Model-scoped weekly limit (e.g. Fable) present: the weekly gauge becomes two stacked compact bars, all models on top.</summary>
    private void DrawScopedWeekly(Graphics g, Quota? weekly, string title, ScopedQuota scoped, int x, int y, ServiceKind kind, bool outdated, bool pro, int width = 200)
    {
        DrawQuota(g, weekly, x, y + 4, title, kind, outdated, width, pro, compact: true);
        DrawQuota(g, scoped.Quota, x, y + 25, scoped.Label, kind, outdated, width, pro, compact: true, crimson: true);
    }

    // Compact gauge: 15px text line over a 6px bar (y+15..y+21), so two fit in one 50px row.
    // Fonts are 0.5px smaller than the first cut so the top line keeps a gap from the cell border.
    private readonly Font compactLabelFont = new("맑은 고딕", 10f, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly Font compactValueFont = new("맑은 고딕", 10.5f, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly Font compactTimeFont = new("맑은 고딕", 10f, FontStyle.Regular, GraphicsUnit.Pixel);

    // Fable bar fill: blend the band toward crimson (text stays untouched). The <=20% warning band is left
    // as-is, so its bright pink-red stays distinguishable from the darker crimson-tinted normal bands.
    private static readonly Color Crimson = Color.FromArgb(200, 24, 60);
    internal static Color CrimsonTint(Color c, float amount = .55f) => Color.FromArgb(
        (int)(c.R + (Crimson.R - c.R) * amount), (int)(c.G + (Crimson.G - c.G) * amount), (int)(c.B + (Crimson.B - c.B) * amount));

    internal static Color RemainingColor(double remaining, bool isClaude)
    {
        if (remaining <= 20) return Color.FromArgb(255, 112, 124);
        if (isClaude)
            return remaining >= 80 ? Color.FromArgb(255, 180, 116) :
                remaining >= 60 ? Color.FromArgb(248, 205, 139) :
                remaining >= 40 ? Color.FromArgb(255, 174, 153) : Color.FromArgb(247, 145, 189);
        return remaining >= 80 ? Color.FromArgb(81, 221, 190) :
            remaining >= 60 ? Color.FromArgb(149, 224, 121) :
            remaining >= 40 ? Color.FromArgb(244, 215, 102) : Color.FromArgb(255, 169, 96);
    }

    internal void DrawQuota(Graphics g, Quota? quota, int x, int y, string title, bool isClaude, bool outdated)
        => DrawQuota(g, quota, x, y, title, isClaude ? ServiceKind.Claude : ServiceKind.Codex, outdated);

    private static Color RemainingColor(double remaining, ServiceKind kind)
    {
        if (kind != ServiceKind.Gemini) return RemainingColor(remaining, kind == ServiceKind.Claude);
        return remaining <= 20 ? Color.FromArgb(255, 112, 124) : remaining >= 80 ? Color.FromArgb(135, 190, 255) :
            remaining >= 60 ? Color.FromArgb(166, 181, 255) : remaining >= 40 ? Color.FromArgb(204, 174, 255) : Color.FromArgb(255, 184, 126);
    }

    internal static bool UsesPremiumPalette(ServiceKind kind, Snapshot? data) => data is not null &&
        (kind == ServiceKind.Codex ? data.CodexPro : kind == ServiceKind.Claude && data.PlanLabel is "Max" or "Max 5x" or "Max 20x");

    private static Brush ProFill(float x, float y, float length, Color band, bool crimson = false)
    {
        Color Tint(Color c) => crimson ? CrimsonTint(c) : c;
        var brush = new LinearGradientBrush(new RectangleF(x, y, Math.Max(1, length), 7), band, band, 0f);
        brush.InterpolationColors = new ColorBlend {
            Positions = [0, .22f, .48f, .73f, 1],
            Colors = [band, Tint(Color.FromArgb(55, 225, 232)), Tint(Color.FromArgb(108, 135, 255)),
                    Tint(Color.FromArgb(207, 111, 255)), Tint(Color.FromArgb(255, 131, 177))]
        };
        return brush;
    }

    private void DrawQuota(Graphics g, Quota? quota, int x, int y, string title, ServiceKind kind, bool outdated, int width = 200, bool pro = false, bool compact = false, bool crimson = false)
    {
        bool valid = quota is not null && !quota.Expired;
        // Normal: text y+7..26, bar y+31..40 (7px fill). Compact: text y..15, bar y+15..21 (4px fill).
        int textY = compact ? 0 : 7, textH = compact ? 15 : 19, barY = compact ? 15 : 31, fillH = compact ? 4 : 7;
        var label = compact ? compactLabelFont : labelFont;
        var valueF = compact ? compactValueFont : valueFont;
        var timeF = compact ? compactTimeFont : timeFont;
        DrawText(g, title, label, pro ? Color.FromArgb(238, 197, 255) : LabelColor, new RectangleF(x, y + textY, 36, textH));
        var remaining = valid ? $"{quota!.Remaining:0.#}% 남음" : quota?.Expired == true ? "확인 중" : "—";
        var color = valid ? RemainingColor(pro ? 100 : quota!.Remaining, kind) : Muted;
        DrawText(g, remaining, valueF, color, new RectangleF(x + 36, y + textY, 71, textH));
        var band = crimson && valid && (pro || quota!.Remaining > 20) ? CrimsonTint(color) : color;
        string countdown = Countdown(quota?.Reset);
        if (countdown.Length > 0 && g.IsVisible(new RectangleF(x + 107, y + textY, width - 107, textH)))
        {
            var state = g.Save();
            float measured = g.MeasureString(countdown, timeF).Width + 2;
            g.TranslateTransform(x + 107, y + textY);
            g.ScaleTransform(Math.Min(1, (width - 107) / measured), 1);
            DrawText(g, countdown, timeF, TimeColor, new RectangleF(0, 0, measured, textH));
            g.Restore(state);
        }
        using var track = new SolidBrush(Color.FromArgb(12, 16, 22));
        using var outline = new Pen(outdated ? Color.FromArgb(211, 157, 92) : Color.FromArgb(151, 166, 185));
        g.FillRectangle(track, x, y + barY, width, fillH + 2);
        if (valid)
        {
            float length = (float)((width - 2) * quota!.Remaining / 100);
            if (settings.VisualEffects && length > 1)
            {
                double t = EffectTime + (int)kind * .41;
                var state = g.Save();
                g.SetClip(new RectangleF(x + 1, y + barY + 1, length, fillH), CombineMode.Intersect);
                using Brush palette = pro ? ProFill(x + 1, y + barY + 1, length, band, crimson) : new SolidBrush(band);
                if (palette is LinearGradientBrush rainbow) rainbow.WrapMode = WrapMode.TileFlipX;
                using var lightA = LightWave(64, pro ? .48f : .22f);
                using var lightB = LightWave(91, pro ? .54f : .28f);
                for (int row = 0; row < fillH; row++)
                {
                    float v = row / (float)(fillH - 1);
                    float bend = (float)Math.Sin(v * 3.5 + t * 1.7);
                    if (palette is LinearGradientBrush gradient)
                    {
                        gradient.ResetTransform();
                        gradient.TranslateTransform(bend * Math.Min(length * .14f, 17), 0);
                    }
                    float line = y + barY + 1 + row;
                    g.FillRectangle(palette, x + 1, line, length, 1);
                    lightA.ResetTransform();
                    lightA.TranslateTransform(x + 1 + (float)(t * 28 % 64) + bend * 13, 0);
                    lightB.ResetTransform();
                    lightB.TranslateTransform(x + 1 + (float)(t * 19 % 91) + (float)Math.Sin(v * 4.1 - t * 1.1) * 18, 0);
                    g.FillRectangle(lightA, x + 1, line, length, 1);
                    g.FillRectangle(lightB, x + 1, line, length, 1);
                }
                g.Restore(state);
            }
            else
            {
                using Brush fill = pro ? ProFill(x + 1, y + barY + 1, length, band, crimson) : new SolidBrush(band);
                g.FillRectangle(fill, x + 1, y + barY + 1, length, fillH);
            }
        }
        g.DrawRectangle(outline, x + 0.5f, y + barY + 0.5f, width - 1, fillH + 1);
    }

    private static LinearGradientBrush LightWave(int period, float strength)
    {
        var brush = new LinearGradientBrush(new Rectangle(0, 0, period, 7), Color.FromArgb(0, Color.White),
            Color.FromArgb((int)(strength * 255), Color.White), 0f);
        brush.SetSigmaBellShape(.5f);
        return brush;
    }

    internal static string Countdown(DateTimeOffset? reset)
    {
        if (reset is null) return "";
        var left = reset.Value - DateTimeOffset.UtcNow;
        if (left <= TimeSpan.Zero) return "초기화 여부 확인 중";
        if (left.TotalDays >= 1) return $"{(int)left.TotalDays}일 {left.Hours}시간 후";
        if (left.TotalHours >= 1) return $"{(int)left.TotalHours}시간 {left.Minutes}분 후";
        return $"{Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))}분 후";
    }

    private static void DrawText(Graphics g, string text, Font font, Color color, RectangleF area, bool centered = false)
    {
        if (!g.IsVisible(area)) return;
        using var brush = new SolidBrush(color);
        using var format = new StringFormat { Alignment = centered ? StringAlignment.Center : StringAlignment.Near,
            LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        g.DrawString(text, font, brush, area, format);
    }

    private PointF LogicalPoint(Point point) => new(point.X * DesignSize.Width / (float)ClientSize.Width,
        point.Y * DesignSize.Height / (float)ClientSize.Height);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (characterPress is not null) { MoveCharacterPress(PointToScreen(e.Location)); return; }
        var point = LogicalPoint(e.Location);
        bool overCharacter = HitInsideCharacter(point);
        SetCharacterHover(overCharacter);
        if (overCharacter)
        {
            Cursor = Cursors.Hand;
            hoverPart = -20;
            tooltip.SetToolTip(this, "캐릭터 클릭: 가까이 보기");
            return;
        }
        int button = -1;
        for (int i = toolsExpanded ? 0 : 8; i < 9; i++) if (ButtonBounds(i).Contains(point)) { button = i; break; }
        var source = Panels().FirstOrDefault(p => p.Bounds.Contains((int)point.X, (int)point.Y)).Source;
        int service = source is null ? -1 : (int)source.Kind;
        int part = button >= 0 ? button + 3 : service;
        bool overIcon = Panels().Any(panel => ServiceIconBounds(panel.Bounds).Contains(point));
        Cursor = button >= 0 || overIcon ? Cursors.Hand : Cursors.SizeAll;
        if (part == hoverPart) return;
        hoverPart = part;
        if (button >= 0)
        {
            tooltip.SetToolTip(this, button switch { 0 => TopMost ? "최상단 고정 해제" : "최상단 고정", 1 => vertical ? "가로 모드로 전환" : "세로 모드로 전환", 2 => "캐릭터 크기 키우기", 3 => "종료", 4 => "트레이로 숨기기", 5 => "캐릭터 크기 줄이기", 6 => "캐릭터 선택", 7 => "정보", _ => toolsExpanded ? "버튼 목록 접기" : "버튼 목록 펼치기" });
            return;
        }
        tooltip.SetToolTip(this, source is null || point.X >= ServiceAreaWidth ? "" : "아이콘 클릭: 연결 새로고침");
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Right) { ShowConnections(); return; }
        if (e.Button != MouseButtons.Left) return;
        var point = LogicalPoint(e.Location);
        if (HitInsideCharacter(point)) { BeginCharacterPress(PointToScreen(e.Location), fromOutside: false); return; }
        for (int i = toolsExpanded ? 0 : 8; i < 9; i++)
        {
            if (!ButtonBounds(i).Contains(point)) continue;
            switch (i) { case 0: TogglePin(); break; case 1: ToggleLayout(); break; case 2: ChangeOrangeSize(4); break; case 3: Close(); break; case 4: HideToTray(); break; case 5: ChangeOrangeSize(-4); break; case 6: characterMenu.Show(this, new Point(e.X, e.Y)); break; case 7: ShowConnections(acknowledgeUpdate: true); break; case 8: ToggleTools(); break; }
            return;
        }
        foreach (var panel in Panels())
        {
            if (!ServiceIconBounds(panel.Bounds).Contains(point)) continue;
            _ = panel.Source.RefreshAsync();
            return;
        }
        var screen = PointToScreen(e.Location);
        var position = (IntPtr)unchecked((screen.Y << 16) | (screen.X & 0xffff));
        ReleaseCapture();
        SendMessage(Handle, 0xA1, (IntPtr)2, position);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (!IsDisposed) { updateLifetime.Cancel(); updateLifetime.Dispose(); }
            timer.Dispose(); tooltip.Dispose();
            connections?.Close();
            outsideCharacter?.Dispose();
            snapPreview?.Dispose();
            orangeTimer.Dispose(); orangeClock.Stop(); orange.Dispose();
            trayIcon?.Dispose(); trayMenu?.Dispose(); characterMenu.Dispose();
            foreach (var icon in characterIcons) icon.Dispose();
            foreach (var source in sources) source.Changed -= RefreshDisplay;
            applicationIcon.Dispose(); gptLogo.Dispose(); claudeLogo.Dispose(); geminiLogo.Dispose();
            labelFont.Dispose(); valueFont.Dispose(); timeFont.Dispose(); brandFont.Dispose(); buttonFont.Dispose(); planFont.Dispose(); accountFont.Dispose();
            compactLabelFont.Dispose(); compactValueFont.Dispose(); compactTimeFont.Dispose();
            brandFormat.Dispose();
            ClearBrandGlyphs();
        }
        base.Dispose(disposing);
    }
}
