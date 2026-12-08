using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace CodexContinue;

public partial class MainWindow : Window
{
    enum ViewMode { Auto, Log, Settings }

    /// <summary>连接三态（用户口径）：①Codex 正常=账号可读+额度可信；②连上但没网=
    /// 账号名拿不到、额度不可信；③没连上=离线。null=尚未分类（首扫前）。</summary>
    enum ConnState { Online, NoNetwork, Offline }
    enum ConnectEntryMode { AutoSuccess, SkipConnectedNoQuota, SkipOffline }
    ConnState? _conn;

    readonly DispatcherTimer _scanTimer = new();
    readonly DispatcherTimer _reconnectTimer = new();
    readonly DispatcherTimer _taskMonitorTimer = new() { Interval = TimeSpan.FromMilliseconds(2500) };
    readonly AppSettings _settings = AppSettings.Load();
    System.Threading.Tasks.Task? _scanTask;
    bool _reconnecting;
    bool _isDisconnected;
    bool _disconnectToastShownForOutage;
    int _disconnectToastRevision;
    double? _lastLoggedAvailPct;
    ConnState? _lastLoggedConn;
    DateTime _lastNoNetLogAt = DateTime.MinValue;

    QuotaSnapshot _snap = QuotaSnapshot.Unknown("尚未检测");
    List<CodexService.RunningThread> _threads = new();
    RateLimitsClient.AccountInfo? _account;
    RateLimitsClient.AccountInfo? _prefetchedAccount;

    ViewMode _view = ViewMode.Auto;
    int _viewRevision;
    readonly MorphRunner _settingsMorph;
    readonly MorphRunner _logMorph;
    readonly RadioButton[] _modeButtons;
    DoubleAnimation? _modeSlide;
    bool _updatingNavigation;
    bool _armed;
    bool _sending;
    bool _monitoringTasks;
    int _runRevision;
    Func<string, string?, System.Threading.Tasks.Task<CodexService.SendResult>> _sendQueued = CodexService.QueueSend;
    Func<string, System.Threading.Tasks.Task<CodexService.SendResult>> _sendFallback = message => CodexService.SendContinue(message);
    Func<string?, CodexService.ThreadTurnSnapshot> _readTurnSnapshot = CodexService.ReadThreadTurnSnapshot;
    Func<bool> _probeCodexRunning = CodexService.IsCodexRunning;
    Func<QuotaSnapshot> _probeQuota = CodexService.ReadQuota;
    Func<RateLimitsClient.AccountInfo?> _probeAccount = CodexService.ReadAccount;
    Func<List<CodexService.RunningThread>> _probeThreads = CodexService.AllThreads;
    Func<DateTime> _clock = () => DateTime.Now;
    TimeSpan _completionDebounce = TimeSpan.FromSeconds(3);
    bool _firedThisCycle;
    DateTime _retryAfter = DateTime.MinValue;
    DateTime? _exhaustedAt;           // when the current exhaustion started
    DateTime? _target;                // estimated recovery moment
    bool _sawExhausted;
    bool _loading;                    // guards radio Checked events during init
    bool _scanning;                   // recheck button busy guard
    double _lastPct = -1;
    readonly SolidColorBrush _quotaInk = new();
    string? _quotaInkKey;
    DispatcherTimer? _quotaDigitTimer;
    DateTime _lastDetectAt;           // every detection attempt stamps this (offline too)
    bool _revealing;                  // quota digit-roll animation in flight
    bool _displayUnknown = true;      // what the hero currently shows (unknown→number first-appearance)
    bool _entryRevealPending;         // 随机揭示只留「进入首页即见数字」这一处（用户 10-31 口径）
    int _revealDelayMs;               // entry-from-connect: delay reveal so the slide uncovers the churn
    bool _foundPending;               // connect page: Codex found, waiting out the 5s floor
    QuotaSnapshot? _prefetched;       // quota read during the connect page, ready at entry
    List<CodexService.RunningThread>? _prefetchedThreads;
    bool _threadsPrefetched;

    readonly DispatcherTimer _connectTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    DateTime _connectDeadline;
    DateTime _connectOpenedAt;
    bool _probing;                    // FindWindow sweep in flight (off-thread)

    static readonly FontFamily OfflineHeroFont = new("DengXian, Microsoft YaHei UI");
    int _dotTick;

    string? _targetThreadId;
    string _targetThreadName = "";
    List<string> _attachments = new();
    bool _forceClose;
    bool _started;
    TrayIcon? _tray;
    System.Drawing.Icon? _taskbarIconBig;
    System.Drawing.Icon? _taskbarIconSmall;
    readonly Action _onSystemThemeChanged;
    internal bool IsUsingWhiteTaskbarIcon { get; private set; }

    public MainWindow()
    {
        InitializeComponent();
        _onSystemThemeChanged = ApplySystemTaskbarIcon;
        ThemeManager.SystemThemeChanged += _onSystemThemeChanged;
        _settingsMorph = new MorphRunner(IconGear, MorphIcons.Settings, MorphIcons.Settings2);
        _logMorph = new MorphRunner(IconLog, MorphIcons.ScrollText, MorphIcons.FileText);
        _modeButtons = new[] { TabAuto, BtnLog, BtnSettings };
        UpdateNavigation(animate: false);

        // no opacity fade-in: a semi-transparent window shows whatever sits behind it
        // (that see-through beat is the "flash" users see) — the splash must land solid

        Loc.Set(_settings.ToLang());
        ThemeManager.SetMode(_settings.ToThemeMode(), Application.Current);
        ThemeManager.SetAccent(_settings.Accent, Application.Current, animate: false);
        ThemeManager.SetTransparency(_settings.Transparency, Application.Current, animate: false);
        LayoutRoot.Loaded += (_, _) => UpdateMaterialCoverage();
        SplashPage.IsVisibleChanged += (_, _) => UpdateMaterialCoverage();
        ConnectPage.IsVisibleChanged += (_, _) => UpdateMaterialCoverage();
        TaskTabsPanel.SizeChanged += (_, _) => { if (!IsTaskTabsAnimating) PositionTaskTabPill(animate: false); };
        PromptStepsPanel.SizeChanged += (_, _) => { if (!IsPromptStepsAnimating) PositionPromptStepPill(animate: false); };
        AttachRowGrid.SizeChanged += (_, _) => UpdatePromptBoxHeight();
        InitTasks();
        LoadPersistedLogs();
        QuotaFill.Background = _quotaInk;
        QuotaPct.Foreground = _quotaInk;
        QuotaSign.Foreground = _quotaInk;
        UpdateQuotaColor(100, animate: false);
        PreviewMouseDown += Root_PreviewMouseDown;

        _scanTimer.Tick += (_, _) => _ = ScanAsync();
        _reconnectTimer.Tick += (_, _) => _ = ReconnectTickAsync();
        _connectTimer.Tick += ConnectTick;
        _taskMonitorTimer.Tick += async (_, _) => await PollTaskLifecyclesAsync();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Native.EnableNativeAnimations(hwnd);
            int corner = Native.DWMWCP_ROUND; // Win11 rounded corners for the frameless window
            Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, 4);
            ThemeManager.ApplyToWindow(this);
            HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
            FitInitialWindowToMonitor(hwnd);
            _tray = new TrayIcon(RestoreFromTray, SettingsFromTray, ToggleRunFromTray, ExitFromTray);
            ApplySystemTaskbarIcon();
            UpdateCommandState();
        };

        StateChanged += (_, _) => UpdateWindowCaption();

        Loaded += (_, _) =>
        {
            if (_started) return;
            _started = true;
            CodexService.DebugSelfCheck();
            ApplyLoc();
            ApplyWindowLayout(LayoutRoot.RenderSize);
            SplashEnter();
            MorphIcons.SelfCheck();

            // The splash remains the first screen; idle detection follows the saved frequency.
            // the splash carries its own art title — the chrome icon+name stay hidden.
            // (the old 250ms SlideFadeIn entrance is GONE: it used to replace the
            // SplashEnter fade mid-flight = the "too fast + flicker" users saw)
            TitleIcon.Visibility = Visibility.Collapsed;
            TitleName.Visibility = Visibility.Collapsed;
            UpdateScanInterval();
            StartUpdateCheck();
        };

        Closing += (_, e) =>
        {
            if (!_forceClose)
            {
                e.Cancel = true;
                FinishStartupTransition();
                ConvoPick.IsDropDownOpen = false;
                Hide();
            }
        };

        Application.Current.SessionEnding += App_SessionEnding;
        Closed += (_, _) =>
        {
            FinishStartupTransition();
            _updatesCancellation.Cancel();
            _glassExit?.Stop();
            _updates.Dispose();
            Application.Current.SessionEnding -= App_SessionEnding;
            _scanTimer.Stop();
            _reconnectTimer.Stop();
            _taskMonitorTimer.Stop();
            _connectTimer.Stop();
            StopLoadingDots();
            StopQuotaDigits();
            CompositionTarget.Rendering -= ModePill_Rendering;
            CompositionTarget.Rendering -= LogFilterPill_Rendering;
            ThemeManager.SystemThemeChanged -= _onSystemThemeChanged;
            _taskbarIconBig?.Dispose();
            _taskbarIconSmall?.Dispose();
            _taskbarIconBig = null;
            _taskbarIconSmall = null;
            _tray?.Dispose();
            CodexService.Shutdown();
            Native.SetThreadExecutionState(Native.ES_CONTINUOUS);
        };

        ThemeManager.ThemeChanged += () =>
        {
            ThemeManager.ApplyToWindow(this);
            UpdateQuotaColor(CurrentQuotaPercent, animate: false, force: true);
        };
    }

    internal void ApplySystemTaskbarIcon()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(ApplySystemTaskbarIcon));
            return;
        }
        bool lightTaskbar = ThemeManager.SystemUsesLightTheme();
        IsUsingWhiteTaskbarIcon = !lightTaskbar;
        var uri = new Uri($"pack://application:,,,/CodexContinue;component/{(lightTaskbar ? "app.ico" : "app-white.ico")}", UriKind.Absolute);
        Icon = System.Windows.Media.Imaging.BitmapFrame.Create(
            uri,
            System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            var bigInfo = Application.GetResourceStream(uri);
            var smallInfo = Application.GetResourceStream(uri);
            if (bigInfo != null && smallInfo != null)
            {
                using var bigStream = bigInfo.Stream;
                using var smallStream = smallInfo.Stream;
                var newBig = new System.Drawing.Icon(bigStream, 48, 48);
                var newSmall = new System.Drawing.Icon(smallStream, 16, 16);
                Native.SendMessage(hwnd, Native.WM_SETICON, (IntPtr)Native.ICON_BIG, newBig.Handle);
                Native.SendMessage(hwnd, Native.WM_SETICON, (IntPtr)Native.ICON_SMALL, newSmall.Handle);
                _taskbarIconBig?.Dispose();
                _taskbarIconSmall?.Dispose();
                _taskbarIconBig = newBig;
                _taskbarIconSmall = newSmall;
            }
        }
        _tray?.ApplySystemTheme(lightTaskbar);
    }

    // ---------- native window ----------
    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_DWMCOLORIZATIONCOLORCHANGED && ThemeManager.Accent == "system")
            Dispatcher.BeginInvoke(new Action(() => ThemeManager.SetAccent("system", Application.Current)));
        if (msg == Native.WM_SETTINGCHANGE)
        {
            if (WindowState == WindowState.Maximized)
                Dispatcher.BeginInvoke(new Action(UpdateMaximizedInsets), DispatcherPriority.Loaded);
            Dispatcher.BeginInvoke(new Action(ApplySystemTaskbarIcon));
        }
        if (msg == Native.WM_GETMINMAXINFO) // use this monitor's physical work-area bounds, including negative origins
        {
            var mmi = Marshal.PtrToStructure<Native.MINMAXINFO>(lParam);
            var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
            if (Native.GetMonitorInfo(Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST), ref mi))
            {
                mmi.ptMaxPosition.X = mi.rcWork.Left - mi.rcMonitor.Left;
                mmi.ptMaxPosition.Y = mi.rcWork.Top - mi.rcMonitor.Top;
                mmi.ptMaxSize.X = mi.rcWork.Right - mi.rcWork.Left;
                mmi.ptMaxSize.Y = mi.rcWork.Bottom - mi.rcWork.Top;
                double scale = Math.Max(96, Native.GetDpiForWindow(hwnd)) / 96d;
                mmi.ptMinTrackSize.X = (int)Math.Min(mmi.ptMaxSize.X, Math.Ceiling(MinWidth * scale));
                mmi.ptMinTrackSize.Y = (int)Math.Min(mmi.ptMaxSize.Y, Math.Ceiling(MinHeight * scale));
                Marshal.StructureToPtr(mmi, lParam, true);
            }
            handled = true;
        }
        return IntPtr.Zero;
    }

    void BtnMin_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    // curvy-crab hover: the twin bars sweep in from opposite edges (default ease,
    // same both ways). 250ms — 用户：速率放快、一放上就立即播
    void SkipWrap_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        foreach (var t in new[] { SkipBarTop, SkipBarBot })
            ((ScaleTransform)t.RenderTransform).BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(1, TimeSpan.FromMilliseconds(250)) { EasingFunction = Motion.EaseDefault });
    }

    void SkipWrap_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        foreach (var t in new[] { SkipBarTop, SkipBarBot })
            ((ScaleTransform)t.RenderTransform).BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0, TimeSpan.FromMilliseconds(250)) { EasingFunction = Motion.EaseDefault });
    }

    void BtnClose_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    internal void RestoreFromTray()
    {
        if (_forceClose) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        Show();
        if (WindowState == WindowState.Minimized)
        {
            if (hwnd != IntPtr.Zero) Native.ShowWindow(hwnd, Native.SW_RESTORE);
            if (WindowState != _stateBeforeMinimize) WindowState = _stateBeforeMinimize;
        }
        Activate();
        CodexService.ForceForeground(hwnd);
    }

    void ExitFromTray()
    {
        _forceClose = true;
        Close();
    }

    void SettingsFromTray()
    {
        FinishStartupTransition();
        RestoreFromTray();
        if (SplashPage.Visibility == Visibility.Visible || ConnectPage.Visibility == Visibility.Visible)
        {
            _connectTimer.Stop();
            StopLoadingDots();
            SplashPage.Visibility = ConnectPage.Visibility = Visibility.Collapsed;
            TitleIcon.Visibility = TitleName.Visibility = Visibility.Visible;
        }
        if (_updateDetailsOpen) BtnUpdateBack_Click(this, new RoutedEventArgs());
        SwitchView(ViewMode.Settings);
    }

    void ToggleRunFromTray()
    {
        bool starting = !_armed;
        BtnRun_Click(this, new RoutedEventArgs());
        if (starting && !_armed && HintDialog.Visibility == Visibility.Visible) RestoreFromTray();
    }

    void App_SessionEnding(object sender, SessionEndingCancelEventArgs e) => _forceClose = true;

    void BoxPrompt_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_syncingTaskUi && ActiveTask.MultiPromptEnabled)
        {
            var item = ActivePromptItem;
            item.Text = BoxPrompt.Text;
            if (item.State == PromptItemState.Completed)
            {
                item.State = PromptItemState.Pending;
                RebuildPromptSteps(animatePill: false);
                UpdateStepOrderButtons();
            }
            RefreshTaskTabStatusDots();
            SaveTasks();
        }
        UpdatePromptHint();
        UpdateCommandState();
    }

    bool CommandIsComplete => AllTasksValid;

    void UpdateCommandState()
    {
        if (!_armed)
        {
            var primary = IsTaskRunnable(ActiveTask)
                ? ActiveTask
                : TaskList.FirstOrDefault(IsTaskRunnable);
            _targetThreadId = primary?.ThreadId;
            _targetThreadName = primary?.ThreadName ?? "";
        }
        bool enabled = _armed || CommandIsComplete;
        BtnRun.IsEnabled = enabled;
        BtnRun.ToolTip = enabled ? null : Loc.T("cmd.incomplete");
        _tray?.UpdateState(_armed, enabled);
    }

    int _promptHintRev;

    /// <summary>用户口径：蓝框只跟提示词焦点走；占位字=为空 且 未聚焦 才显示；
    /// 点击提示词以外的页面区域即收框（清键盘焦点）。
    /// 过渡：仅驱动已缓存柔和光晕层的纯 GPU Opacity（不施加 RenderTransform，避免逐帧重光栅 BlurEffect 抖动）。</summary>
    void BoxPrompt_FocusChanged(object sender, RoutedEventArgs e)
    {
        bool focused = BoxPrompt.IsKeyboardFocusWithin;
        double targetOpacity = focused ? 0.85 : 0;
        if (!IsLoaded || !SystemParameters.ClientAreaAnimation)
        {
            PromptRing.BeginAnimation(OpacityProperty, null);
            PromptRing.Opacity = targetOpacity;
        }
        else
        {
            double fromOpacity = PromptRing.Opacity;
            var anim = new DoubleAnimation(fromOpacity, targetOpacity, TimeSpan.FromMilliseconds(focused ? 300 : 260))
            {
                EasingFunction = focused ? Motion.QuartOut : Motion.SoftOut,
            };
            Timeline.SetDesiredFrameRate(anim, 240);
            PromptRing.BeginAnimation(OpacityProperty, anim);
        }
        UpdatePromptHint();
    }

    void Root_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!BoxPrompt.IsKeyboardFocusWithin) return;
        if (IsDescendant(e.OriginalSource as DependencyObject, BoxPrompt)) return;
        System.Windows.Input.Keyboard.ClearFocus(); // 点外部 → 收蓝框、占位字回归
    }

    static bool IsDescendant(DependencyObject? d, DependencyObject root)
    {
        while (d != null)
        {
            if (d == root) return true;
            d = VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    void UpdatePromptHint()
    {
        bool show = BoxPrompt.Text.Length == 0 && !BoxPrompt.IsKeyboardFocusWithin;
        int rev = ++_promptHintRev;
        if (PromptHint.RenderTransform is not TranslateTransform tt || tt.IsFrozen)
        {
            tt = new TranslateTransform();
            PromptHint.RenderTransform = tt;
        }
        if (!IsLoaded || !SystemParameters.ClientAreaAnimation)
        {
            PromptHint.BeginAnimation(OpacityProperty, null);
            tt.BeginAnimation(TranslateTransform.YProperty, null);
            tt.Y = 0;
            PromptHint.Opacity = show ? 1 : 0;
            PromptHint.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        if (show)
        {
            bool wasHidden = PromptHint.Visibility != Visibility.Visible;
            double fromOp = wasHidden ? 0 : PromptHint.Opacity;
            double fromY = wasHidden ? 4 : tt.Y;
            PromptHint.Visibility = Visibility.Visible;
            var opAnim = new DoubleAnimation(fromOp, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = Motion.QuartOut };
            var yAnim = new DoubleAnimation(fromY, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = Motion.QuartOut };
            Timeline.SetDesiredFrameRate(opAnim, 240);
            Timeline.SetDesiredFrameRate(yAnim, 240);
            PromptHint.BeginAnimation(OpacityProperty, opAnim);
            tt.BeginAnimation(TranslateTransform.YProperty, yAnim);
        }
        else if (PromptHint.Visibility == Visibility.Visible)
        {
            double fromOp = PromptHint.Opacity;
            double fromY = tt.Y;
            var fade = new DoubleAnimation(fromOp, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = Motion.SoftOut };
            fade.Completed += (_, _) =>
            {
                if (rev == _promptHintRev && (BoxPrompt.Text.Length > 0 || BoxPrompt.IsKeyboardFocusWithin))
                {
                    PromptHint.Visibility = Visibility.Collapsed;
                    tt.BeginAnimation(TranslateTransform.YProperty, null);
                    tt.Y = 0;
                }
            };
            var yOut = new DoubleAnimation(fromY, -4, TimeSpan.FromMilliseconds(240)) { EasingFunction = Motion.SoftOut };
            Timeline.SetDesiredFrameRate(fade, 240);
            Timeline.SetDesiredFrameRate(yOut, 240);
            PromptHint.BeginAnimation(OpacityProperty, fade);
            tt.BeginAnimation(TranslateTransform.YProperty, yOut);
        }
    }

    // ---------- localization ----------
    /// <summary>Field label = bold solid bullet + text (the old "·" middle dot read as a speck).</summary>
    static void SetFieldLabel(TextBlock tb, string text)
    {
        tb.Inlines.Clear();
        var bullet = new Run("● ")
        {
            FontWeight = FontWeights.Bold,
            FontSize = 10,
            FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei"),
        };
        bullet.SetResourceReference(Run.ForegroundProperty, "TextPrimaryBrush");
        tb.Inlines.Add(bullet);
        tb.Inlines.Add(new Run(text));
    }

    void ApplyLoc()
    {
        TabAuto.Content = Loc.T("tab.auto");
        QuotaLabel.Text = Loc.T("quota.window");
        LblDetect.Text = Loc.T("quota.detectTime");
        TitleStatus.Text = Loc.T("status.title");
        LblWindow.Text = Loc.T("status.codexWindow");
        LblAccount.Text = Loc.T("status.account");
        LblConvos.Text = Loc.T("status.runningConvos");
        Application.Current.Resources["ThreadRunningText"] = Loc.T("status.threadRunning");
        Application.Current.Resources["ThreadLoadedText"] = Loc.T("status.threadLoaded");
        Application.Current.Resources["ConversationPlaceholderText"] = Loc.T("cmd.selectConversation");
        LblQuota.Text = Loc.T("status.quota");
        LblReset.Text = Loc.T("status.reset");
        LblSource.Text = Loc.T("status.weekly");
        TitleCommand.Text = Loc.T("cmd.title");
        SetFieldLabel(LblConvo, Loc.T("cmd.conversation"));
        SetFieldLabel(LblAttach, Loc.T("cmd.attachment"));
        SetFieldLabel(LblQueueTitle, Loc.T("queue.title"));
        LblQuotaContinue.Text = Loc.T("strategy.quotaContinue");
        DescQuotaContinue.Text = Loc.T("strategy.quotaContinueDesc");
        LblMultiPrompt.Text = Loc.T("strategy.multiPrompt");
        DescMultiPrompt.Text = Loc.T("strategy.multiPromptDesc");
        LblQuotaOnlyTitle.Text = Loc.T("strategy.quotaOnlyTitle");
        LblBuiltinTag.Text = Loc.T("strategy.quotaOnlyBuiltinLabel");
        TxtBuiltinContinue.Text = CodexService.BuiltInContinuePrompt();
        LblQuotaOnlyDesc.Text = Loc.T("strategy.quotaOnlyDesc");
        LblNoneHint.Text = Loc.T("strategy.noneHint");
        LblNoContinueWarn.Text = Loc.T("strategy.noContinueWarn");
        BtnRecheck.Content = Loc.T("cmd.recheck");
        BtnRecheck.ToolTip = Loc.T("cmd.recheckHint");
        BtnStart.Content = Loc.T("splash.start");
        BtnLink.Content = Loc.T("connect.retry");
        SkipLink.Text = Loc.T("connect.skip");
        ConnectTitle.Text = Spread(Loc.T("connect.title"), ' ');
        ConnectMsg.Text = Spread(Loc.T("connect.bottom"), ' ');
        BtnRun.Content = _armed ? Loc.T("cmd.stop") : Loc.T("cmd.run");
        UpdateCommandState();
        PromptHint.Text = Loc.T("cmd.placeholder.prompt");
        UpdatePromptHint();
        BtnAttach.ToolTip = Loc.T("cmd.addAttachment");
        LblGeneralSettings.Text = Loc.T("settings.general");
        LblConnectionSettings.Text = Loc.T("settings.connection");
        LblAboutSettings.Text = Loc.T("settings.about");
        LblVersion.Text = Loc.T("settings.version");
        ValVersion.Text = typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        BtnGithub.ToolTip = Loc.T("github.repository");
        System.Windows.Automation.AutomationProperties.SetName(BtnGithub, Loc.T("github.repository"));
        BtnSettings.ToolTip = Loc.T("settings.title");
        BtnLog.ToolTip = Loc.T("log.title");
        System.Windows.Automation.AutomationProperties.SetName(BtnSettings, Loc.T("settings.title"));
        System.Windows.Automation.AutomationProperties.SetName(BtnLog, Loc.T("log.title"));
        LblTheme.Text = Loc.T("settings.theme");
        LblAccent.Text = Loc.T("settings.accent");
        LblTransparency.Text = Loc.T("settings.transparency");
        LblTransparency.ToolTip = Loc.T("settings.transparencyHint");
        TransparencyOff.Content = Loc.T("settings.off");
        TransparencyOn.Content = Loc.T("settings.on");
        foreach (RadioButton option in AccentOptions.Children)
        {
            string label = Loc.T("settings.accent." + (string)option.Tag);
            if ((string)option.Tag == "system") option.Content = label;
            else ((TextBlock)((StackPanel)option.Content).Children[1]).Text = label;
            System.Windows.Automation.AutomationProperties.SetName(option, label);
        }
        LblLang.Text = Loc.T("settings.language");
        LblReconnectFrequency.Text = Loc.T("settings.reconnectFrequency");
        ReconnectApplied.Text = Loc.T("settings.applied");
        LblDetectionFrequency.Text = Loc.T("settings.detectionFrequency");
        LblIdleFrequency.Text = Loc.T("settings.idle");
        LblRunningFrequency.Text = Loc.T("settings.running");
        IdleFrequencyHint.Text = Loc.T("settings.idleHint");
        FrequencyApplied.Text = Loc.T("settings.applied");
        foreach (var panel in new Panel[] { ReconnectFrequencyOptions, IdleFrequencyOptions, RunningFrequencyOptions })
        {
            foreach (RadioButton option in panel.Children)
            {
                int seconds = int.Parse((string)option.Tag, CultureInfo.InvariantCulture);
                string text = seconds == 0 ? Loc.T("settings.realtime")
                    : seconds < 60 ? Loc.T("settings.seconds", seconds)
                    : Loc.T("settings.minutes", seconds / 60);
                option.Content = text;
                string prefixKey = panel == ReconnectFrequencyOptions ? "settings.reconnectFrequency"
                    : panel == IdleFrequencyOptions ? "settings.idle"
                    : "settings.running";
                System.Windows.Automation.AutomationProperties.SetName(option, Loc.T(prefixKey) + ": " + text);
            }
        }
        UpdateReconnectHint();
        UpdateDetectionHint();
        LblAdvancedSettings.Text = Loc.T("settings.advanced");
        LblLogMode.Text = Loc.T("settings.logMode");
        LogModePersistent.Content = Loc.T("settings.logModePersistent");
        LogModeSession.Content = Loc.T("settings.logModeSession");
        UpdateLogModeHint();
        ThemeSystem.Content = Loc.T("settings.followSystem");
        ThemeLight.Content = Loc.T("settings.light");
        ThemeDark.Content = Loc.T("settings.dark");
        LangSystem.Content = Loc.T("settings.followSystem");
        LangZh.Content = Loc.T("settings.zh");
        LangEn.Content = Loc.T("settings.en");
        TitleLog.Text = Loc.T("log.title");
        LogFilterAll.Content = Loc.T("log.filter.all");
        LogFilterConn.Content = Loc.T("log.filter.conn");
        LogFilterRun.Content = Loc.T("log.filter.run");
        LogFilterAlert.Content = Loc.T("log.filter.alert");
        BtnClearLog.Content = Loc.T("log.clear");
        LogEmptyHint.Text = Loc.T("log.empty");
        UpdateDisconnectToastCopy();
        RebuildLogRowsFromEntries();
        RefreshPinnedTaskBar();
        UpdateLogChrome();
        _tray?.ApplyLanguage();
        HintTitle.Text = Loc.T("dialog.hintTitle");
        HintOk.Content = Loc.T("dialog.ok");
        HintCancel.Content = Loc.T("dialog.cancel");
        ApplyUpdateLoc();
        UpdateWindowCaption();
        RebuildTaskTabs(animatePill: false);
        if (ActiveTask.MultiPromptEnabled) RebuildPromptSteps(animatePill: false);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            UpdateNavigation(animate: false);
            MoveLogFilterPill(animate: false);
        }), DispatcherPriority.Loaded);
    }

    readonly System.Collections.Generic.List<Storyboard> _dotSbs = new();

    // Windows boot ring — verbatim windows_10.css (JKDev): 5 dots orbiting, 4.8s loop,
    // 240ms stagger, rotation keyframes 0/7/30/39/70/75% at 225/345/455/690/815/945deg
    // with the CSS timing functions 1:1 (ease-out / linear / ease-in-out / linear /
    // ease-out); each dot fades out 70→76% at the lap end and pops back in at 225deg
    // on the next loop. Ring centred in the canvas, Win10 proportions: orbit Ø54px
    // with 5.5px dots (the CSS's 5px-on-53.7px ratio), cached bitmaps for crisp orbits.
    void StartLoadingDots()
    {
        StopLoadingDots();
        const double C = 80, R = 27, Tau = 0.24;  // canvas centre / orbit radius / stagger
        var easeOut = new KeySpline(0, 0, 0.58, 1);       // CSS ease-out
        var easeInOut = new KeySpline(0.42, 0, 0.58, 1);  // CSS ease-in-out
        var linear = new KeySpline(0, 0, 1, 1);           // CSS linear

        for (int k = 0; k < 5; k++)
        {
            var dot = new System.Windows.Shapes.Ellipse { Width = 5.5, Height = 5.5 };
            dot.SetResourceReference(System.Windows.Shapes.Ellipse.FillProperty, "TextPrimaryBrush");
            // faint soft shadow riding along the orbit (Effect.Opacity carries the
            // transparency — DropShadowEffect.Color's alpha channel does not render)
            dot.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = System.Windows.Media.Color.FromRgb(0x1A, 0x22, 0x33),
                Opacity = 0.25,
                BlurRadius = 4,
                ShadowDepth = 1.5,
            };
            // seat at the orbit's 225deg point (the CSS corner start); the rotation moves it.
            // RotateTransform centres live in the ELEMENT's own space (origin = its top-left),
            // so the ring centre must be rebased to the dot's corner or the orbit skews.
            double a = 225.0 * Math.PI / 180.0;
            double seatX = C + R * Math.Cos(a) - 2.75, seatY = C + R * Math.Sin(a) - 2.75;
            System.Windows.Controls.Canvas.SetLeft(dot, seatX);
            System.Windows.Controls.Canvas.SetTop(dot, seatY);
            // rasterize once, then the rotation moves the bitmap (crisp at any DPI)
            dot.CacheMode = new BitmapCache { RenderAtScale = VisualTreeHelper.GetDpi(dot).DpiScaleX };
            dot.RenderTransform = new RotateTransform(225, C - seatX, C - seatY);
            LoadDots.Children.Add(dot);

            var sb = new Storyboard
            {
                RepeatBehavior = RepeatBehavior.Forever,
                BeginTime = TimeSpan.FromSeconds(-k * Tau), // explicit value — never null (dead clock)
            };
            Timeline.SetDesiredFrameRate(sb, 240); // pace at the display's rate, not 60

            // angle keyframes = the CSS rotate stops; easing belongs to the segment ending here
            var ang = new DoubleAnimationUsingKeyFrames();
            void Key(double sec, double deg, KeySpline ease) =>
                ang.KeyFrames.Add(new SplineDoubleKeyFrame(deg, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(sec)))
                {
                    KeySpline = ease,
                });
            Key(0, 225, linear);
            Key(0.336, 345, easeOut);      // 7%  225→345deg  ease-out (fast open)
            Key(1.440, 455, linear);       // 30% 345→455deg  linear (slow cruise)
            Key(1.872, 690, easeInOut);    // 39% 455→690deg  ease-in-out (mid burst)
            Key(3.360, 815, linear);       // 70% 690→815deg  linear (slow cruise)
            Key(3.600, 945, easeOut);      // 75% 815→945deg  ease-out (closing burst)
            Key(4.800, 945, linear);       // 75-100%: hidden hold at the lap end
            Storyboard.SetTarget(ang, dot);
            Storyboard.SetTargetProperty(ang, new PropertyPath("(UIElement.RenderTransform).(RotateTransform.Angle)"));
            sb.Children.Add(ang);

            // CSS opacity: 1 until 70%, out by 76%, hidden to the loop end (pop-in at 0%)
            var fade = new DoubleAnimationUsingKeyFrames();
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(3.36))));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(3.648))));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(4.8))));
            Storyboard.SetTarget(fade, dot);
            Storyboard.SetTargetProperty(fade, new PropertyPath("Opacity"));
            sb.Children.Add(fade);

            _dotSbs.Add(sb);
            sb.Begin(dot);
        }
    }

    void StopLoadingDots()
    {
        foreach (var sb in _dotSbs) sb.Remove();
        _dotSbs.Clear();
        LoadDots.Children.Clear();
    }

    /// <summary>WPF has no letter-spacing — track text out with thin spaces (呼吸感).</summary>
    static string Spread(string s, char sp) =>
        s.Length < 2 ? s : string.Join(sp.ToString(), s.Select(c => c.ToString()));

    /// <summary>Soft re-materialize after a detection refresh (fires only when a value changed).</summary>
    static void RefreshFade(UIElement el) =>
        el.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0.35, 1, Motion.Normal) { EasingFunction = Motion.DecelerateMax });

    // ---------- scan, disconnect, reconnect & render ----------
    static double AvailablePercentOf(QuotaSnapshot snap) =>
        snap.UsedPercent is null ? (snap.State == QuotaState.Ready ? 100 : 0) : Math.Clamp(100 - snap.UsedPercent.Value, 0, 100);

    System.Threading.Tasks.Task ScanAsync() => ScanAsyncCore(manual: false);

    System.Threading.Tasks.Task ScanAsyncCore(bool manual)
    {
        // Timer ticks and manual checks share one scan; fast polling never queues more work.
        if (_scanTask is { IsCompleted: false }) return _scanTask;
        return _scanTask = ScanAndRescheduleAsync(manual);
    }

    bool IsUiLoaded => IsLoaded || LayoutRoot?.IsLoaded == true;

    async System.Threading.Tasks.Task ScanAndRescheduleAsync(bool manual)
    {
        _scanTimer.Stop();
        try { await ScanCoreAsync(manual); }
        finally
        {
            _scanTask = null;
            // Re-read the state: Run/Stop or a setting may have changed during the scan.
            if (IsUiLoaded && !_forceClose) UpdateScanInterval();
        }
    }

    async System.Threading.Tasks.Task ScanCoreAsync(bool manual)
    {
        _lastDetectAt = _clock();
        bool running = await System.Threading.Tasks.Task.Run(() => { try { return _probeCodexRunning(); } catch { return false; } });
        if (!running)
        {
            _snap = QuotaSnapshot.Unknown(Loc.T("status.offline"));
            _account = null;
            _conn = ConnState.Offline;
            _isDisconnected = true;
            _lastLoggedConn = ConnState.Offline;
            _lastLoggedAvailPct = null;

            if (manual)
                WriteLogBadges(new[] { LogCategory.Connect, LogCategory.Detect }, new[] { true, true }, Loc.T("log.reconnect.fail"));
            else
                WriteLogStatus(LogCategory.Disconnect, true, Loc.T("log.detect.disconnected"));

            ShowDisconnectToast();
            RefreshTargetThread();
            Render();
            RefreshPinnedTaskBar();
            return;
        }

        bool wasDisconnected = _isDisconnected;
        _isDisconnected = false;
        _disconnectToastShownForOutage = false;

        var qaTask = System.Threading.Tasks.Task.Run(() =>
        {
            QuotaSnapshot q = QuotaSnapshot.Unknown(Loc.T("status.offline"));
            RateLimitsClient.AccountInfo? a = null;
            try { q = _probeQuota(); } catch { }
            if (q.State != QuotaState.Unknown)
                try { a = _probeAccount(); } catch { }
            return (q, a);
        });
        var tTask = System.Threading.Tasks.Task.Run(() =>
        {
            try { return _probeThreads(); } catch { return new List<CodexService.RunningThread>(); }
        });
        await System.Threading.Tasks.Task.WhenAll(qaTask, tTask);
        var (snap, account) = qaTask.Result;
        var threads = tTask.Result;

        _snap = snap;
        _account = account;
        _threads = threads;
        bool detectOk = snap.State != QuotaState.Unknown && _account != null;
        _conn = detectOk ? ConnState.Online : ConnState.NoNetwork;

        if (manual && wasDisconnected)
        {
            WriteLogBadges(
                new[] { LogCategory.Connect, LogCategory.Detect },
                new[] { false, !detectOk },
                Loc.T(detectOk ? "log.reconnect.ok" : "log.reconnect.noNet"));
        }
        else if (manual)
        {
            if (detectOk)
            {
                double roundedPct = Math.Round(AvailablePercentOf(snap));
                WriteLogStatus(LogCategory.Detect, false, Loc.T("log.detect.manualOk", $"{roundedPct:0}"), null, $"{roundedPct:0}%");
            }
            else
                WriteLogStatus(LogCategory.Detect, true, Loc.T("log.detect.noNet"));
        }
        else if (!detectOk)
        {
            DateTime now = _clock();
            if (_lastLoggedConn != ConnState.NoNetwork || (now - _lastNoNetLogAt).TotalSeconds >= 30)
            {
                _lastNoNetLogAt = now;
                WriteLogStatus(LogCategory.Detect, true, Loc.T("log.detect.noNet"));
            }
        }
        else
        {
            double roundedPct = Math.Round(AvailablePercentOf(snap));
            if (_lastLoggedConn != ConnState.Online || _lastLoggedAvailPct == null || Math.Abs(roundedPct - _lastLoggedAvailPct.Value) >= 1)
                WriteLogStatus(LogCategory.Detect, false, Loc.T("log.detect.updated", $"{roundedPct:0}"), null, $"{roundedPct:0}%");
        }

        _lastLoggedConn = _conn;
        _lastLoggedAvailPct = detectOk ? Math.Round(AvailablePercentOf(snap)) : null;

        RefreshTargetThread();
        Render();
        RefreshPinnedTaskBar();

        // A timed retry can recover the offline connect page after its initial handshake timed out.
        if (ConnectPage.Visibility == Visibility.Visible && !_connectTimer.IsEnabled && detectOk)
        {
            _prefetched = snap;
            _prefetchedAccount = account;
            _prefetchedThreads = threads;
            EnterMainWithMode(ConnectEntryMode.AutoSuccess, emitLog: false);
        }

        if (!_armed || _sending || _clock() < _retryAfter) return;

        if (ShouldSendOnRecovery(snap))
        {
            await FireAsync();
        }
        else if (snap.State != QuotaState.Unknown && !snap.IsExhausted(_clock()) && !_sawExhausted && !_firedThisCycle)
        {
            // armed after the reset already happened: any target waiting on quota or stopped on limit recovers now
            int revision = _runRevision;
            var waitingIds = TaskList
                .Where(t => !t.Completed && (t.QuotaContinueEnabled || t.WaitingForNextPromptAfterLimit) && !string.IsNullOrWhiteSpace(t.ThreadId))
                .Select(t => t.ThreadId!)
                .ToList();
            bool anyStoppedOnLimit = TaskList.Any(t => !t.Completed && (t.WaitingForContinueAfterLimit || t.WaitingForNextPromptAfterLimit))
                || (waitingIds.Count > 0 && await System.Threading.Tasks.Task.Run(() =>
                    CodexService.AnyThreadStoppedOnLimit(waitingIds) || CodexService.LastTurnIsLimitError()));
            if (anyStoppedOnLimit && _armed && revision == _runRevision)
            {
                _sawExhausted = true;
                WriteLogStatus(LogCategory.Detect, false, Loc.T("log.quotaRecovered"));
                RefreshPinnedTaskBar();
                await FireAsync();
            }
        }
    }

    async System.Threading.Tasks.Task ReconnectTickAsync()
    {
        if (!_isDisconnected || _reconnecting || _scanTask is { IsCompleted: false }) return;
        _reconnecting = true;
        try
        {
            _lastDetectAt = _clock();
            bool running = await System.Threading.Tasks.Task.Run(() => { try { return _probeCodexRunning(); } catch { return false; } });
            if (!running)
            {
                _conn = ConnState.Offline;
                _snap = QuotaSnapshot.Unknown(Loc.T("status.offline"));
                _account = null;
                _lastLoggedConn = ConnState.Offline;
                _lastLoggedAvailPct = null;
                WriteLogBadges(new[] { LogCategory.Connect, LogCategory.Detect }, new[] { true, true }, Loc.T("log.reconnect.fail"));
                Render();
                return;
            }

            // Codex process is back: switch out of reconnect mode immediately (toast stays until manual X).
            _reconnectTimer.Stop();
            _isDisconnected = false;
            _disconnectToastShownForOutage = false;

            var qaTask = System.Threading.Tasks.Task.Run(() =>
            {
                QuotaSnapshot q = QuotaSnapshot.Unknown(Loc.T("status.offline"));
                RateLimitsClient.AccountInfo? a = null;
                try { q = _probeQuota(); } catch { }
                if (q.State != QuotaState.Unknown)
                    try { a = _probeAccount(); } catch { }
                return (q, a);
            });
            var tTask = System.Threading.Tasks.Task.Run(() =>
            {
                try { return _probeThreads(); } catch { return new List<CodexService.RunningThread>(); }
            });
            await System.Threading.Tasks.Task.WhenAll(qaTask, tTask);
            var (snap, account) = qaTask.Result;
            var threads = tTask.Result;

            _snap = snap;
            _account = account;
            _threads = threads;
            bool detectOk = snap.State != QuotaState.Unknown && _account != null;
            _conn = detectOk ? ConnState.Online : ConnState.NoNetwork;
            _lastLoggedConn = _conn;
            _lastLoggedAvailPct = detectOk ? Math.Round(AvailablePercentOf(snap)) : null;

            WriteLogBadges(
                new[] { LogCategory.Connect, LogCategory.Detect },
                new[] { false, !detectOk },
                Loc.T(detectOk ? "log.reconnect.ok" : "log.reconnect.noNet"));

            RefreshTargetThread();
            Render();
            RefreshPinnedTaskBar();
            UpdateScanInterval();

            if (detectOk && _armed && !_sending && _clock() >= _retryAfter)
            {
                if (ShouldSendOnRecovery(snap))
                    await FireAsync();
            }
        }
        finally
        {
            _reconnecting = false;
        }
    }

    void UpdateDisconnectToastCopy()
    {
        if (DisconnectToastTitle == null || DisconnectToastSubtitle == null || BtnDisconnectToastClose == null) return;
        DisconnectToastTitle.Text = Loc.T("disconnect.title");
        DisconnectToastSubtitle.Text = Loc.T("disconnect.subtitle", FormatFrequencyText(_settings.ReconnectScanSeconds));
        BtnDisconnectToastClose.ToolTip = Loc.T("disconnect.dismiss");
        System.Windows.Automation.AutomationProperties.SetName(BtnDisconnectToastClose, Loc.T("disconnect.dismiss"));
    }

    internal void ShowDisconnectToast()
    {
        if (DisconnectToast == null || _disconnectToastShownForOutage) return;
        if (SplashPage.Visibility == Visibility.Visible || (ConnectPage.Visibility == Visibility.Visible && !_materialMainEntered))
            return;
        _disconnectToastShownForOutage = true;
        ++_disconnectToastRevision;
        UpdateDisconnectToastCopy();
        DisconnectToast.Visibility = Visibility.Visible;
        DisconnectToast.IsHitTestVisible = true;
        DisconnectToast.RenderTransform = new TranslateTransform();
        DisconnectToast.BeginAnimation(OpacityProperty, null);
        DisconnectToast.Opacity = 1;
        UpdateToastStackSpacing();
        if (SystemParameters.ClientAreaAnimation)
        {
            DisconnectToast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240)) { EasingFunction = Motion.SettleOut });
            ((TranslateTransform)DisconnectToast.RenderTransform).BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(280)) { EasingFunction = Motion.SettleOut });
        }
    }

    internal void DismissDisconnectToast()
    {
        if (DisconnectToast == null) return;
        int revision = ++_disconnectToastRevision;
        DisconnectToast.IsHitTestVisible = false;
        if (!SystemParameters.ClientAreaAnimation)
        {
            DisconnectToast.Visibility = Visibility.Collapsed;
            UpdateToastStackSpacing();
            return;
        }
        var fade = new DoubleAnimation(DisconnectToast.Opacity, 0, TimeSpan.FromMilliseconds(140)) { EasingFunction = Motion.SoftOut };
        Timeline.SetDesiredFrameRate(fade, 240);
        fade.Completed += (_, _) =>
        {
            if (revision == _disconnectToastRevision)
            {
                DisconnectToast.Visibility = Visibility.Collapsed;
                UpdateToastStackSpacing();
            }
        };
        DisconnectToast.BeginAnimation(OpacityProperty, fade);
    }

    void BtnDisconnectToastClose_Click(object sender, RoutedEventArgs e) => DismissDisconnectToast();

    bool ShouldSendOnRecovery(QuotaSnapshot snap)
    {
        if (snap.State == QuotaState.Unknown) return false;
        DateTime now = _clock();
        bool exhausted = snap.IsExhausted(now);
        if (_firedThisCycle)
        {
            if (!exhausted)
            {
                _sawExhausted = false;
                _target = null;
                RefreshPinnedTaskBar();
                return false;
            }
            // The same stale banner is not a new exhaustion cycle.
            if (_sawExhausted && _target is { } previous && !(snap.ResetAt is { } next && next > previous)) return false;
            _firedThisCycle = false;
            _sawExhausted = false;
            foreach (var task in TaskList) if (!task.Completed) task.SentThisCycle = false;
        }
        if (!exhausted)
        {
            if (_sawExhausted)
            {
                WriteLogStatus(LogCategory.Detect, false, Loc.T("log.quotaRecovered"));
                RefreshPinnedTaskBar();
                return true;
            }
            return false;
        }
        if (!_sawExhausted)
        {
            _sawExhausted = true;
            _exhaustedAt = now;
            DateTime? estReset = snap.ResetAt ?? _exhaustedAt?.AddHours(5);
            string resetText = estReset.HasValue ? FormatResetEta(estReset.Value, now) : Loc.T("status.none");
            bool weeklyOnly = snap.WeeklyPercent >= 99 && (snap.UsedPercent ?? 0) < 99;
            WriteLogStatus(LogCategory.Detect, true, Loc.T(weeklyOnly ? "log.weeklyQuotaExhausted" : "log.quotaExhausted", resetText), null, resetText);
        }
        _target = snap.ResetAt ?? _exhaustedAt?.AddHours(5);
        RefreshPinnedTaskBar();
        return _target is { } t && now > t.AddMinutes(2);
    }

    void RefreshTargetThread()
    {
        foreach (var task in TaskList)
        {
            if (string.IsNullOrWhiteSpace(task.ThreadId)) continue;
            var match = _threads.FirstOrDefault(t => string.Equals(t.Id, task.ThreadId, StringComparison.OrdinalIgnoreCase));
            if (match != null) task.ThreadName = match.Name;
        }
        if (ConvoPick.IsDropDownOpen && ConvoPick.Items.Count > 0)
        {
            _pendingThreadRefresh = true;
            RefreshTaskTabLabelsInPlace();
            return;
        }
        _syncingTaskUi = true;
        try { BindConvoPickerForActiveSlot(); }
        finally { _syncingTaskUi = false; }
        RefreshTaskTabLabelsInPlace();
        UpdateCommandState();
        Dispatcher.BeginInvoke(new Action(UpdatePromptBoxHeight), DispatcherPriority.Loaded);
    }

    void ConvoPick_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingTaskUi) return;
        var selected = ConvoPick.SelectedItem as CodexService.RunningThread;
        if (selected != null)
        {
            ActiveTask.ThreadId = selected.Id;
            ActiveTask.ThreadName = selected.Name;
        }
        else if (_threads.Count > 0)
        {
            ActiveTask.ThreadId = null;
            ActiveTask.ThreadName = "";
        }
        RefreshTaskTabLabelsInPlace();
        SaveTasks();
        UpdateCommandState();
    }

    void Render()
    {
        double avail = 100 - (_snap.UsedPercent ?? 0);
        if (_snap.UsedPercent is null) avail = _snap.State == QuotaState.Ready ? 100 : 0;

        bool offline = _snap.UsedPercent is null && _snap.State == QuotaState.Unknown;
        bool noNet = _conn == ConnState.NoNetwork;   // 连上但没网：额度不可信（用户口径）
        // offline: hero speaks "未连接"（红 36px）; noNet: "—"（不给假数字）; online: art numerals
        string pctText = offline ? Loc.T("quota.offline") : noNet ? "—" : $"{avail:0}";
        // 动画三口径（用户 10-31）：随机揭示只留「进入首页即见数字」；首页检测首现数字=顺序从 0 滚入；
        // 数值变更=顺序滚动原位到目标；同值渲染零动画（运行/停止不得动额度显示和进度条）
        bool showingNumber = !offline && !noNet;
        bool wasUnknown = _displayUnknown;
        _displayUnknown = !showingNumber;
        if (showingNumber && (_entryRevealPending || wasUnknown || avail != _lastPct))
        {
            if (_entryRevealPending) { _entryRevealPending = false; PlayQuotaReveal(avail, _revealDelayMs); _revealDelayMs = 0; }
            else if (wasUnknown) PlayQuotaUpdate(0, avail, fromZero: true);
            else PlayQuotaUpdate(CurrentQuotaPercent, avail, fromZero: false);
        }
        else if (!showingNumber)
        {
            StopQuotaDigits();
            SetQuotaBarImmediately(0);
            if (QuotaPct.Text != pctText) { QuotaPct.Text = pctText; RefreshFade(QuotaPct); }
        }
        QuotaPct.FontFamily = offline ? OfflineHeroFont : (FontFamily)FindResource("DisplayFont");
        ApplyQuotaHeroFontSize(offline);
        QuotaPct.FontWeight = offline ? FontWeights.Bold : FontWeights.Normal;
        QuotaLabel.Visibility = offline ? Visibility.Collapsed : Visibility.Visible;
        QuotaSign.Visibility = showingNumber ? Visibility.Visible : Visibility.Collapsed;
        // 检测时间 = 本次检测动作的时刻（离线也显示，用户口径），不是数据观测旧戳
        DateTime at = _lastDetectAt != default ? _lastDetectAt : _snap.ObservedAt;
        bool noTime = at == default;
        string timeText = noTime ? "--:--" : at.ToString("HH:mm");
        if (QuotaTime.Text != timeText) { QuotaTime.Text = timeText; RefreshFade(QuotaTime); }
        QuotaTime.SetResourceReference(TextBlock.ForegroundProperty, noTime ? "TextTertiaryBrush" : "TextPrimaryBrush");
        QuotaTime.ToolTip = Loc.T("quota.detectTime");
        _lastPct = avail;
        if (!_revealing && showingNumber) UpdateQuotaBar();

        // status rows + tinted pills
        bool online = _snap.State != QuotaState.Unknown;
        WindowDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, online ? "OkBrush" : "ErrBrush");
        WindowBadge?.SetResourceReference(Border.BackgroundProperty, _conn == null ? "TrackBrush" : online ? "OkBgBrush" : "ErrBgBrush");
        ValWindow.Text = online ? Loc.T("status.online") : Loc.T("status.offline");
        ValWindow.SetResourceReference(TextBlock.ForegroundProperty, _conn == null ? "TextPrimaryBrush" : online ? "OkBrush" : "ErrBrush");
        ValAccount.Text = _account?.Email ?? Loc.T("status.none");
        ValConvos.Text = _threads.FindAll(t => t.Running).Count.ToString(CultureInfo.InvariantCulture);
        ValQuota.Text = _snap.State switch
        {
            QuotaState.Ready => Loc.T("status.ok"),
            QuotaState.Limited or QuotaState.LimitedNoTime => Loc.T("status.exhausted"),
            _ => Loc.T("status.none"),
        };
        string quotaBgKey = _snap.State == QuotaState.Ready ? "OkBgBrush"
            : _snap.State is QuotaState.Limited or QuotaState.LimitedNoTime ? "ErrBgBrush" : "TrackBrush";
        string quotaFgKey = _snap.State == QuotaState.Ready ? "OkBrush"
            : _snap.State is QuotaState.Limited or QuotaState.LimitedNoTime ? "ErrBrush" : "TextPrimaryBrush";
        QuotaBadge?.SetResourceReference(Border.BackgroundProperty, quotaBgKey);
        ValQuota.SetResourceReference(TextBlock.ForegroundProperty, quotaFgKey);
        ValReset.Text = _snap.ResetAt.HasValue
            ? _snap.ResetAt.Value.ToString("MM月dd日 HH:mm", CultureInfo.InvariantCulture)
            : Loc.T("status.none");
        // 一周额度：secondary 窗余量（与主卡「额度=余量」同语义），正常字体显示（用户口径）
        ValSource.Text = _snap.WeeklyPercent is { } wp ? $"{Math.Round(100 - wp, 1):0}%" : "-- --";

        // unified result slot left of the buttons
        if (_armed)
        {
            bool waitingQuota = _snap.IsExhausted(_clock())
                || TaskList.Any(t => !t.Completed && (t.WaitingForContinueAfterLimit || t.WaitingForNextPromptAfterLimit || t.LiveStatus == TaskLiveStatus.WaitingQuota));
            ShowBtnStatus(
                waitingQuota && _target is { } est
                    ? Loc.T("cmd.running", FormatResetEta(est, _clock()))
                    : Loc.T("cmd.runningNoTime"),
                waitingQuota ? "QuotaYellowBrush" : "AccentInkBrush");
        }
    }

    internal static string FormatResetEta(DateTime resetAt, DateTime now) =>
        resetAt.Date == now.Date
            ? resetAt.ToString("HH:mm", CultureInfo.InvariantCulture)
            : (Loc.IsZh()
                ? resetAt.ToString("MM月dd日 HH:mm", CultureInfo.InvariantCulture)
                : resetAt.ToString("MMM dd HH:mm", CultureInfo.InvariantCulture));

    /// <summary>Detection/run outcome text at the LEFT of the action buttons.</summary>
    void ShowBtnStatus(string text, string? brushKey = null)
    {
        BtnStatus.Text = text;
        BtnStatus.SetResourceReference(TextBlock.ForegroundProperty, brushKey ?? "TextSecondaryBrush");
        if (BtnStatus.Visibility != Visibility.Visible)
        {
            BtnStatus.Visibility = Visibility.Visible;
            Motion.SlideFadeIn(BtnStatus, Motion.Fast, 4);
        }
    }

    double CurrentQuotaPercent => QuotaTrack.ActualWidth > 0
        ? Math.Round(Math.Clamp(QuotaFill.Width / QuotaTrack.ActualWidth * 100, 0, 100), 6) : Math.Max(0, _lastPct);

    double QuotaBarWidth(double percent) => percent <= 0.5 ? 0
        : Math.Min(QuotaTrack.ActualWidth, Math.Max(10, Math.Clamp(percent, 0, 100) / 100 * QuotaTrack.ActualWidth));

    void UpdateQuotaColor(double percent, bool animate, bool force = false)
    {
        string key = percent switch { > 50 => "QuotaBlueBrush", < 10 => "QuotaRedBrush", _ => "QuotaYellowBrush" };
        if (!force && key == _quotaInkKey) return;
        _quotaInkKey = key;
        Color from = _quotaInk.Color;
        Color target = ((SolidColorBrush)FindResource(key)).Color;
        _quotaInk.BeginAnimation(SolidColorBrush.ColorProperty, null);
        _quotaInk.Color = target;
        if (animate && SystemParameters.ClientAreaAnimation && from != target)
            _quotaInk.BeginAnimation(SolidColorBrush.ColorProperty,
                new ColorAnimation(from, target, TimeSpan.FromMilliseconds(180)) { EasingFunction = Motion.SoftOut });
    }

    void QuotaFill_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateQuotaColor(CurrentQuotaPercent, animate: true);

    void StopQuotaDigits()
    {
        _quotaDigitTimer?.Stop();
        _quotaDigitTimer = null;
        _revealing = false;
    }

    void ResetQuotaTrail()
    {
        QuotaTrail.BeginAnimation(WidthProperty, null);
        QuotaTrail.Width = 0;
        QuotaTrail.Visibility = Visibility.Collapsed;
    }

    void SetQuotaBarImmediately(double percent)
    {
        QuotaFill.BeginAnimation(WidthProperty, null);
        QuotaFill.Width = QuotaBarWidth(percent);
        ResetQuotaTrail();
        UpdateQuotaColor(percent, animate: false, force: true);
    }

    void StartQuotaTrail(double from, double to, double mainDuration, bool isLoss)
    {
        if (!isLoss || to >= from || !SystemParameters.ClientAreaAnimation) { ResetQuotaTrail(); return; }
        double start = Math.Max(from, QuotaTrail.Width);
        QuotaTrail.BeginAnimation(WidthProperty, null);
        QuotaTrail.Width = start;
        QuotaTrail.Visibility = Visibility.Visible;
        // The loss echo follows a gentler curve than the main bar's sharp QuartOut.
        QuotaTrail.BeginAnimation(WidthProperty,
            new DoubleAnimation(start, to, TimeSpan.FromMilliseconds(Math.Max(650, mainDuration * 1.25)))
            {
                BeginTime = TimeSpan.FromMilliseconds(240),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
    }

    void UpdateQuotaBar()
    {
        if (_revealing) return; // reveal owns the bar; SizeChanged must not stomp it
        if (_displayUnknown || _lastPct < 0 || QuotaTrack.ActualWidth <= 0) return;
        double target = QuotaBarWidth(_lastPct);
        if (Math.Abs(QuotaFill.Width - target) < 0.01) return;
        var anim = new DoubleAnimation(target, SystemParameters.ClientAreaAnimation ? Motion.Normal : new Duration(TimeSpan.Zero))
            { EasingFunction = Motion.DecelerateMax, From = QuotaFill.Width };
        QuotaFill.BeginAnimation(WidthProperty, anim);
    }

    /// <summary>Quota reveal: digits scramble 0-9 and settle on the value (非线性渐停),
    /// the bar retracts from the RIGHT edge down to width — both land together.
    /// Plays on 未连接→额度 transitions (auto-entry from connect, or a later detection).
    /// startDelay lets the slide-uncover catch the churn (user: 三动画同播可见).</summary>
    void PlayQuotaReveal(double avail, int startDelayMs = 0)
    {
        StopQuotaDigits();
        ResetQuotaTrail();
        if (!SystemParameters.ClientAreaAnimation)
        {
            SetQuotaBarImmediately(avail);
            QuotaPct.Text = $"{avail:0}";
            return;
        }
        _revealing = true;
        string target = $"{avail:0}";
        const double durMs = 1100;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var rnd = new Random();
        var timer = _quotaDigitTimer = new DispatcherTimer();
        // 数字与条同刻落定的唯一真相：条动画的 Completed（动画时钟精确）——
        // tick 只管中途乱码滚动，谁先停不再赌拍相位
        void Settle()
        {
            if (!ReferenceEquals(_quotaDigitTimer, timer)) return;
            QuotaPct.Text = target;
            UpdateQuotaColor(avail, animate: true);
            StopQuotaDigits();
            UpdateQuotaBar();
        }
        // bar (用户: 方向跟数值走)：>50% 从左往右 0→目标（数涨条涨）；<50% 从右往左
        // 满格→目标（数跌条收）。≤0.5 按 0 收（与 UpdateQuotaBar 同阈值，不留 10px 药丸）。
        if (QuotaTrack.ActualWidth > 0)
        {
            double tw = QuotaBarWidth(avail);
            double from = avail >= 50 ? 0 : QuotaTrack.ActualWidth;
            QuotaFill.Visibility = Visibility.Visible; // 收到 0 宽自然隐，过程可见
            var bar = new DoubleAnimation(from, tw,
                new Duration(TimeSpan.FromMilliseconds(durMs)))
            {
                BeginTime = TimeSpan.FromMilliseconds(startDelayMs),
                EasingFunction = Motion.QuartOut, // 速率差加大：起步冲刺、长尾缓停
            };
            Timeline.SetDesiredFrameRate(bar, 240);
            bar.Completed += (_, _) => Settle();
            QuotaFill.BeginAnimation(WidthProperty, bar);
        }
        // digits: 快滚→急缓（节拍 30→250ms，速率差拉满），前位渐进锁定、末位
        // 一路乱码到条落定才定格；条缺席时（宽度 0）退回 u=1 自落
        timer.Tick += (_, _) =>
        {
            double el = sw.ElapsedMilliseconds - startDelayMs;
            if (el < 0) return;
            double u = Math.Min(1, el / durMs);
            if (u >= 1) { Settle(); return; }
            UpdateQuotaColor(CurrentQuotaPercent, animate: true);
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < target.Length; i++)
            {
                bool last = i == target.Length - 1;
                double lockAt = 0.5 + 0.35 * (i + 1) / target.Length; // 前位渐锁，末位不锁
                sb.Append(!last && u >= lockAt ? target[i] : (char)('0' + rnd.Next(10)));
            }
            QuotaPct.Text = sb.ToString();
            timer.Interval = TimeSpan.FromMilliseconds(30 + 220 * u); // 快→慢，速率差 8×
        };
        timer.Interval = TimeSpan.FromMilliseconds(30);
        timer.Start();
    }

    /// <summary>检测更新额度（用户 10-31 口径）：数字按顺序（非随机）从起始值滚到目标，
    /// 位数变化字宽平滑收放=后面内容自动往前缩进；进度条从原有位置（首现数字=同入口
    /// 端点规则）非线性先快后慢到目标；条 Completed 同刻定格（与揭示同纪律）。</summary>
    void PlayQuotaUpdate(double from, double to, bool fromZero)
    {
        StopQuotaDigits();
        if (!SystemParameters.ClientAreaAnimation)
        {
            SetQuotaBarImmediately(to);
            QuotaPct.Text = $"{to:0}";
            return;
        }
        _revealing = true;
        double durMs = Math.Min(1200, Math.Max(320, 200 + Math.Abs(to - from) * 60));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var timer = _quotaDigitTimer = new DispatcherTimer();
        int lastShown = int.MinValue;
        void Settle()
        {
            if (!ReferenceEquals(_quotaDigitTimer, timer)) return;
            SetQuotaTextSmooth($"{to:0}", force: true);
            UpdateQuotaColor(to, animate: true);
            StopQuotaDigits();
            UpdateQuotaBar();
        }
        if (QuotaTrack.ActualWidth > 0)
        {
            double tw = QuotaBarWidth(to);
            double cw = fromZero ? (to >= 50 ? 0 : QuotaTrack.ActualWidth) : QuotaFill.Width;
            StartQuotaTrail(cw, tw, durMs, !fromZero && to < _lastPct);
            QuotaFill.Visibility = Visibility.Visible;
            var bar = new DoubleAnimation(cw, tw, new Duration(TimeSpan.FromMilliseconds(durMs)))
            { EasingFunction = Motion.QuartOut };   // 先快后慢，与揭示同族
            Timeline.SetDesiredFrameRate(bar, 240);
            bar.Completed += (_, _) => Settle();
            QuotaFill.BeginAnimation(WidthProperty, bar);
        }
        timer.Interval = TimeSpan.FromMilliseconds(20);
        timer.Tick += (_, _) =>
        {
            double u = Math.Min(1, sw.ElapsedMilliseconds / durMs);
            if (u >= 1) { Settle(); return; }
            // Pixel rounding can suppress SizeChanged for a small threshold crossing.
            UpdateQuotaColor(CurrentQuotaPercent, animate: true);
            int v = (int)Math.Round(from + (to - from) * Motion.QuartOut.Ease(u));
            if (v != lastShown) { SetQuotaTextSmooth(v.ToString(CultureInfo.InvariantCulture)); lastShown = v; }
        };
        timer.Start();
    }

    /// <summary>落数字；位数变化时让宽度变化平滑：% 与标签自动缩进不跳位。</summary>
    void SetQuotaTextSmooth(string text, bool force = false)
    {
        if (!force && QuotaPct.Text == text) return;
        bool countChanged = QuotaPct.Text.Length != text.Length;   // 只有位数真变才动布局
        double oldW = double.IsNaN(QuotaPct.Width) ? QuotaPct.ActualWidth : QuotaPct.Width;
        QuotaPct.Text = text;
        if (!countChanged) return;
        QuotaPct.UpdateLayout();
        double newW = QuotaPct.ActualWidth;
        double delta = newW - oldW;
        if (Math.Abs(delta) < 0.5) return;
        QuotaPct.BeginAnimation(WidthProperty, null);
        if (delta < 0)
        {
            // 收（100→99）：钉旧宽平滑收到新宽，兄弟元素随宽度渐进前移
            var wa = new DoubleAnimation { From = oldW, To = newW, Duration = TimeSpan.FromMilliseconds(180), EasingFunction = Motion.SettleOut };
            wa.Completed += (_, _) => { QuotaPct.BeginAnimation(WidthProperty, null); QuotaPct.Width = double.NaN; };
            QuotaPct.Width = oldW;
            QuotaPct.BeginAnimation(WidthProperty, wa);
        }
        else
        {
            // 放（9→10）：文字立即完整可见，负右缘把兄弟元素平滑推开
            var ma = new ThicknessAnimation { From = new Thickness(0, 0, -delta, 0), To = new Thickness(0), Duration = TimeSpan.FromMilliseconds(180), EasingFunction = Motion.SettleOut };
            ma.Completed += (_, _) =>
            {
                QuotaPct.BeginAnimation(MarginProperty, null);
                QuotaPct.BeginAnimation(WidthProperty, null);
                QuotaPct.Width = double.NaN; QuotaPct.Margin = new Thickness(0);
            };
            QuotaPct.Width = newW;
            QuotaPct.Margin = new Thickness(0, 0, -delta, 0);
            QuotaPct.BeginAnimation(MarginProperty, ma);
        }
    }

    void QuotaTrack_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateQuotaBar();

    // ---------- splash / connect flow ----------
    /// <summary>Splash entrance — ~1s total, 前快后慢 (Fluent decelerate 0.1,0.9,0.2,1):
    /// title materializes and the key lifts into place fast-then-soft, no drag, no tail.
    /// Title/key carry BitmapCaches during the fade (live ClearType text drops to
    /// grayscale mid-fade and pops back = the flicker; cached bitmap fades clean).</summary>
    void SplashEnter()
    {
        foreach (var el in new System.Windows.UIElement[] { SplashTitleShadow, SplashTitle })
        {
            el.CacheMode = new BitmapCache { RenderAtScale = VisualTreeHelper.GetDpi(el).DpiScaleX };
            var fade = new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(900)))
            {
                BeginTime = TimeSpan.FromMilliseconds(100),
                EasingFunction = Motion.DecelerateMax,
            };
            Timeline.SetDesiredFrameRate(fade, 240);
            el.BeginAnimation(UIElement.OpacityProperty, fade);
        }
        var rise = new TranslateTransform(0, 22);
        BtnStart.RenderTransform = rise;
        BtnStart.CacheMode = new BitmapCache { RenderAtScale = VisualTreeHelper.GetDpi(BtnStart).DpiScaleX };
        // 用户口径：淡入要「慢慢出现在视野」——先快后慢但起步温和（SoftOut
        // ease-out quad），不用 DecelerateMax（起步即 90% 速度=炸现的真凶）
        var btnFade = new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(800)))
        {
            BeginTime = TimeSpan.FromMilliseconds(150),
            EasingFunction = Motion.SoftOut,
        };
        Timeline.SetDesiredFrameRate(btnFade, 240);
        btnFade.Completed += (_, _) =>
        {
            // BitmapCache keeps the fade clean but clips the keycap shadows to the
            // button bounds — drop it once the entrance is done so the shadows live
            BtnStart.CacheMode = null;
        };
        BtnStart.BeginAnimation(UIElement.OpacityProperty, btnFade);
        var up = new DoubleAnimation(22, 0, new Duration(TimeSpan.FromMilliseconds(850)))
        {
            BeginTime = TimeSpan.FromMilliseconds(150),
            EasingFunction = Motion.SoftOut,
        };
        Timeline.SetDesiredFrameRate(up, 240);
        rise.BeginAnimation(TranslateTransform.YProperty, up);
    }

    void BtnStart_Click(object sender, RoutedEventArgs e) => BeginConnect();

    void BtnLink_Click(object sender, RoutedEventArgs e) => BeginConnect();

    /// <summary>Skip the handshake and enter the main page in offline or connected-without-network state.</summary>
    void SkipLink_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _connectTimer.Stop();
        bool found = _foundPending;
        if (!found)
            try { found = _probeCodexRunning(); } catch { found = false; }
        _prefetched = null;
        _prefetchedAccount = null;
        EnterMainWithMode(found ? ConnectEntryMode.SkipConnectedNoQuota : ConnectEntryMode.SkipOffline);
    }

    void BeginConnect()
    {
        if (_startupTransitionActive) return;
        _connectOpenedAt = DateTime.Now;
        ConnectTitle.Text = Spread(Loc.T("connect.title"), ' ');
        ConnectMsg.Text = Spread(Loc.T("connect.bottom"), ' ');
        StartLoadingDots();
        BtnLink.Visibility = Visibility.Collapsed;
        _dotTick = 0;

        if (SplashPage.Visibility == Visibility.Visible)
        {
            BeginStartupTransition(SystemParameters.ClientAreaAnimation);
        }
        else
        {
            ConnectPage.Visibility = Visibility.Visible;
            TitleIcon.Visibility = TitleName.Visibility = Visibility.Visible;
            LoadDots.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(350)) { EasingFunction = Motion.DecelerateMax });
        }

        _connectDeadline = DateTime.Now.AddSeconds(12);
        _foundPending = false;
        _prefetched = null;
        _prefetchedAccount = null;
        _prefetchedThreads = null;
        _threadsPrefetched = false;
        _connectTimer.Start();
    }

    void ConnectTick(object? sender, EventArgs e)
    {
        _dotTick++;
        // Probe immediately from tick 1 and enter the main page as soon as connect + detect both succeed (no 5s floor).
        bool needDetect = _prefetched is not { State: not QuotaState.Unknown } || _prefetchedAccount == null || !_threadsPrefetched;
        if ((_dotTick == 1 || _dotTick % 2 == 0) && !_probing && needDetect)
        {
            _probing = true;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                bool found = false;
                try { found = _probeCodexRunning(); } catch { }
                Dispatcher.BeginInvoke(() =>
                {
                    if (_connectTimer.IsEnabled) _foundPending = found;
                });
                QuotaSnapshot? snap = null;
                RateLimitsClient.AccountInfo? account = null;
                List<CodexService.RunningThread>? threads = null;
                if (found)
                {
                    bool needQa = _prefetched is not { State: not QuotaState.Unknown } || _prefetchedAccount == null;
                    bool needThreads = !_threadsPrefetched;
                    var qaTask = needQa
                        ? System.Threading.Tasks.Task.Run(() =>
                        {
                            QuotaSnapshot? q = null;
                            RateLimitsClient.AccountInfo? a = null;
                            try { q = _probeQuota(); } catch { }
                            if (q is { State: not QuotaState.Unknown })
                                try { a = _probeAccount(); } catch { }
                            return (q, a);
                        })
                        : System.Threading.Tasks.Task.FromResult<(QuotaSnapshot?, RateLimitsClient.AccountInfo?)>((_prefetched, _prefetchedAccount));
                    var tTask = needThreads
                        ? System.Threading.Tasks.Task.Run(() => { try { return _probeThreads(); } catch { return (List<CodexService.RunningThread>?)null; } })
                        : System.Threading.Tasks.Task.FromResult<List<CodexService.RunningThread>?>(_prefetchedThreads);
                    System.Threading.Tasks.Task.WaitAll(qaTask, tTask);
                    snap = qaTask.Result.Item1;
                    account = qaTask.Result.Item2;
                    threads = tTask.Result;
                }
                Dispatcher.BeginInvoke(() =>
                {
                    _probing = false;
                    if (_connectTimer.IsEnabled)
                    {
                        _foundPending = found;
                        if (snap != null) _prefetched = snap;
                        if (account != null) _prefetchedAccount = account;
                        if (threads != null) { _prefetchedThreads = threads; _threadsPrefetched = true; }
                        TryEnterFromConnect();
                    }
                });
            });
        }
        TryEnterFromConnect();
        if (_connectTimer.IsEnabled && DateTime.Now >= _connectDeadline)
        {
            _connectTimer.Stop();
            StopLoadingDots();
            ConnectMsg.Text = Spread(Loc.T("connect.timeout"), ' ');
            BtnLink.Visibility = Visibility.Visible;
            Motion.SlideFadeIn(BtnLink, Motion.Fast, 6);
        }
    }

    /// <summary>Immediate entry gate once Codex connection + quota/account/threads detection all succeed.</summary>
    void TryEnterFromConnect()
    {
        if (!_foundPending || !_connectTimer.IsEnabled) return;
        if (_prefetched is not { State: not QuotaState.Unknown } || _prefetchedAccount == null || !_threadsPrefetched)
            return;
        _connectTimer.Stop();
        EnterMainWithMode(ConnectEntryMode.AutoSuccess);
    }

    void EnterMain() => EnterMainWithMode(
        _prefetched is { State: not QuotaState.Unknown } ? ConnectEntryMode.AutoSuccess
        : _conn == ConnState.NoNetwork ? ConnectEntryMode.SkipConnectedNoQuota
        : ConnectEntryMode.SkipOffline);

    void EnterMainWithMode(ConnectEntryMode entryMode, bool emitLog = true)
    {
        FinishStartupTransition(preserveContent: true);
        _materialMainEntered = true;
        if (_prefetchedThreads is { } prefetchedThreads)
        {
            _prefetchedThreads = null;
            _threadsPrefetched = false;
            _threads = prefetchedThreads;
            RefreshTargetThread();
        }
        UpdateMaterialCoverage();
        LayoutRoot.UpdateLayout(); // Glass startup hides the dashboard until now; quota animation needs its measured width.
        StopLoadingDots();

        bool showToastOnEnter = false;
        if (entryMode == ConnectEntryMode.AutoSuccess && _prefetched is { } snap)
        {
            _prefetched = null;
            _snap = snap;
            _account = _prefetchedAccount;
            _prefetchedAccount = null;
            _lastDetectAt = snap.ObservedAt != default ? snap.ObservedAt : _clock();
            _conn = ConnState.Online;
            _isDisconnected = false;
            _disconnectToastShownForOutage = false;
            _lastLoggedConn = ConnState.Online;
            _lastLoggedAvailPct = Math.Round(AvailablePercentOf(snap));
            _entryRevealPending = true;
            _revealDelayMs = 500;
            if (emitLog)
                WriteLogBadges(new[] { LogCategory.Connect, LogCategory.Detect }, new[] { false, false }, Loc.T("log.startup.ok"));
        }
        else if (entryMode == ConnectEntryMode.SkipConnectedNoQuota)
        {
            _prefetched = null;
            _prefetchedAccount = null;
            _snap = QuotaSnapshot.Unknown(Loc.T("status.offline"));
            _account = null;
            _lastDetectAt = _clock();
            _conn = ConnState.NoNetwork;
            _isDisconnected = false;
            _lastLoggedConn = ConnState.NoNetwork;
            _lastLoggedAvailPct = null;
            if (emitLog)
                WriteLogBadges(new[] { LogCategory.Connect, LogCategory.Detect }, new[] { false, true }, Loc.T("log.startup.skipNoNet"));
        }
        else
        {
            _prefetched = null;
            _prefetchedAccount = null;
            _snap = QuotaSnapshot.Unknown(Loc.T("status.offline"));
            _account = null;
            _lastDetectAt = _clock();
            _conn = ConnState.Offline;
            _isDisconnected = true;
            _lastLoggedConn = ConnState.Offline;
            _lastLoggedAvailPct = null;
            if (emitLog)
                WriteLogBadges(new[] { LogCategory.Connect, LogCategory.Detect }, new[] { true, true }, Loc.T("log.startup.skipOffline"));
            showToastOnEnter = true;
        }

        Render();
        RefreshPinnedTaskBar();

        ConnectPage.BeginAnimation(OpacityProperty, null);
        ConnectPage.Opacity = 1;
        if (ThemeManager.TransparencyEnabled)
            ConnectPage.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(300)) { EasingFunction = Motion.SoftOut });
        var up = new Duration(TimeSpan.FromMilliseconds(520));
        var t = new TranslateTransform();
        ConnectPage.RenderTransform = t;
        var slide = new DoubleAnimation(0, -ActualHeight, up) { EasingFunction = Motion.AccelerateOff };
        Timeline.SetDesiredFrameRate(slide, 240);
        slide.Completed += (_, _) =>
        {
            ConnectPage.Visibility = Visibility.Collapsed;
            ConnectPage.RenderTransform = new TranslateTransform(); // 复位供下次进入
            if (showToastOnEnter && _isDisconnected) ShowDisconnectToast();
        };
        t.BeginAnimation(TranslateTransform.YProperty, slide);
        if (!SystemParameters.ClientAreaAnimation && showToastOnEnter && _isDisconnected) ShowDisconnectToast();
        UpdateScanInterval();
    }

    async void BtnRecheck_Click(object sender, RoutedEventArgs e)
    {
        if (_scanning) return;
        _scanning = true;

        BtnRecheck.IsEnabled = false;
        BtnRecheck.Content = Loc.T("cmd.checking");
        var pulse = new DoubleAnimation(1, 0.55, new Duration(TimeSpan.FromMilliseconds(320)))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
        };
        BtnRecheck.BeginAnimation(OpacityProperty, pulse);

        await ScanAsyncCore(manual: true);

        BtnRecheck.BeginAnimation(OpacityProperty, null);
        BtnRecheck.Opacity = 1;
        BtnRecheck.Content = Loc.T("cmd.recheck");
        BtnRecheck.IsEnabled = true;
        _scanning = false;

        ShowBtnStatus(_conn switch
        {
            ConnState.Online => Loc.T("cmd.detectOk"),
            ConnState.NoNetwork => Loc.T("cmd.detectNet"),
            _ => Loc.T("connect.timeout"),
        });
    }

    // ---------- modes ----------
    void Navigation_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton option && Enum.TryParse((string)option.Tag, out ViewMode view))
            SwitchView(view);
    }

    void SwitchView(ViewMode view)
    {
        if (_view == view) return;
        bool crossGroup = (_view == ViewMode.Auto) != (view == ViewMode.Auto);
        _view = view;
        int revision = ++_viewRevision;
        if (view == ViewMode.Settings) LoadSettingsSelection();
        UpdateNavigation(animate: true, durationMs: crossGroup ? 460 : 380);
        ConvoPick.IsDropDownOpen = false;
        if (ContentHost.IsKeyboardFocusWithin) System.Windows.Input.Keyboard.ClearFocus();
        ContentHost.IsHitTestVisible = false;

        void Reveal()
        {
            if (revision != _viewRevision) return;
            RunPage.Visibility = view == ViewMode.Auto ? Visibility.Visible : Visibility.Collapsed;
            SettingsPage.Visibility = view == ViewMode.Settings ? Visibility.Visible : Visibility.Collapsed;
            LogPage.Visibility = view == ViewMode.Log ? Visibility.Visible : Visibility.Collapsed;
            if (view == ViewMode.Log)
            {
                RefreshPinnedTaskBar();
                MoveLogFilterPill(animate: false);
                LogScroll.ScrollToEnd();
                Dispatcher.BeginInvoke(new Action(() => MoveLogFilterPill(animate: false)), DispatcherPriority.Loaded);
            }
            else if (view == ViewMode.Settings)
            {
                UpdateSettingsCardClips();
                Dispatcher.BeginInvoke(new Action(UpdateSettingsCardClips), DispatcherPriority.Loaded);
            }
            ContentHost.BeginAnimation(OpacityProperty, null);
            ContentHost.Opacity = 1;
            ContentHost.IsHitTestVisible = true;
            if (SystemParameters.ClientAreaAnimation)
                ContentHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(crossGroup ? 280 : 260))
                    { EasingFunction = Motion.SoftOut });
        }

        if (!SystemParameters.ClientAreaAnimation)
        {
            Reveal();
            return;
        }
        // Swap only at zero opacity so card edges and text never double up.
        var fadeOut = new DoubleAnimation(ContentHost.Opacity, 0, TimeSpan.FromMilliseconds(crossGroup ? 160 : 140))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        fadeOut.Completed += (_, _) => Reveal();
        ContentHost.BeginAnimation(OpacityProperty, fadeOut);
    }

    void UpdateNavigation(bool animate, int durationMs = 380)
    {
        animate &= SystemParameters.ClientAreaAnimation;
        _updatingNavigation = true;
        foreach (var button in _modeButtons) button.IsChecked = (string)button.Tag == _view.ToString();
        TabRow.UpdateLayout();
        _updatingNavigation = false;
        UpdateModeTrackGeometry();
        MoveModePill(animate, durationMs);
        _settingsMorph.MorphTo(_view == ViewMode.Settings ? MorphIcons.Settings2 : MorphIcons.Settings, animate);
        _logMorph.MorphTo(_view == ViewMode.Log ? MorphIcons.FileText : MorphIcons.ScrollText, animate);
    }

    void BtnGithub_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e) => SetGithubHover(true);
    void BtnGithub_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e) => SetGithubHover(false);

    void SetGithubHover(bool hovered)
    {
        BtnGithub.ApplyTemplate();
        var glyph = (FrameworkElement)BtnGithub.Template.FindName("GithubGlyph", BtnGithub);
        var transforms = (TransformGroup)glyph.RenderTransform;
        if (transforms.IsFrozen) glyph.RenderTransform = transforms = transforms.Clone();
        bool animate = BtnGithub.IsLoaded && SystemParameters.ClientAreaAnimation;
        var duration = TimeSpan.FromMilliseconds(animate ? hovered ? 240 : 200 : 0);
        DoubleAnimation To(double value) => new(value, duration) { EasingFunction = Motion.SettleOut };
        var scale = (ScaleTransform)transforms.Children[0];
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, To(hovered && animate ? 1.08 : 1));
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, To(hovered && animate ? 1.08 : 1));
        transforms.Children[1].BeginAnimation(RotateTransform.AngleProperty, To(hovered && animate ? -6 : 0));
        transforms.Children[2].BeginAnimation(TranslateTransform.YProperty, To(hovered && animate ? -2 : 0));
    }

    void BtnGithub_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo((string)BtnGithub.Tag) { UseShellExecute = true }); }
        catch { ShowHint(Loc.T("github.openFailed", (string)BtnGithub.Tag), confirm: null); }
    }

    void ModeTrack_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateModeTrackGeometry();
        if (!_updatingNavigation && _modeSlide == null) MoveModePill(animate: false);
    }

    void UpdateModeTrackGeometry()
    {
        var tracks = new GeometryGroup();
        var clip = new GeometryGroup();
        foreach (var track in new[] { RunModeTrack, ToolModeTrack })
        {
            var bounds = new Rect(track.TranslatePoint(new Point(), TabRow), track.RenderSize);
            if (bounds.Width <= 8 || bounds.Height <= 8) continue;
            tracks.Children.Add(new RectangleGeometry(bounds, 12, 12));
            bounds.Inflate(-4, -4);
            clip.Children.Add(new RectangleGeometry(bounds, 9, 9));
        }
        ModeTrackFace.Data = tracks;
        ModePillLayer.Clip = clip;
    }

    void MoveModePill(bool animate, int durationMs = 380)
    {
        var target = _modeButtons.First(b => (string)b.Tag == _view.ToString());
        if (target.ActualWidth <= 0) return;
        var transform = (TranslateTransform)ModePill.RenderTransform;
        double fromX = transform.X, fromWidth = ModePill.Width;
        double x = target.TranslatePoint(new Point(), TabRow).X;
        animate &= SystemParameters.ClientAreaAnimation;
        _modeSlide = null;
        CompositionTarget.Rendering -= ModePill_Rendering;
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        ModePill.BeginAnimation(WidthProperty, null);
        // Keep the visible starting value until WPF advances the new animation's first frame.
        transform.X = animate ? fromX : x;
        ModePill.Width = animate ? fromWidth : target.ActualWidth;
        if (animate)
        {
            var slide = new DoubleAnimation(fromX, x, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = Motion.QuartOut };
            _modeSlide = slide;
            slide.Completed += (_, _) =>
            {
                if (ReferenceEquals(_modeSlide, slide)) MoveModePill(animate: false);
            };
            transform.BeginAnimation(TranslateTransform.XProperty, slide);
            ModePill.BeginAnimation(WidthProperty,
                new DoubleAnimation(fromWidth, target.ActualWidth, slide.Duration) { EasingFunction = Motion.QuartOut });
            CompositionTarget.Rendering += ModePill_Rendering;
        }
        UpdateModeInk();
    }

    void ModePill_Rendering(object? sender, EventArgs e) => UpdateModeInk();

    void UpdateModeInk()
    {
        double left = ((TranslateTransform)ModePill.RenderTransform).X;
        var selectedInk = (Brush)FindResource("AccentTextBrush");
        var dark = (Brush)FindResource("TextPrimaryBrush");
        foreach (var button in _modeButtons)
        {
            double start = button.TranslatePoint(new Point(button.Padding.Left, 0), TabRow).X;
            double end = start + button.ActualWidth - button.Padding.Left - button.Padding.Right;
            // Keep partially covered glyphs dark so their uncovered edge stays readable on white.
            bool covered = start >= left - 0.5 && end <= left + ModePill.Width + 0.5;
            bool overlap = end > left && start < left + ModePill.Width;
            string? key = covered ? "AccentTextBrush" : overlap ? "TextPrimaryBrush" : null;
            if (key != null)
            {
                if (!ReferenceEquals(button.Foreground, covered ? selectedInk : dark))
                    button.SetResourceReference(Control.ForegroundProperty, key);
            }
            else if (button.ReadLocalValue(Control.ForegroundProperty) != DependencyProperty.UnsetValue)
                button.ClearValue(Control.ForegroundProperty);
        }
    }

    // ---------- attachments ----------
    void BtnAttach_Click(object sender, RoutedEventArgs e)
    {
        if (!ActiveTask.MultiPromptEnabled) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Multiselect = true,
            Title = Loc.T("cmd.addAttachment"),
        };
        if (dlg.ShowDialog() != true) return;
        var item = ActivePromptItem;
        _attachments = item.Attachments;
        bool added = false;
        foreach (var f in dlg.FileNames)
        {
            if (item.Attachments.Contains(f)) continue;
            item.Attachments.Add(f);
            AttachList.Children.Add(BuildChip(f, animateEnter: true));
            added = true;
        }
        if (added) Dispatcher.BeginInvoke(new Action(UpdatePromptBoxHeight), DispatcherPriority.Loaded);
        if (added && item.State == PromptItemState.Completed)
        {
            item.State = PromptItemState.Pending;
            RebuildPromptSteps(animatePill: false);
        }
        SaveTasks();
    }

    /// <summary>Remove chips only — BtnAttach lives inside AttachList and must survive.</summary>
    void ClearAttachments()
    {
        if (ActiveTask.MultiPromptEnabled) ActivePromptItem.Attachments.Clear();
        ClearAttachChipsUiOnly();
    }

    UIElement BuildChip(string path, bool animateEnter = false)
    {
        string name = System.IO.Path.GetFileName(path);
        var chip = new Border
        {
            Style = (Style)FindResource("NeuChip"),
            Padding = new Thickness(12, 6, 8, 6),
            Margin = new Thickness(0, 0, 8, 0),
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = path,
        };
        chip.SetResourceReference(Border.BackgroundProperty, "TrackBrush");
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        var nameText = new TextBlock
        {
            Text = name,
            FontFamily = (FontFamily)FindResource("BodyFont"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 120,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        panel.Children.Add(nameText);
        var closeText = new TextBlock
        {
            Text = "",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe UI"),
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
        };
        closeText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        panel.Children.Add(closeText);
        chip.Child = panel;

        chip.RenderTransformOrigin = new Point(0.5, 0.5);
        if (animateEnter && IsLoaded && SystemParameters.ClientAreaAnimation)
        {
            var scaleIn = new ScaleTransform(0.92, 0.92);
            chip.RenderTransform = scaleIn;
            chip.Opacity = 0;
            var scaleDur = TimeSpan.FromMilliseconds(260);
            var opAnim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = Motion.SoftOut };
            var sxAnim = new DoubleAnimation(0.92, 1, scaleDur) { EasingFunction = Motion.QuartOut };
            var syAnim = new DoubleAnimation(0.92, 1, scaleDur) { EasingFunction = Motion.QuartOut };
            Timeline.SetDesiredFrameRate(opAnim, 240);
            Timeline.SetDesiredFrameRate(sxAnim, 240);
            Timeline.SetDesiredFrameRate(syAnim, 240);
            scaleIn.BeginAnimation(ScaleTransform.ScaleXProperty, sxAnim);
            scaleIn.BeginAnimation(ScaleTransform.ScaleYProperty, syAnim);
            chip.BeginAnimation(OpacityProperty, opAnim);
        }

        chip.MouseLeftButtonDown += (_, _) =>
        {
            if (_armed || Equals(chip.Tag, "removing")) return;
            chip.Tag = "removing";
            var item = ActivePromptItem;
            item.Attachments.Remove(path);
            if (item.State == PromptItemState.Completed)
            {
                item.State = PromptItemState.Pending;
                RebuildPromptSteps(animatePill: false);
            }
            SaveTasks();

            if (IsLoaded && SystemParameters.ClientAreaAnimation)
            {
                if (chip.RenderTransform is not ScaleTransform st || st.IsFrozen)
                {
                    st = new ScaleTransform(1, 1);
                    chip.RenderTransform = st;
                }
                double curOp = chip.Opacity;
                var exitDur = TimeSpan.FromMilliseconds(180);
                var shrink = new DoubleAnimation(st.ScaleX, 0.92, exitDur) { EasingFunction = Motion.GentleExit };
                var syOut = new DoubleAnimation(st.ScaleY, 0.92, exitDur) { EasingFunction = Motion.GentleExit };
                var opOut = new DoubleAnimation(curOp, 0, exitDur) { EasingFunction = Motion.GentleExit };
                Timeline.SetDesiredFrameRate(shrink, 240);
                Timeline.SetDesiredFrameRate(syOut, 240);
                Timeline.SetDesiredFrameRate(opOut, 240);
                shrink.Completed += (_, _) =>
                {
                    AttachList.Children.Remove(chip);
                    Dispatcher.BeginInvoke(new Action(UpdatePromptBoxHeight), DispatcherPriority.Loaded);
                };
                st.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
                st.BeginAnimation(ScaleTransform.ScaleYProperty, syOut);
                chip.BeginAnimation(OpacityProperty, opOut);
            }
            else
            {
                AttachList.Children.Remove(chip);
                Dispatcher.BeginInvoke(new Action(UpdatePromptBoxHeight), DispatcherPriority.Loaded);
            }
        };
        return chip;
    }

    // ---------- arm / disarm ----------
    void BtnRun_Click(object sender, RoutedEventArgs e)
    {
        if (_armed) { Disarm(Loc.T("log.shutdown.manual")); return; }
        if (!CommandIsComplete) return;
        bool running = false;
        try { running = _probeCodexRunning(); } catch { }
        if (!running)
        {
            ShowHint(Loc.T("cmd.needConnect"), confirm: null);
            return;
        }
        if (_conn == ConnState.NoNetwork)
        {
            ShowHint(Loc.T("cmd.noNetWarn"), confirm: StartWithIdleCheck);
            return;
        }
        StartWithIdleCheck();
    }

    void ShowHint(string body, Action? confirm, string? title = null, Action? cancel = null)
    {
        _hintConfirm = confirm;
        _hintCancel = cancel;
        HintTitle.Text = title ?? Loc.T("dialog.hintTitle");
        HintBody.Text = body;
        HintCancel.Visibility = confirm == null ? Visibility.Collapsed : Visibility.Visible;
        HintDialog.Visibility = Visibility.Visible;
        HintDialog.BeginAnimation(OpacityProperty, null);
        HintDialog.Opacity = 1;
        HintDialog.RenderTransform = Transform.Identity;
        if (SystemParameters.ClientAreaAnimation) Motion.SlideFadeIn(HintDialog, Motion.Normal, 8);
    }

    Action? _hintConfirm;
    Action? _hintCancel;
    void HintOk_Click(object sender, RoutedEventArgs e)
    {
        HintDialog.Visibility = Visibility.Collapsed;
        _hintCancel = null;
        var a = _hintConfirm; _hintConfirm = null;
        a?.Invoke();
    }

    void HintCancel_Click(object sender, RoutedEventArgs e)
    {
        HintDialog.Visibility = Visibility.Collapsed;
        _hintConfirm = null;
        var c = _hintCancel; _hintCancel = null;
        c?.Invoke();
    }

    void Arm() => ArmCore(sendIdleFirstPrompts: false);

    void Disarm(string why)
    {
        _runRevision++;
        _armed = false;
        _sending = false;
        _firedThisCycle = false;
        _taskMonitorTimer.Stop();
        Native.SetThreadExecutionState(Native.ES_CONTINUOUS);
        BtnRun.Content = Loc.T("cmd.run");
        SetRunFace(danger: false);
        SetCommandLocked(false);
        UpdateScanInterval();
        BtnStatus.Text = "";
        BtnStatus.Visibility = Visibility.Collapsed;
        Render();
        RefreshPinnedTaskBar();
        if (!string.IsNullOrEmpty(why))
        {
            bool isErr = why != Loc.T("log.shutdown.allDone") && why != Loc.T("log.shutdown.manual");
            WriteLogStatus(LogCategory.Shutdown, isErr, why);
        }
    }

    string DisplayName() => _targetThreadName.Length > 0 ? _targetThreadName : Loc.T("status.none");

    /// <summary>Lock editing controls while running, keeping slot and prompt tabs clickable for live progress inspection.</summary>
    void SetCommandLocked(bool locked)
    {
        foreach (var el in new FrameworkElement[]
        {
            ConvoRow, QuotaContinueTile, MultiPromptTile,
            BoxPrompt, AttachList, BtnMoveStepLeft, BtnMoveStepRight, BtnResetProgress
        })
        {
            el.IsEnabled = !locked;
            el.BeginAnimation(OpacityProperty,
                new DoubleAnimation(locked ? 0.55 : 1, Motion.Normal) { EasingFunction = Motion.DecelerateMax });
        }
        RebuildTaskTabs(animatePill: false);
        if (ActiveTask.MultiPromptEnabled) RebuildPromptSteps(animatePill: false);
        UpdateCommandState();
    }

    /// <summary>Crossfade the run key's face to the stronger stop-state accent.</summary>
    void SetRunFace(bool danger)
    {
        BtnRun.ApplyTemplate();
        if (BtnRun.Template.FindName("dangerFace", BtnRun) is Border face)
            face.BeginAnimation(OpacityProperty,
                new DoubleAnimation(danger ? 1 : 0, Motion.Normal) { EasingFunction = Motion.DecelerateMax });
    }

    void UpdateScanInterval()
    {
        _scanTimer.Stop();
        if (_isDisconnected)
        {
            _reconnectTimer.Interval = _settings.GetReconnectInterval();
            if (!_forceClose && _scanTask is not { IsCompleted: false } && !_reconnecting)
                _reconnectTimer.Start();
            return;
        }
        _reconnectTimer.Stop();
        _scanTimer.Interval = _settings.GetScanInterval(_armed);
        if (_scanTask is not { IsCompleted: false }) _scanTimer.Start();
    }

    // ---------- settings mode ----------
    void LoadSettingsSelection()
    {
        _loading = true;
        switch (_settings.ToThemeMode())
        {
            case CodexContinue.ThemeMode.Light: ThemeLight.IsChecked = true; break;
            case CodexContinue.ThemeMode.Dark: ThemeDark.IsChecked = true; break;
            default: ThemeSystem.IsChecked = true; break;
        }
        switch (_settings.ToLang())
        {
            case Loc.Lang.Zh: LangZh.IsChecked = true; break;
            case Loc.Lang.En: LangEn.IsChecked = true; break;
            default: LangSystem.IsChecked = true; break;
        }
        foreach (RadioButton option in ReconnectFrequencyOptions.Children)
            option.IsChecked = (string)option.Tag == _settings.ReconnectScanSeconds.ToString(CultureInfo.InvariantCulture);
        foreach (RadioButton option in IdleFrequencyOptions.Children)
            option.IsChecked = (string)option.Tag == _settings.IdleScanSeconds.ToString(CultureInfo.InvariantCulture);
        foreach (RadioButton option in RunningFrequencyOptions.Children)
            option.IsChecked = (string)option.Tag == _settings.RunningScanSeconds.ToString(CultureInfo.InvariantCulture);
        foreach (RadioButton option in AccentOptions.Children)
            option.IsChecked = (string)option.Tag == _settings.Accent;
        TransparencyOn.IsChecked = _settings.Transparency;
        TransparencyOff.IsChecked = !_settings.Transparency;
        LogModePersistent.IsChecked = string.Equals(_settings.LogMode, "persistent", StringComparison.OrdinalIgnoreCase);
        LogModeSession.IsChecked = !LogModePersistent.IsChecked;
        UpdateReconnectHint();
        UpdateLogModeHint();
        ReconnectApplied.BeginAnimation(OpacityProperty, null);
        ReconnectApplied.Opacity = 0;
        FrequencyApplied.BeginAnimation(OpacityProperty, null);
        FrequencyApplied.Opacity = 0;
        _loading = false;
    }

    static string FormatFrequencyText(int seconds) => seconds < 60
        ? Loc.T("settings.seconds", seconds)
        : Loc.T("settings.minutes", seconds / 60);

    void UpdateReconnectHint()
    {
        if (ReconnectFrequencyHint != null)
            ReconnectFrequencyHint.Text = Loc.T("settings.reconnectHint", FormatFrequencyText(_settings.ReconnectScanSeconds));
    }

    void UpdateLogModeHint()
    {
        if (LogModeHint != null)
            LogModeHint.Text = Loc.T(IsPersistentLogMode ? "settings.logModeHintPersistent" : "settings.logModeHintSession");
    }

    void ReconnectFrequency_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsUiLoaded || sender is not RadioButton option) return;
        int seconds = int.Parse((string)option.Tag, CultureInfo.InvariantCulture);
        _settings.ReconnectScanSeconds = seconds;
        _settings.Save();
        UpdateReconnectHint();
        UpdateDisconnectToastCopy();
        if (_isDisconnected) UpdateScanInterval();
        PulseAppliedBadge(ReconnectApplied);
    }

    void LogMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsUiLoaded || sender is not RadioButton option) return;
        _settings.LogMode = (string)option.Tag;
        _settings.Save();
        UpdateLogModeHint();
        if (IsPersistentLogMode) SavePersistedLogs();
        RebuildLogRowsFromEntries();
    }

    static void PulseAppliedBadge(UIElement badge)
    {
        var feedback = new DoubleAnimationUsingKeyFrames();
        feedback.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        feedback.KeyFrames.Add(new SplineDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(150)),
            new KeySpline(0.215, 0.61, 0.355, 1)));
        feedback.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1400))));
        feedback.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1700))));
        badge.BeginAnimation(OpacityProperty, feedback);
    }

    void Theme_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsUiLoaded) return;
        _settings.Theme = ThemeLight.IsChecked == true ? "light"
            : ThemeDark.IsChecked == true ? "dark" : "system";
        _settings.Save();
        ThemeManager.SetMode(_settings.ToThemeMode(), Application.Current);
    }

    void Accent_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsUiLoaded || sender is not RadioButton option) return;
        _settings.Accent = (string)option.Tag;
        _settings.Save();
        ThemeManager.SetAccent(_settings.Accent, Application.Current);
    }

    void Lang_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsUiLoaded) return;
        _settings.Language = LangZh.IsChecked == true ? "zh"
            : LangEn.IsChecked == true ? "en" : "system";
        _settings.Save();
        Loc.Set(_settings.ToLang());
        ApplyLoc();
        Render();
    }

    void UpdateDetectionHint() => RunningFrequencyHint.Text = Loc.T(
        _settings.RunningScanSeconds == 0 ? "settings.realtimeHint" : "settings.runningHint");

    void DetectionFrequency_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsUiLoaded || sender is not RadioButton option) return;
        int seconds = int.Parse((string)option.Tag, CultureInfo.InvariantCulture);
        bool idle = option.GroupName == "IdleFrequency";
        if (idle) _settings.IdleScanSeconds = seconds;
        else _settings.RunningScanSeconds = seconds;
        _settings.Save();
        if (idle != _armed) UpdateScanInterval();
        UpdateDetectionHint();
        PulseAppliedBadge(FrequencyApplied);
    }
}
