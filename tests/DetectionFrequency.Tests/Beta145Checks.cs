using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CodexContinue;
using IOPath = System.IO.Path;

static class Beta145Checks
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    const int GwlStyle = -16;
    const long NativeFrameMask = 0x00C00000L | 0x00040000L | 0x00080000L | 0x00020000L | 0x00010000L; // WS_CAPTION | WS_THICKFRAME | WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    static extern IntPtr GetWindowLongPtr64(IntPtr hwnd, int nIndex);

    [DllImport("user32.dll")]
    static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("dwmapi.dll")]
    static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);

    [StructLayout(LayoutKind.Sequential)]
    struct RectI { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo { public int cbSize; public RectI rcMonitor, rcWork; public uint dwFlags; }

    public static void MinSizeAndNativeTransitions() => WithConnectedWindow(main =>
    {
        IntPtr hwnd = new WindowInteropHelper(main).Handle;
        Require(hwnd != IntPtr.Zero, "Window handle missing after Show");

        var mi = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
        GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref mi);
        double scale = Math.Max(96, GetDpiForWindow(hwnd)) / 96d;
        double workW = (mi.rcWork.Right - mi.rcWork.Left) / scale;
        double workH = (mi.rcWork.Bottom - mi.rcWork.Top) / scale;
        double expectedMinW = Math.Min(1140, workW);
        double expectedMinH = Math.Min(800, workH);
        if (Math.Abs(scale - 1.5) < 0.01 && workW >= 1140 && workH >= 800)
        {
            Require(Math.Abs(expectedMinW * scale - 1710) < 2 && Math.Abs(expectedMinH * scale - 1200) < 2,
                $"Expected 1710x1200 px at 144 DPI, got {expectedMinW * scale:0.##}x{expectedMinH * scale:0.##}");
        }

        Require(main.WindowStyle == WindowStyle.SingleBorderWindow,
            $"WindowStyle must stay SingleBorderWindow for native DWM transitions, got {main.WindowStyle}");
        Require(Math.Abs(main.MinWidth - expectedMinW) < 1.5 && Math.Abs(main.MinHeight - expectedMinH) < 1.5,
            $"Unexpected MinWidth/MinHeight: actual={main.MinWidth:0.##}x{main.MinHeight:0.##}, expected={expectedMinW:0.##}x{expectedMinH:0.##}");

        // Shrinking below floor must clamp; enlarging above floor must succeed
        main.Width = 760;
        main.Height = 520;
        Pump(80);
        Require(main.ActualWidth >= expectedMinW - 1.5 && main.ActualHeight >= expectedMinH - 1.5,
            $"Window shrank below minimum floor: actual={main.ActualWidth:0.##}x{main.ActualHeight:0.##}");

        main.Width = Math.Min(1280, workW);
        main.Height = Math.Min(820, workH);
        Pump(80);
        Require(main.ActualWidth >= Math.Min(1280, workW) - 2.0 && main.ActualHeight >= Math.Min(820, workH) - 2.0,
            $"Window failed to enlarge above default floor: actual={main.ActualWidth:0.##}x{main.ActualHeight:0.##}");

        main.Width = expectedMinW;
        main.Height = expectedMinH;
        Pump(80);

        // Native overlapped style bits + DWM transitions enabled
        long style0 = GetWindowLongPtr64(hwnd, GwlStyle).ToInt64();
        Require((style0 & NativeFrameMask) == NativeFrameMask,
            $"Missing native Win32 frame bits initially: 0x{style0:X}");
        DwmGetWindowAttribute(hwnd, 3, out int forceDisabled, 4);
        Require(forceDisabled == 0, $"DWMWA_TRANSITIONS_FORCEDISABLED unexpectedly enabled ({forceDisabled})");

        // Maximize -> Restore -> Minimize -> Restore via native system commands
        var maxBtn = Find<Button>(main, "BtnMaximize");
        var minBtn = Find<Button>(main, "BtnMin");

        maxBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump(240);
        Require(main.WindowState == WindowState.Maximized, "Maximize button did not maximize window");
        Require((GetWindowLongPtr64(hwnd, GwlStyle).ToInt64() & NativeFrameMask) == NativeFrameMask,
            "Native frame bits lost when maximized");

        maxBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump(240);
        Require(main.WindowState == WindowState.Normal, "Second maximize click did not restore window");
        Require((GetWindowLongPtr64(hwnd, GwlStyle).ToInt64() & NativeFrameMask) == NativeFrameMask,
            "Native frame bits lost after restore");

        minBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump(150);
        Require(main.WindowState == WindowState.Minimized, "Minimize button did not minimize window");

        Invoke(main, "RestoreFromTray");
        Pump(220);
        Require(main.WindowState == WindowState.Normal && main.IsVisible,
            "RestoreFromTray failed to restore minimized window cleanly");
        Require((GetWindowLongPtr64(hwnd, GwlStyle).ToInt64() & NativeFrameMask) == NativeFrameMask,
            "Native frame bits lost after tray restore");
    });

    public static void SettingsScrollShadowAndFooter() => WithConnectedWindow(main =>
    {
        var root = (Grid)main.Content;
        Find<RadioButton>(main, "LangZh").IsChecked = true;
        Find<RadioButton>(main, "ThemeDark").IsChecked = true;
        Find<Panel>(main, "AccentOptions").Children.OfType<RadioButton>().Single(r => (string)r.Tag == "blue").IsChecked = true;
        SwitchTo(main, "Settings");
        Pump(420);

        var scroll = Find<ScrollViewer>(main, "SettingsScroll");
        var content = Find<FrameworkElement>(main, "SettingsContent");
        var genCard = Find<ContentControl>(main, "GeneralSettingsCard");
        scroll.UpdateLayout();
        Require(content.Margin.Bottom >= 48,
            $"Settings bottom breathing room too small: Bottom={content.Margin.Bottom:0.##}");
        Require(scroll.ScrollableHeight > 80,
            $"SettingsScroll should be scrollable at 800px height, got {scroll.ScrollableHeight:0.##}");

        scroll.ScrollToVerticalOffset(0);
        Pump(100);
        Invoke(main, "UpdateSettingsCardClips");
        Require(scroll.OpacityMask == null, "At scroll offset 0 SettingsScroll.OpacityMask must be null");

        // Scroll slightly so first card moves partway above top edge
        scroll.ScrollToVerticalOffset(95);
        Pump(120);
        Invoke(main, "UpdateSettingsCardClips");
        Pump(60);

        genCard.ApplyTemplate();
        var casterWrap = genCard.Template?.FindName("CardCasterWrap", genCard) as FrameworkElement
            ?? throw new Exception("Missing CardCasterWrap in NeuCard");
        var caster = genCard.Template?.FindName("CardCaster", genCard) as Border
            ?? throw new Exception("Missing CardCaster in NeuCard");
        var face = genCard.Template?.FindName("CardFace", genCard) as Border
            ?? throw new Exception("Missing CardFace in NeuCard");

        Require(genCard.Clip == null, "Outer GeneralSettingsCard clip must remain null so ambient shadow stays intact");
        Require(casterWrap.Visibility == Visibility.Visible, "CardCasterWrap must stay visible while card remains on screen");
        Require(caster.Margin.Top > 0 && caster.CornerRadius.TopLeft > 0,
            $"CardCaster must shift down with rounded top corner: Margin.Top={caster.Margin.Top:0.##}, r={caster.CornerRadius.TopLeft:0.##}");
        Require(face.Clip is RectangleGeometry rg && rg.RadiusX == 16 && rg.RadiusY == 16 && rg.Rect.Y > 0,
            $"CardFace clip must curve top edge with RadiusX/Y=16: {face.Clip?.GetType().Name}");
        Require(scroll.OpacityMask == null,
            "Scrolled SettingsScroll must keep OpacityMask=null (no top fade mask)");

        Capture(root, "b146-settings-scrolled-dark.png");

        Find<RadioButton>(main, "ThemeLight").IsChecked = true;
        Pump(280);
        Invoke(main, "UpdateSettingsCardClips");
        Pump(60);
        Capture(root, "b146-settings-scrolled-light.png");

        Find<RadioButton>(main, "ThemeDark").IsChecked = true;
        Pump(260);

        // Scroll all the way to bottom to verify footer breathing room
        scroll.ScrollToBottom();
        Pump(120);
        Invoke(main, "UpdateSettingsCardClips");
        Pump(60);
        var aboutCard = Find<FrameworkElement>(main, "AboutSettingsCard");
        double aboutBottom = aboutCard.TranslatePoint(new Point(0, aboutCard.ActualHeight), scroll).Y;
        Require(scroll.ViewportHeight - aboutBottom >= 40,
            $"AboutSettingsCard sits too close to viewport bottom: space={scroll.ViewportHeight - aboutBottom:0.##}");

        Capture(root, "b145-settings-bottom.png");
    });

    public static void InputFocusGutterAndWheelSpeed() => WithConnectedWindow(main =>
    {
        var root = (Grid)main.Content;
        Loc.Set(Loc.Lang.Zh);
        Find<RadioButton>(main, "LangZh").IsChecked = true;
        Find<RadioButton>(main, "ThemeLight").IsChecked = true;
        Find<Panel>(main, "AccentOptions").Children.OfType<RadioButton>().Single(r => (string)r.Tag == "blue").IsChecked = true;
        SwitchTo(main, "Auto");
        Pump(360);

        var bodyGrid = Find<Grid>(main, "CommandBodyGrid");
        var strategyHost = Find<FrameworkElement>(main, "StrategyContentHost");
        var queuePanel = Find<FrameworkElement>(main, "PromptQueuePanel");
        var chkMulti = Find<CheckBox>(main, "ChkMultiPrompt");
        var box = Find<TextBox>(main, "BoxPrompt");
        var ring = Find<FrameworkElement>(main, "PromptRing");
        chkMulti.IsChecked = true;
        Pump(240);

        Require(box.BorderThickness == new Thickness(0), $"NeuInput BorderThickness expected 0, got {box.BorderThickness}");
        Require(box.Padding == new Thickness(11, 9, 11, 9), $"NeuInput Padding expected 11,9,11,9, got {box.Padding}");
        Require(bodyGrid.Margin.Left >= 12 && bodyGrid.Margin.Right >= 12,
            $"CommandBodyGrid horizontal shadow gutter too tight: {bodyGrid.Margin}");
        Require(strategyHost.Margin.Left <= -10 && strategyHost.Margin.Right <= -10 &&
                queuePanel.Margin.Left >= 10 && queuePanel.Margin.Right >= 10,
            $"StrategyContentHost/PromptQueuePanel horizontal shadow gutter missing: host={strategyHost.Margin}, queue={queuePanel.Margin}");

        // Fill multi-line text so BoxPrompt's internal scroll viewer overflows significantly
        box.Text = string.Join("\n", Enumerable.Range(1, 18).Select(i => $"第 {i} 行提示词内容，用于测试多行输入时的滚轮灵敏度与平滑衰减。"));
        box.ApplyTemplate();
        var innerHost = box.Template.FindName("PART_ContentHost", box) as ScrollViewer
            ?? throw new Exception("Missing PART_ContentHost inside BoxPrompt");
        Pump(100);
        Require(innerHost.ScrollableHeight > 60, $"Multi-line BoxPrompt should be scrollable, got {innerHost.ScrollableHeight:0.##}");
        Require(SmoothScroll.GetIsEnabled(innerHost), "SmoothScroll.IsEnabled must be active on BoxPrompt PART_ContentHost");

        // Focus prompt and verify smooth glow halo without clipping
        main.Activate();
        box.Focus();
        Pump(380);
        Require(ring.Opacity >= 0.80, $"Focused PromptRing opacity expected >= 0.80, got {ring.Opacity:0.00}");
        Require(ring.Clip == null, "PromptRing should not carry any clipping geometry");

        Capture(root, "b146-home-focus-light.png");

        Find<Panel>(main, "AccentOptions").Children.OfType<RadioButton>().Single(r => (string)r.Tag == "black").IsChecked = true;
        Pump(260);
        box.Focus();
        Pump(240);
        Capture(root, "b146-home-focus-black.png");

        Find<Panel>(main, "AccentOptions").Children.OfType<RadioButton>().Single(r => (string)r.Tag == "blue").IsChecked = true;
        Find<RadioButton>(main, "ThemeDark").IsChecked = true;
        Pump(320);
        box.Focus();
        Pump(240);
        Capture(root, "b146-home-focus-dark.png");

        // Verify a single wheel tick (-120) scrolls multi-line input responsively (>= 45px) and smoothly
        innerHost.ScrollToVerticalOffset(0);
        Pump(60);
        var frames = new List<double>();
        EventHandler onRender = (_, _) =>
        {
            double y = innerHost.VerticalOffset;
            if (frames.Count == 0 || Math.Abs(frames[^1] - y) > 0.05) frames.Add(y);
        };
        if (SystemParameters.ClientAreaAnimation) CompositionTarget.Rendering += onRender;
        try
        {
            innerHost.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
            {
                RoutedEvent = UIElement.PreviewMouseWheelEvent,
                Source = innerHost
            });
            Pump(480);
        }
        finally
        {
            CompositionTarget.Rendering -= onRender;
        }
        double scrolled = innerHost.VerticalOffset;
        Require(scrolled >= 45.0, $"Single mouse wheel step on multi-line prompt too insensitive: scrolled={scrolled:0.##}px");
        if (SystemParameters.ClientAreaAnimation)
        {
            bool hasMid = frames.Any(v => v > 1.0 && v < scrolled - 1.0);
            Require(frames.Count >= 3 && hasMid,
                $"BoxPrompt wheel scroll should animate smoothly across frames: final={scrolled:0.##}, frames=[{string.Join(",", frames.Take(10).Select(v => v.ToString("0.##")))}]");
        }
    });

    public static void LogTypographyAndAdaptiveIcons() => WithConnectedWindow(main =>
    {
        var root = (Grid)main.Content;
        Loc.Set(Loc.Lang.Zh);
        Find<RadioButton>(main, "LangZh").IsChecked = true;
        Find<RadioButton>(main, "ThemeLight").IsChecked = true;
        Find<Panel>(main, "AccentOptions").Children.OfType<RadioButton>().Single(r => (string)r.Tag == "blue").IsChecked = true;
        Pump(220);

        // 1. Native crisp LogPage typography, Ideal filter rendering & HFSandBeach timestamps
        var logPage = Find<DependencyObject>(main, "LogPage");
        Require(TextOptions.GetTextFormattingMode(logPage) == TextFormattingMode.Ideal,
            $"LogPage must use TextFormattingMode.Ideal, got {TextOptions.GetTextFormattingMode(logPage)}");
        Require(TextOptions.GetTextRenderingMode(logPage) == TextRenderingMode.ClearType,
            "LogPage must use TextRenderingMode.ClearType");
        var filterAll = Find<DependencyObject>(main, "LogFilterAll");
        Require(TextOptions.GetTextFormattingMode(filterAll) == TextFormattingMode.Ideal &&
                TextOptions.GetTextRenderingMode(filterAll) == TextRenderingMode.ClearType,
            "LogFilterAll must use Ideal + ClearType for crisp glyph outlines");

        string logFont = ((FontFamily)Application.Current.FindResource("LogFont")).Source;
        string monoFont = ((FontFamily)Application.Current.FindResource("MonoTimeFont")).Source;
        Require(!logFont.Contains("Noto", StringComparison.OrdinalIgnoreCase) &&
                logFont.Contains("Segoe UI Variable Text", StringComparison.OrdinalIgnoreCase) &&
                logFont.Contains("Microsoft YaHei UI", StringComparison.OrdinalIgnoreCase),
            $"LogFont must use undistorted native Windows UI fonts, got '{logFont}'");
        Require(monoFont.Contains("HFSandBeach", StringComparison.OrdinalIgnoreCase),
            $"MonoTimeFont must use HFSandBeach, got '{monoFont}'");

        var catType = typeof(MainWindow).GetNestedType("LogCategory", BindingFlags.NonPublic)!;
        var catConn = Enum.Parse(catType, "Connect");
        var catDet = Enum.Parse(catType, "Detect");
        var catRun = Enum.Parse(catType, "Run");
        var catSend = Enum.Parse(catType, "Send");

        var logs = (System.Collections.IList)Field<object>(main, "_logEntries");
        logs.Clear();
        Invoke(main, "RebuildLogRowsFromEntries");

        Array cats2 = Array.CreateInstance(catType, 2);
        cats2.SetValue(catConn, 0);
        cats2.SetValue(catDet, 1);
        Invoke(main, "WriteLogBadges", cats2, new[] { false, false }, "成功连接 Codex 并获取额度信息", null, null, null);
        Invoke(main, "WriteLogBadges", cats2, new[] { false, true }, "成功连接 Codex，未获取到额度信息。请检查网络配置", null, null, null);
        Invoke(main, "WriteLogStatus", catDet, false, "已更新额度信息，当前剩余 82%", null, new[] { "82%" });
        Invoke(main, "WriteLogStatus", catRun, false, "自动续跑开启，2 个对话共计 3 个提示词待发送", null, Array.Empty<string>());
        Invoke(main, "WriteLogStatus", catSend, false, "已发送 评估 v1.4.6 .... 任务提示词至 Codex 主线程 对话", null, Array.Empty<string>());

        SwitchTo(main, "Log");
        Pump(380);
        Capture(root, "b146-log-light.png");

        Find<RadioButton>(main, "ThemeDark").IsChecked = true;
        Pump(320);
        Capture(root, "b146-log-dark.png");

        // 2. Embedded 15-frame app-white.ico verification
        var whiteInfo = Application.GetResourceStream(new Uri("pack://application:,,,/CodexContinue;component/app-white.ico", UriKind.Absolute));
        Require(whiteInfo != null, "Missing app-white.ico pack resource");
        using (var s = whiteInfo!.Stream)
        using (var br = new BinaryReader(s))
        {
            ushort reserved = br.ReadUInt16();
            ushort type = br.ReadUInt16();
            ushort count = br.ReadUInt16();
            Require(reserved == 0 && type == 1 && count == 15,
                $"app-white.ico must be 15-frame ICO, got reserved={reserved}, type={type}, count={count}");
        }

        // 3. Adaptive taskbar & tray icon switching follows SystemUsesLightTheme dynamically
        var overrideProp = typeof(ThemeManager).GetProperty("SystemUsesLightThemeOverride", BindingFlags.Static | BindingFlags.NonPublic)!;
        var prevOverride = overrideProp.GetValue(null);
        var taskbarProp = typeof(MainWindow).GetProperty("IsUsingWhiteTaskbarIcon", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var tray = Field<object>(main, "_tray");
        var trayWhiteProp = tray.GetType().GetProperty("IsUsingWhiteIcon", BindingFlags.Instance | BindingFlags.NonPublic)!;
        try
        {
            bool curSystemLight = true;
            overrideProp.SetValue(null, (Func<bool>)(() => curSystemLight));

            // System dark taskbar -> white icon
            curSystemLight = false;
            Invoke(main, "ApplySystemTaskbarIcon");
            Require((bool)taskbarProp.GetValue(main)! && (bool)trayWhiteProp.GetValue(tray)!,
                "Dark Windows taskbar must switch taskbar and tray icons to app-white.ico");

            // System light taskbar -> black icon
            curSystemLight = true;
            Invoke(main, "ApplySystemTaskbarIcon");
            Require(!(bool)taskbarProp.GetValue(main)! && !(bool)trayWhiteProp.GetValue(tray)!,
                "Light Windows taskbar must switch taskbar and tray icons to black app.ico");

            // WM_SETTINGCHANGE triggers async icon refresh
            curSystemLight = false;
            IntPtr hwnd = new WindowInteropHelper(main).Handle;
            var wndProc = typeof(MainWindow).GetMethod("WndProc", BindingFlags.Instance | BindingFlags.NonPublic)!;
            object?[] wargs = { hwnd, 0x001A, IntPtr.Zero, IntPtr.Zero, false };
            wndProc.Invoke(main, wargs);
            Pump(120);
            Require((bool)taskbarProp.GetValue(main)! && (bool)trayWhiteProp.GetValue(tray)!,
                "WM_SETTINGCHANGE did not refresh adaptive taskbar/tray icons");
        }
        finally
        {
            overrideProp.SetValue(null, prevOverride);
            Invoke(main, "ApplySystemTaskbarIcon");
        }
    });

    static void WithConnectedWindow(Action<MainWindow> action)
    {
        string settingsPath = IOPath.Combine(IOPath.GetTempPath(), $"b145-cfg-{Guid.NewGuid():N}.json");
        string logsPath = IOPath.Combine(IOPath.GetTempPath(), $"b145-logs-{Guid.NewGuid():N}.json");
        var prevSync = SynchronizationContext.Current;
        var prevMode = ThemeManager.Mode;
        var prevAccent = ThemeManager.Accent;
        var prevLang = Loc.Current;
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
            Set(main, "_probeQuota", (Func<QuotaSnapshot>)(() => new(QuotaState.Ready, DateTime.Now.AddHours(3), "b145", UsedPercent: 18, WeeklyPercent: 7, ObservedAt: DateTime.Now)));
            Set(main, "_probeAccount", (Func<RateLimitsClient.AccountInfo?>)(() => new("beta145@example.com", "pro")));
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
            Pump(240);
            action(main);
        }
        finally
        {
            try { ThemeManager.SetTransparency(false, Application.Current, animate: false); } catch { }
            ThemeManager.SetMode(prevMode, Application.Current);
            ThemeManager.SetAccent(prevAccent, Application.Current, animate: false);
            Loc.Set(prevLang);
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
