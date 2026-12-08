using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using CodexContinue;
using IOPath = System.IO.Path;

static class Beta14Checks
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    static readonly CodexService.SendResult Sent = new(CodexService.SendOutcome.Sent, "accepted");

    public static void SettingsOrderAndDarkBlackContrast() => WithConnectedWindow(main =>
    {
        var root = (Grid)main.Content;
        SwitchTo(main, "Settings");
        Pump(420);

        // 1. Settings row order: Accent -> Language (3rd) -> Transparency (4th)
        var lblAccent = Find<FrameworkElement>(main, "LblAccent");
        var lblLang = Find<FrameworkElement>(main, "LblLang");
        var lblTransparency = Find<FrameworkElement>(main, "LblTransparency");
        double yAccent = lblAccent.TranslatePoint(new Point(), root).Y;
        double yLang = lblLang.TranslatePoint(new Point(), root).Y;
        double yTrans = lblTransparency.TranslatePoint(new Point(), root).Y;
        Require(yAccent < yLang && yLang < yTrans,
            $"Settings General order wrong: AccentY={yAccent:0.##}, LangY={yLang:0.##}, TransparencyY={yTrans:0.##}");

        // 2. Follow system rightmost across Theme, Accent, Language
        var tLight = Find<RadioButton>(main, "ThemeLight");
        var tDark = Find<RadioButton>(main, "ThemeDark");
        var tSys = Find<RadioButton>(main, "ThemeSystem");
        Require(LeftX(tLight, root) < LeftX(tDark, root) && LeftX(tDark, root) < LeftX(tSys, root),
            "Theme options must end with ThemeSystem on the far right");

        var accentTags = Find<Panel>(main, "AccentOptions").Children.OfType<RadioButton>().ToArray();
        Require(string.Join(",", accentTags.Select(r => (string)r.Tag)) == "blue,black,green,gray,pink,system",
            $"AccentOptions tag order mismatch: {string.Join(",", accentTags.Select(r => r.Tag))}");
        Require(LeftX(accentTags[^2], root) < LeftX(accentTags[^1], root),
            "AccentSystem must sit on the far right of AccentOptions");

        var lZh = Find<RadioButton>(main, "LangZh");
        var lEn = Find<RadioButton>(main, "LangEn");
        var lSys = Find<RadioButton>(main, "LangSystem");
        Require(LeftX(lZh, root) < LeftX(lEn, root) && LeftX(lEn, root) < LeftX(lSys, root),
            "Language options must end with LangSystem on the far right");

        // 3. Dark mode + Black accent contrast & toggle thumb visibility
        Find<RadioButton>(main, "LangZh").IsChecked = true;
        Find<RadioButton>(main, "ThemeDark").IsChecked = true;
        accentTags.Single(r => (string)r.Tag == "black").IsChecked = true;
        Pump(450);

        var accentCol = ResColor("AccentBrush");
        var accentTextCol = ResColor("AccentTextBrush");
        var wellCol = ResColor("WellBrush");
        var accentInkCol = ResColor("AccentInkBrush");

        double ratioBtn = ContrastRatio(accentCol, accentTextCol);
        double ratioCard = ContrastRatio(accentCol, wellCol);
        double ratioInk = ContrastRatio(accentInkCol, wellCol);
        Require(ratioBtn >= 7.0, $"Dark+Black AccentBrush vs AccentTextBrush contrast too low: {ratioBtn:0.00}");
        Require(ratioCard >= 7.0, $"Dark+Black AccentBrush vs WellBrush contrast too low: {ratioCard:0.00}");
        Require(ratioInk >= 7.0, $"Dark+Black AccentInkBrush vs WellBrush contrast too low: {ratioInk:0.00}");

        Capture(root, "b14-dark-black-settings.png");

        // Switch to Home/Auto to check ChkQuotaContinue thumb contrast and capture
        SwitchTo(main, "Auto");
        Pump(420);

        var chk = Find<CheckBox>(main, "ChkQuotaContinue");
        chk.IsChecked = true;
        chk.ApplyTemplate();
        Pump(320);
        var thumbOn = chk.Template.FindName("SwitchThumbOnCore", chk) as FrameworkElement;
        Require(thumbOn != null, "Missing SwitchThumbOnCore in FluentToggleSwitch template");
        Require(thumbOn!.Opacity > 0.9, $"Checked FluentToggleSwitch thumb should be visible, got Opacity={thumbOn.Opacity:0.00}");
        Color thumbFill = thumbOn switch
        {
            Border b when b.Background is SolidColorBrush sb => sb.Color,
            Shape sh when sh.Fill is SolidColorBrush sb => sb.Color,
            _ => throw new Exception($"Unexpected SwitchThumbOnCore fill type: {thumbOn.GetType().Name}")
        };
        double thumbContrast = ContrastRatio(accentCol, thumbFill);
        Require(thumbContrast >= 7.0, $"Dark+Black switch thumb contrast too low: {thumbContrast:0.00}");

        Capture(root, "b14-dark-black-home.png");
    });

    public static void FrostedAcrylicGlass() => WithConnectedWindow(main =>
    {
        var root = (Grid)main.Content;
        SwitchTo(main, "Settings");
        Pump(380);

        // Toggle glass ON
        Find<RadioButton>(main, "ThemeLight").IsChecked = true;
        Find<Panel>(main, "AccentOptions").Children.OfType<RadioButton>().Single(r => (string)r.Tag == "blue").IsChecked = true;
        Find<RadioButton>(main, "TransparencyOn").IsChecked = true;
        Pump(480);

        Console.WriteLine($"Beta14 glass status: Requested={ThemeManager.TransparencyRequested}, Enabled={ThemeManager.TransparencyEnabled}");
        Require(ThemeManager.TransparencyRequested, "TransparencyRequested did not turn on");
        if (ThemeManager.TransparencyEnabled)
        {
            var wellLight = ResColor("WellBrush");
            var canvasLight = ResColor("CanvasBrush");
            Require(wellLight.A < 180 && canvasLight.A < 180,
                $"Light glass mode did not soften Well/Canvas alpha: Well.A={wellLight.A}, Canvas.A={canvasLight.A}");
        }
        Capture(root, "b14-glass-light.png");

        Find<RadioButton>(main, "ThemeDark").IsChecked = true;
        Pump(480);
        if (ThemeManager.TransparencyEnabled)
        {
            var wellDark = ResColor("WellBrush");
            var canvasDark = ResColor("CanvasBrush");
            Require(wellDark.A < 180 && canvasDark.A < 180,
                $"Dark glass mode did not soften Well/Canvas alpha: Well.A={wellDark.A}, Canvas.A={canvasDark.A}");
        }
        Capture(root, "b14-glass-dark.png");

        // Restore opaque and verify full alpha restoration
        Find<RadioButton>(main, "TransparencyOff").IsChecked = true;
        Pump(480);
        Require(ResColor("WellBrush").A == 255 && ResColor("CanvasBrush").A == 255,
            $"Disabling glass did not restore opaque 255 alpha: Well.A={ResColor("WellBrush").A}, Canvas.A={ResColor("CanvasBrush").A}");
    });

    public static void LogBadgesAlignmentAndFilterSlide() => WithConnectedWindow(main =>
    {
        var root = (Grid)main.Content;
        Loc.Set(Loc.Lang.Zh);
        Find<RadioButton>(main, "ThemeLight").IsChecked = true;
        Find<RadioButton>(main, "LangZh").IsChecked = true;
        Pump(240);

        // Clear initial connect log to get crisp showcase rows
        var logs = (System.Collections.IList)Field<object>(main, "_logEntries");
        logs.Clear();
        Invoke(main, "RebuildLogRowsFromEntries");

        var catType = typeof(MainWindow).GetNestedType("LogCategory", BindingFlags.NonPublic)!;
        var catConnect = Enum.Parse(catType, "Connect");
        var catDetect = Enum.Parse(catType, "Detect");
        var catRun = Enum.Parse(catType, "Run");
        var catSend = Enum.Parse(catType, "Send");

        // Healthy multi-badge -> Green + Green
        Array okCats = Array.CreateInstance(catType, 2);
        okCats.SetValue(catConnect, 0);
        okCats.SetValue(catDetect, 1);
        Invoke(main, "WriteLogBadges", okCats, new[] { false, false }, "成功连接 Codex 并获取额度信息", null, null, null);

        // Mixed multi-badge -> Green [连接] + Red [检测]
        Invoke(main, "WriteLogBadges", okCats, new[] { false, true }, "成功连接 Codex，未获取到额度信息。请检查网络配置", null, null, null);

        // Failed single badge -> Red [检测]
        Invoke(main, "WriteLogStatus", catDetect, true, "未获取到额度信息。请确保网络配置正常访问", null, Array.Empty<string>());

        // Healthy single badge -> Green [检测]
        Invoke(main, "WriteLogStatus", catDetect, false, "已更新额度信息，当前剩余 76%", null, new[] { "76%" });

        // Normal run -> Green [运行]
        Invoke(main, "WriteLogStatus", catRun, false, "自动续跑开启，2 个对话共计 3 个提示词待发送", null, Array.Empty<string>());

        SwitchTo(main, "Log");
        Pump(420);

        var okFg = ResColor("OkBrush");
        var okBg = ResColor("OkBgBrush");
        var errFg = ResColor("ErrBrush");
        var errBg = ResColor("ErrBgBrush");

        var logList = Find<StackPanel>(main, "LogList");
        Require(logList.Children.Count == 5, $"Expected 5 log rows, got {logList.Children.Count}");

        // Row 0: [Connect Ok, Detect Ok]
        VerifyBadgeColors((Border)logList.Children[0], 0, okFg, okBg, "Row 0 badge 0 should be green");
        VerifyBadgeColors((Border)logList.Children[0], 1, okFg, okBg, "Row 0 badge 1 should be green");
        // Row 1: [Connect Ok, Detect Err]
        VerifyBadgeColors((Border)logList.Children[1], 0, okFg, okBg, "Row 1 badge 0 should be green");
        VerifyBadgeColors((Border)logList.Children[1], 1, errFg, errBg, "Row 1 badge 1 should be red");
        // Row 2: [Detect Err]
        VerifyBadgeColors((Border)logList.Children[2], 0, errFg, errBg, "Row 2 badge 0 should be red");
        // Row 3: [Detect Ok]
        VerifyBadgeColors((Border)logList.Children[3], 0, okFg, okBg, "Row 3 badge 0 should be green");

        // Verify fixed 68px timestamp width in session mode & strict column X alignment
        var grid0 = (Grid)((StackPanel)((Border)logList.Children[0]).Child).Children[0];
        var grid3 = (Grid)((StackPanel)((Border)logList.Children[3]).Child).Children[0];
        Require(Math.Abs(grid0.ColumnDefinitions[0].Width.Value - 72) < 0.5,
            $"Session timestamp col width expected 72, got {grid0.ColumnDefinitions[0].Width.Value}");
        var stamp0 = (TextBlock)grid0.Children[0];
        Require(stamp0.FontFamily.Source.Contains("HFSandBeach", StringComparison.OrdinalIgnoreCase),
            $"Timestamp font should use HFSandBeach, got '{stamp0.FontFamily.Source}'");
        double pillPanelX0 = ((FrameworkElement)grid0.Children[1]).TranslatePoint(new Point(), root).X;
        double pillPanelX3 = ((FrameworkElement)grid3.Children[1]).TranslatePoint(new Point(), root).X;
        Require(Math.Abs(pillPanelX0 - pillPanelX3) < 0.5,
            $"Badge column X misaligned across rows: {pillPanelX0:0.##} vs {pillPanelX3:0.##}");

        // Verify Log filter order: Conn -> Run -> Alert -> All (rightmost)
        var fConn = Find<RadioButton>(main, "LogFilterConn");
        var fRun = Find<RadioButton>(main, "LogFilterRun");
        var fAlert = Find<RadioButton>(main, "LogFilterAlert");
        var fAll = Find<RadioButton>(main, "LogFilterAll");
        Require(LeftX(fConn, root) < LeftX(fRun, root) &&
                LeftX(fRun, root) < LeftX(fAlert, root) &&
                LeftX(fAlert, root) < LeftX(fAll, root),
            "Log filters must place '全部' (LogFilterAll) on the far right");

        Capture(root, "b14-log-light-zh.png");

        // Verify persistent timestamp fixed width 148px
        Find<RadioButton>(main, "LogModePersistent").IsChecked = true;
        Pump(80);
        Invoke(main, "WriteLogStatus", catSend, false, "已发送 短任务 任务提示词至 对话甲 对话", null, Array.Empty<string>());
        Pump(80);
        var gridPersist = (Grid)((StackPanel)((Border)logList.Children[^1]).Child).Children[0];
        Require(Math.Abs(gridPersist.ColumnDefinitions[0].Width.Value - 156) < 0.5,
            $"Persistent timestamp col width expected 156, got {gridPersist.ColumnDefinitions[0].Width.Value}");
        Find<RadioButton>(main, "LogModeSession").IsChecked = true;
        Pump(80);

        // Switch to Dark mode for log showcase screenshot + sliding filter pill test
        Find<RadioButton>(main, "ThemeDark").IsChecked = true;
        Pump(320);
        Capture(root, "b14-log-dark-zh.png");

        // Verify smooth sliding of LogFilterPill between LogFilterAll -> LogFilterConn -> LogFilterAll
        var host = Find<FrameworkElement>(main, "LogFilterHost");
        var pill = Find<FrameworkElement>(main, "LogFilterPill");
        double allTargetX = fAll.TranslatePoint(new Point(), host).X;
        double connTargetX = fConn.TranslatePoint(new Point(), host).X;
        double pillStart = ((TranslateTransform)pill.RenderTransform).X;
        Require(Math.Abs(pillStart - allTargetX) < 3.0,
            $"Initial LogFilterPill X={pillStart:0.##} not aligned to LogFilterAll X={allTargetX:0.##}");

        var frames = new List<double>();
        EventHandler onRender = (_, _) => frames.Add(((TranslateTransform)pill.RenderTransform).X);
        if (SystemParameters.ClientAreaAnimation) CompositionTarget.Rendering += onRender;
        try
        {
            fConn.IsChecked = true;
            if (SystemParameters.ClientAreaAnimation)
            {
                var pt = (TranslateTransform)pill.RenderTransform;
                bool animated = pt.HasAnimatedProperties;
                var swAnim = Stopwatch.StartNew();
                while (pt.HasAnimatedProperties && swAnim.Elapsed < TimeSpan.FromMilliseconds(1500)) Pump(30);
                Pump(30);
                bool hadIntermediate = frames.Any(v => v < pillStart - 5.0 && v > connTargetX + 5.0);
                Require(animated && hadIntermediate,
                    $"LogFilterPill should slide smoothly rather than snap (animated={animated}, start={pillStart:0.##}, target={connTargetX:0.##}, frames=[{string.Join(",", frames.Take(12).Select(v => v.ToString("0.#")))}])");
            }
            else
            {
                Pump(100);
            }
        }
        finally
        {
            CompositionTarget.Rendering -= onRender;
        }
        double connFinalX = ((TranslateTransform)pill.RenderTransform).X;
        Require(Math.Abs(connFinalX - connTargetX) < 3.0,
            $"LogFilterPill X={connFinalX:0.##} did not land on LogFilterConn X={connTargetX:0.##}");

        fAll.IsChecked = true;
        var ptBack = (TranslateTransform)pill.RenderTransform;
        var swBack = Stopwatch.StartNew();
        while (ptBack.HasAnimatedProperties && swBack.Elapsed < TimeSpan.FromMilliseconds(1500)) Pump(30);
        Pump(30);
        double backAllX = ptBack.X;
        Require(Math.Abs(backAllX - allTargetX) < 3.0,
            $"LogFilterPill did not slide back to LogFilterAll: {backAllX:0.##} vs {allTargetX:0.##}");

        // Pinned [任务] badge blue (healthy) vs red (disconnected / unknown quota)
        SwitchTo(main, "Auto");
        Pump(360);
        var threads = new List<CodexService.RunningThread> { new("t-pin", "核心工作区", true, true) };
        Set(main, "_threads", threads);
        Invoke(main, "RefreshTargetThread");
        var combo = Find<ComboBox>(main, "ConvoPick");
        combo.SelectedIndex = 0;
        Find<CheckBox>(main, "ChkMultiPrompt").IsChecked = true;
        Find<TextBox>(main, "BoxPrompt").Text = "继续优化透明磨砂与日志对齐";
        DateTime fakeNow = new(2026, 12, 8, 12, 0, 0);
        Set(main, "_clock", (Func<DateTime>)(() => fakeNow));
        var snaps = new Dictionary<string, CodexService.ThreadTurnSnapshot>
        {
            ["t-pin"] = new(CodexService.ThreadLifecycleState.Running, "turn-1", null, fakeNow)
        };
        Set(main, "_readTurnSnapshot", (Func<string?, CodexService.ThreadTurnSnapshot>)(id => snaps[id!]));
        Set(main, "_sendQueued", (Func<string, string?, Task<CodexService.SendResult>>)((_, _) => Task.FromResult(Sent)));
        Set(main, "_snap", new QuotaSnapshot(QuotaState.Ready, fakeNow.AddHours(3), "ok", UsedPercent: 25, WeeklyPercent: 8, ObservedAt: fakeNow));
        Invoke(main, "Arm");
        Pump(150);

        var pinnedList = Find<StackPanel>(main, "PinnedTasksList");
        Require(pinnedList.Children.Count == 1, "Expected 1 pinned task row");
        var pinnedBadge0 = (Border)((Grid)pinnedList.Children[0]).Children[0];
        var blueFg = ResColor("TaskBlueBrush");
        var blueBg = ResColor("TaskBlueBgBrush");
        VerifySingleBadge(pinnedBadge0, blueFg, blueBg, "Healthy pinned [任务] badge must use TaskBlue");

        // Disconnected -> pinned [任务] badge turns Red
        Set(main, "_isDisconnected", true);
        Invoke(main, "RefreshPinnedTaskBar");
        Pump(120);
        pinnedBadge0 = (Border)((Grid)pinnedList.Children[0]).Children[0];
        var darkErrFg = ResColor("ErrBrush");
        var darkErrBg = ResColor("ErrBgBrush");
        VerifySingleBadge(pinnedBadge0, darkErrFg, darkErrBg, "Disconnected pinned [任务] badge must turn ErrBrush red");

        SwitchTo(main, "Log");
        Pump(360);
        Capture(root, "b14-log-pinned-err.png");
    });

    public static void SmoothScrollAndRoundedCardClip() => WithConnectedWindow(main =>
    {
        var root = (Grid)main.Content;
        Find<RadioButton>(main, "ThemeDark").IsChecked = true;
        Find<Panel>(main, "AccentOptions").Children.OfType<RadioButton>().Single(r => (string)r.Tag == "blue").IsChecked = true;
        Pump(240);

        // Verify all ScrollViewers + UpdateNotes have SmoothScroll.IsEnabled == true & MenuScroll disables CanContentScroll
        foreach (string svName in new[] { "RunScroll", "CommandBodyScroll", "AttachScroll", "SettingsScroll", "LogScroll" })
        {
            var sv = Find<ScrollViewer>(main, svName);
            Require(SmoothScroll.GetIsEnabled(sv), $"SmoothScroll.IsEnabled not enabled on {svName}");
        }
        var convoPick = Find<ComboBox>(main, "ConvoPick");
        convoPick.ApplyTemplate();
        var menuScroll = convoPick.Template.FindName("MenuScroll", convoPick) as ScrollViewer;
        Require(menuScroll != null && SmoothScroll.GetIsEnabled(menuScroll) && !ScrollViewer.GetCanContentScroll(menuScroll),
            "MenuScroll must enable SmoothScroll.IsEnabled and set CanContentScroll=False");
        Require(SmoothScroll.GetIsEnabled(Find<DependencyObject>(main, "UpdateNotes")),
            "SmoothScroll.IsEnabled not enabled on UpdateNotes");

        // Switch to Settings at standard minimum height so SettingsScroll is scrollable
        main.Height = 800;
        SwitchTo(main, "Settings");
        Pump(420);

        var scroll = Find<ScrollViewer>(main, "SettingsScroll");
        var genCard = Find<ContentControl>(main, "GeneralSettingsCard");
        scroll.UpdateLayout();
        Require(scroll.ScrollableHeight > 80, $"Expected SettingsScroll to be scrollable at height 800, got {scroll.ScrollableHeight:0.##}");

        scroll.ScrollToVerticalOffset(0);
        Pump(120);
        Require(genCard.Clip == null, "Top-aligned GeneralSettingsCard should not have a Scroll clip");

        if (SystemParameters.ClientAreaAnimation)
        {
            var scrollFrames = new List<double>();
            EventHandler onScrollRender = (_, _) =>
            {
                double v = scroll.VerticalOffset;
                if (scrollFrames.Count == 0 || Math.Abs(scrollFrames[^1] - v) > 0.05)
                    scrollFrames.Add(v);
            };
            CompositionTarget.Rendering += onScrollRender;
            try
            {
                // Synthetic wheel events drive nonlinear deceleration over multiple frames
                scroll.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent,
                    Source = scroll
                });
                scroll.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent,
                    Source = scroll
                });
                Pump(480);
            }
            finally
            {
                CompositionTarget.Rendering -= onScrollRender;
            }
            double offFinal = scroll.VerticalOffset;
            bool hasIntermediate = scrollFrames.Any(v => v > 2.0 && v < offFinal - 2.0);
            Require(offFinal > 80 && scrollFrames.Count >= 3 && hasIntermediate,
                $"SmoothScroll did not animate progressively across frames: final={offFinal:0.##}, frames=[{string.Join(",", scrollFrames.Take(12).Select(v => v.ToString("0.##")))}]");
        }
        else
        {
            scroll.ScrollToVerticalOffset(110);
            Pump(80);
        }

        // Scroll slightly more to guarantee GeneralSettingsCard top goes past SettingsScroll top
        if (scroll.VerticalOffset < 60)
        {
            scroll.ScrollToVerticalOffset(95);
            Pump(120);
        }
        Invoke(main, "UpdateSettingsCardClips");
        Pump(80);

        genCard.ApplyTemplate();
        var cardFace = genCard.Template?.FindName("CardFace", genCard) as Border
            ?? throw new Exception("Missing CardFace in NeuCard template");
        var cardCaster = genCard.Template?.FindName("CardCaster", genCard) as Border
            ?? throw new Exception("Missing CardCaster in NeuCard template");
        Require(genCard.Clip == null,
            $"GeneralSettingsCard outer clip must stay null to preserve floating shadow, got {genCard.Clip?.GetType().Name}");
        Require(cardFace.Clip is RectangleGeometry rg && rg.RadiusX == 16 && rg.RadiusY == 16 && rg.Rect.Y > 0,
            $"Scrolled-out CardFace must keep rounded top clip (RadiusX/Y=16, Y>0); got {cardFace.Clip?.GetType().Name}");
        Require(cardCaster.Margin.Top > 0,
            $"Scrolled-out CardCaster Margin.Top must track scrolled face edge (>0), got {cardCaster.Margin.Top:0.##}");

        Capture(root, "b14-settings-scrolled-clip.png");

        // Returning to top clears clip cleanly
        scroll.ScrollToVerticalOffset(0);
        Pump(120);
        Invoke(main, "UpdateSettingsCardClips");
        Require(genCard.Clip == null && cardFace.Clip == null, "Returning SettingsScroll to offset 0 must clear GeneralSettingsCard/CardFace clip");
    });

    static void WithConnectedWindow(Action<MainWindow> action)
    {
        string settingsPath = IOPath.Combine(IOPath.GetTempPath(), $"b14-cfg-{Guid.NewGuid():N}.json");
        string logsPath = IOPath.Combine(IOPath.GetTempPath(), $"b14-logs-{Guid.NewGuid():N}.json");
        var prevSync = SynchronizationContext.Current;
        var sProp = typeof(AppSettings).GetProperty("FilePathOverride", BindingFlags.Static | BindingFlags.NonPublic)!;
        var lProp = typeof(MainWindow).GetProperty("LogFilePathOverride", BindingFlags.Static | BindingFlags.NonPublic)!;
        string? prevS = (string?)sProp.GetValue(null);
        string? prevL = (string?)lProp.GetValue(null);
        sProp.SetValue(null, settingsPath);
        lProp.SetValue(null, logsPath);
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));

        var main = new MainWindow { Width = 1140, Height = 800, ShowActivated = false };
        try
        {
            Set(main, "_probeCodexRunning", (Func<bool>)(() => true));
            Set(main, "_probeQuota", (Func<QuotaSnapshot>)(() => new(QuotaState.Ready, DateTime.Now.AddHours(3), "b14", UsedPercent: 22, WeeklyPercent: 9, ObservedAt: DateTime.Now)));
            Set(main, "_probeAccount", (Func<RateLimitsClient.AccountInfo?>)(() => new("beta14@example.com", "pro")));
            Set(main, "_probeThreads", (Func<List<CodexService.RunningThread>>)(() => new() { new("t1", "Alpha Workspace", false, true) }));
            UpdateChecks.IsolateLoadedWindow(main);
            Set(main, "_scanTask", Task.CompletedTask);
            main.Show();
            Pump(60);
            Invoke(main, "BeginConnect");
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(3.0))
            {
                Pump(50);
                if (Field<bool>(main, "_materialMainEntered") && !Field<DispatcherTimer>(main, "_connectTimer").IsEnabled)
                    break;
            }
            Pump(260);
            action(main);
        }
        finally
        {
            try { ThemeManager.SetTransparency(false, Application.Current, animate: false); } catch { }
            Field<DispatcherTimer>(main, "_scanTimer").Stop();
            Field<DispatcherTimer>(main, "_reconnectTimer").Stop();
            Field<DispatcherTimer>(main, "_connectTimer").Stop();
            Field<DispatcherTimer>(main, "_taskMonitorTimer").Stop();
            Set(main, "_forceClose", true);
            main.Close();
            SynchronizationContext.SetSynchronizationContext(prevSync);
            sProp.SetValue(null, prevS);
            lProp.SetValue(null, prevL);
            if (File.Exists(settingsPath)) try { File.Delete(settingsPath); } catch { }
            if (File.Exists(logsPath)) try { File.Delete(logsPath); } catch { }
        }
    }

    static void SwitchTo(MainWindow main, string viewName)
    {
        var vm = typeof(MainWindow).GetNestedType("ViewMode", BindingFlags.NonPublic)!;
        Invoke(main, "SwitchView", Enum.Parse(vm, viewName));
    }

    static double LeftX(FrameworkElement el, UIElement relativeTo) => el.TranslatePoint(new Point(), relativeTo).X;

    static Color ResColor(string key) => ((SolidColorBrush)Application.Current.FindResource(key)).Color;

    static double RelativeLuminance(Color c)
    {
        static double Linear(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
    }

    static double ContrastRatio(Color a, Color b)
    {
        double l1 = RelativeLuminance(a);
        double l2 = RelativeLuminance(b);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    static void VerifyBadgeColors(Border logRow, int badgeIndex, Color expectedFg, Color expectedBg, string message)
    {
        var stack = (StackPanel)logRow.Child;
        var grid = (Grid)stack.Children[0];
        var pillPanel = (StackPanel)grid.Children[1];
        var badge = (Border)pillPanel.Children[badgeIndex];
        VerifySingleBadge(badge, expectedFg, expectedBg, message);
    }

    static void VerifySingleBadge(Border badge, Color expectedFg, Color expectedBg, string message)
    {
        var fg = ((SolidColorBrush)((TextBlock)badge.Child).Foreground).Color;
        var bg = ((SolidColorBrush)badge.Background).Color;
        Require(fg == expectedFg && bg == expectedBg,
            $"{message} (got fg={fg}, bg={bg}; expected fg={expectedFg}, bg={expectedBg})");
    }

    static void Capture(FrameworkElement target, string fileName)
    {
        target.UpdateLayout();
        Pump(80);
        int w = Math.Max(1, (int)Math.Ceiling(target.ActualWidth));
        int h = Math.Max(1, (int)Math.Ceiling(target.ActualHeight));
        var bounds = new Rect(0, 0, target.ActualWidth, target.ActualHeight);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle((Brush)Application.Current.FindResource("WindowCanvasBrush"), null, bounds);
            dc.DrawRectangle(new VisualBrush(target) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = bounds }, null, bounds);
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        string dir = IOPath.Combine(AppContext.BaseDirectory, "Artifacts");
        Directory.CreateDirectory(dir);
        using var fs = File.Create(IOPath.Combine(dir, fileName));
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        enc.Save(fs);
    }

    static T Find<T>(MainWindow main, string name) where T : class =>
        main.FindName(name) as T ?? throw new Exception("Missing control " + name);

    static object? Invoke(MainWindow main, string name, params object?[] args)
    {
        var methods = typeof(MainWindow).GetMethods(Private)
            .Where(m => m.Name == name && m.GetParameters().Length == args.Length)
            .ToArray();
        if (methods.Length != 1) throw new Exception($"Expected 1 overload for {name}({args.Length}), found {methods.Length}");
        return methods[0].Invoke(main, args);
    }

    static T Field<T>(MainWindow main, string name) =>
        (T)(typeof(MainWindow).GetField(name, Private) ?? throw new Exception("Missing field " + name)).GetValue(main)!;

    static void Set(MainWindow main, string name, object value) =>
        (typeof(MainWindow).GetField(name, Private) ?? throw new Exception("Missing field " + name)).SetValue(main, value);

    static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }

    static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
