using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CodexContinue;

static class Beta13Checks
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    static readonly CodexService.SendResult Sent = new(CodexService.SendOutcome.Sent, "accepted");

    public static void SettingsAndVersion()
    {
        var defaults = new AppSettings();
        Require(defaults.ReconnectScanSeconds == 300, $"Expected default ReconnectScanSeconds=300, got {defaults.ReconnectScanSeconds}");
        Require(defaults.LogMode == "session", $"Expected default LogMode='session', got '{defaults.LogMode}'");

        foreach (int s in new[] { 60, 180, 300, 600, 1800 })
        {
            var cfg = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(new AppSettings { ReconnectScanSeconds = s }))!;
            Require(cfg.ReconnectScanSeconds == s && cfg.GetReconnectInterval() == TimeSpan.FromSeconds(s),
                $"ReconnectScanSeconds {s} did not round-trip");
        }
        foreach (int invalid in new[] { -1, 0, 45, 9999 })
        {
            var cfg = JsonSerializer.Deserialize<AppSettings>($"{{\"ReconnectScanSeconds\":{invalid},\"LogMode\":\"unknown\"}}")!;
            Require(cfg.ReconnectScanSeconds == 300 && cfg.LogMode == "session",
                $"Invalid settings did not normalize cleanly for {invalid}");
        }
        var p = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(new AppSettings { LogMode = "persistent" }))!;
        Require(p.LogMode == "persistent", "Persistent LogMode did not round-trip");

        var rel = ReleaseVersion.Parse("Beta 1.3.0");
        var finalRel = ReleaseVersion.Parse("1.3.0");
        Require(rel != null && rel.Label == "Beta 1.3.0" && finalRel != null && rel.CompareTo(finalRel) < 0,
            $"ReleaseVersion Beta 1.3.0 comparison failed: label={rel?.Label}");

        WithIsolatedWindow((main, _, _, _) =>
        {
            var reconnectOpts = Find<Panel>(main, "ReconnectFrequencyOptions").Children.OfType<RadioButton>().ToArray();
            Require(string.Join(",", reconnectOpts.Select(r => (string)r.Tag)) == "60,180,300,600,1800",
                "ReconnectFrequencyOptions tags mismatch");
            var root = (Grid)main.Content;
            main.Content = null;
            var host = new Window { Width = 1120, Height = 730, ShowActivated = false, Content = root };
            host.Show();
            try
            {
                Invoke(main, "SwitchView", Enum.Parse(typeof(MainWindow).GetNestedType("ViewMode", BindingFlags.NonPublic)!, "Settings"));
                Pump(450);
                var reconnect = Find<FrameworkElement>(main, "ReconnectFrequencyOptions");
                var idle = Find<FrameworkElement>(main, "IdleFrequencyOptions");
                var connCard = Find<FrameworkElement>(main, "ConnectionSettingsCard");
                var advCard = Find<FrameworkElement>(main, "AdvancedSettingsCard");
                var persistRadio = Find<RadioButton>(main, "LogModePersistent");
                var sessionRadio = Find<RadioButton>(main, "LogModeSession");
                Require(reconnect.TranslatePoint(new Point(), root).Y < idle.TranslatePoint(new Point(), root).Y,
                    "ReconnectFrequencyOptions must sit above IdleFrequencyOptions");
                Require(advCard.TranslatePoint(new Point(), root).Y > connCard.TranslatePoint(new Point(), root).Y,
                    "AdvancedSettingsCard must sit below ConnectionSettingsCard");
                Require(persistRadio.IsChecked == false && sessionRadio.IsChecked == true,
                    "Session mode should be selected by default");
            }
            finally
            {
                host.Content = null;
                host.Close();
                main.Content = root;
            }
        });
    }

    public static void ClearConfirmAndPersistence()
    {
        string settingsPath = Path.Combine(Path.GetTempPath(), $"b13-cfg-{Guid.NewGuid():N}.json");
        string logsPath = Path.Combine(Path.GetTempPath(), $"b13-logs-{Guid.NewGuid():N}.json");
        try
        {
            RunWithPaths(settingsPath, logsPath, showHost: true, main =>
            {
                var catType = typeof(MainWindow).GetNestedType("LogCategory", BindingFlags.NonPublic)!;
                Invoke(main, "WriteLog", Enum.Parse(catType, "Connect"), "测试日志一条", null, Array.Empty<string>());
                var logList = Find<StackPanel>(main, "LogList");
                Require(logList.Children.Count == 1, "Initial log entry missing");
                string stampSession = ExtractTimestamp((Border)logList.Children[0]);
                Require(stampSession.Length == 8 && !stampSession.Contains('-'),
                    $"Session timestamp should be HH:mm:ss, got '{stampSession}'");
                Require(!File.Exists(logsPath), "Session mode unexpectedly wrote logs to disk");

                // Clear confirmation: Cancel preserves logs, OK clears logs
                Invoke(main, "BtnClearLog_Click", main, new RoutedEventArgs());
                Require(Find<FrameworkElement>(main, "HintDialog").Visibility == Visibility.Visible,
                    "Clear log did not show confirmation dialog");
                Invoke(main, "HintCancel_Click", main, new RoutedEventArgs());
                Require(logList.Children.Count == 1, "Cancelling clear log still deleted logs");
                Invoke(main, "BtnClearLog_Click", main, new RoutedEventArgs());
                Invoke(main, "HintOk_Click", main, new RoutedEventArgs());
                Require(logList.Children.Count == 0, "Confirming clear log did not clear LogList");

                // Switch to persistent mode
                Find<RadioButton>(main, "LogModePersistent").IsChecked = true;
                Pump(50);
                Invoke(main, "WriteLog", Enum.Parse(catType, "Detect"), "持久化测试日志", null, Array.Empty<string>());
                Require(File.Exists(logsPath), "Persistent mode did not write logs.json");
                string stampPersist = ExtractTimestamp((Border)logList.Children[0]);
                Require(stampPersist.Length == 19 && stampPersist.Contains('-'),
                    $"Persistent timestamp should include yyyy-MM-dd HH:mm:ss, got '{stampPersist}'");
            });

            // Re-open fresh MainWindow with same settings/logs files -> persisted log must reload automatically!
            RunWithPaths(settingsPath, logsPath, showHost: true, main =>
            {
                var logList = Find<StackPanel>(main, "LogList");
                Require(logList.Children.Count == 1 && ExtractMessage((Border)logList.Children[0]).Contains("持久化测试日志"),
                    "Fresh MainWindow in persistent mode did not reload prior session logs");

                Invoke(main, "BtnClearLog_Click", main, new RoutedEventArgs());
                Invoke(main, "HintOk_Click", main, new RoutedEventArgs());
                Require(logList.Children.Count == 0 && !File.Exists(logsPath),
                    "Confirming clear in persistent mode did not remove persisted log file");
            });
        }
        finally
        {
            if (File.Exists(settingsPath)) try { File.Delete(settingsPath); } catch { }
            if (File.Exists(logsPath)) try { File.Delete(logsPath); } catch { }
        }
    }

    public static void ConnectDisconnectReconnectAndToast() => WithIsolatedWindow((main, _, _, _) =>
    {
        Loc.Set(Loc.Lang.Zh);
        Invoke(main, "ApplyLoc");
        bool isRunning = true;
        QuotaSnapshot curQuota = new(QuotaState.Ready, DateTime.Now.AddHours(3), "test", UsedPercent: 25, WeeklyPercent: 10, ObservedAt: DateTime.Now);
        RateLimitsClient.AccountInfo? curAccount = new("tester@example.com", "plus");
        List<CodexService.RunningThread> curThreads = new() { new("t1", "Chat Alpha", false, true) };

        Set(main, "_probeCodexRunning", (Func<bool>)(() => isRunning));
        Set(main, "_probeQuota", (Func<QuotaSnapshot>)(() => curQuota));
        Set(main, "_probeAccount", (Func<RateLimitsClient.AccountInfo?>)(() => curAccount));
        Set(main, "_probeThreads", (Func<List<CodexService.RunningThread>>)(() => curThreads));

        // 1. Immediate auto-enter from ConnectPage (NO 5s floor!)
        main.Width = 1120;
        main.Height = 730;
        main.ShowActivated = false;
        UpdateChecks.IsolateLoadedWindow(main);
        Set(main, "_scanTask", Task.CompletedTask);
        main.Show();
        Pump(80);
        var sw = Stopwatch.StartNew();
        Invoke(main, "BeginConnect");
        while (sw.Elapsed < TimeSpan.FromSeconds(3.5))
        {
            Pump(80);
            if (Field<bool>(main, "_materialMainEntered") && !Field<DispatcherTimer>(main, "_connectTimer").IsEnabled)
                break;
        }
        Require(Field<bool>(main, "_materialMainEntered") && sw.Elapsed < TimeSpan.FromSeconds(3.5),
            $"ConnectPage failed to enter immediately without 5s floor (elapsed={sw.Elapsed.TotalSeconds:0.00}s)");
        Pump(700);
        var logList = Find<StackPanel>(main, "LogList");
        Require(LastLogMatches(logList, new[] { "连接", "检测" }, "成功连接 Codex 并获取额度信息"),
            "Missing startup [连接][检测] log");

        // 2. Auto-detect disconnect -> [断连] log, _reconnectTimer starts, DisconnectToast appears
        isRunning = false;
        Wait((Task)Invoke(main, "ScanAsync")!);
        Require(Field<bool>(main, "_isDisconnected") && Field<DispatcherTimer>(main, "_reconnectTimer").IsEnabled &&
            !Field<DispatcherTimer>(main, "_scanTimer").IsEnabled,
            "Disconnect did not switch from _scanTimer to _reconnectTimer");
        Require(LastLogMatches(logList, new[] { "断连" }, "未连接到 Codex，未获取到额度信息。请确保 Codex 正常运行中"),
            "Disconnect log wording mismatch");
        Pump(320);
        Require(Find<FrameworkElement>(main, "DisconnectToast").Visibility == Visibility.Visible,
            "DisconnectToast did not appear");

        // 3. Reconnect tick while still offline -> [连接][检测] fail; dismissed toast stays dismissed during same outage
        Wait((Task)Invoke(main, "ReconnectTickAsync")!);
        Require(LastLogMatches(logList, new[] { "连接", "检测" }, "未连接到 Codex，未获取到额度信息。请打开 Codex 后重新尝试"),
            "Reconnect failure log mismatch");
        Click(main, "BtnDisconnectToastClose");
        var swToast = Stopwatch.StartNew();
        while (Find<FrameworkElement>(main, "DisconnectToast").Visibility != Visibility.Collapsed && swToast.Elapsed < TimeSpan.FromMilliseconds(900))
            Pump(40);
        Require(Find<FrameworkElement>(main, "DisconnectToast").Visibility == Visibility.Collapsed,
            $"Manual close X did not close DisconnectToast (vis={Find<FrameworkElement>(main, "DisconnectToast").Visibility}, op={Find<FrameworkElement>(main, "DisconnectToast").Opacity:0.00}, hit={Find<FrameworkElement>(main, "DisconnectToast").IsHitTestVisible}, rev={Field<int>(main, "_disconnectToastRevision")})");
        Wait((Task)Invoke(main, "ReconnectTickAsync")!);
        Require(Find<FrameworkElement>(main, "DisconnectToast").Visibility == Visibility.Collapsed,
            "DisconnectToast re-opened during same outage after manual dismissal");

        // 4. Fresh outage -> shows toast again; then Codex comes back -> reconnects & toast STAYS visible until manual X!
        isRunning = true;
        Wait((Task)Invoke(main, "ReconnectTickAsync")!);
        Require(LastLogMatches(logList, new[] { "连接", "检测" }, "成功重连 Codex，成功获取额度信息"),
            "Reconnect success log mismatch");
        isRunning = false;
        Wait((Task)Invoke(main, "ScanAsync")!); // second outage
        Pump(320);
        Require(Find<FrameworkElement>(main, "DisconnectToast").Visibility == Visibility.Visible,
            "DisconnectToast did not appear on new outage");

        // Now reconnect with Codex running + quota ok -> toast MUST NOT auto-close!
        isRunning = true;
        Wait((Task)Invoke(main, "ReconnectTickAsync")!);
        Pump(260);
        Require(!Field<bool>(main, "_isDisconnected") && !Field<DispatcherTimer>(main, "_reconnectTimer").IsEnabled &&
            Field<DispatcherTimer>(main, "_scanTimer").IsEnabled,
            "Successful reconnect did not restore detection timer");
        Require(Find<FrameworkElement>(main, "DisconnectToast").Visibility == Visibility.Visible,
            "DisconnectToast unexpectedly auto-closed on reconnect");
        Click(main, "BtnDisconnectToastClose");
        var swToast2 = Stopwatch.StartNew();
        while (Find<FrameworkElement>(main, "DisconnectToast").Visibility != Visibility.Collapsed && swToast2.Elapsed < TimeSpan.FromMilliseconds(900))
            Pump(40);
        Require(Find<FrameworkElement>(main, "DisconnectToast").Visibility == Visibility.Collapsed,
            "Manual close after reconnect failed");

        // 5. Reconnect with Codex running but no network -> [连接][检测] noNet, switches off auto-reconnect
        isRunning = false;
        Wait((Task)Invoke(main, "ScanAsync")!);
        isRunning = true;
        curAccount = null;
        Wait((Task)Invoke(main, "ReconnectTickAsync")!);
        Require(LastLogMatches(logList, new[] { "连接", "检测" }, "成功重连 Codex，未获取到额度信息。请检查联网配置"),
            "Reconnect no-network log mismatch");
        Require(!Field<bool>(main, "_isDisconnected") && !Field<DispatcherTimer>(main, "_reconnectTimer").IsEnabled,
            "Connected no-network must stop auto-reconnect and keep detection only");

        // 6. SkipLink scenarios
        Set(main, "_foundPending", false);
        isRunning = false;
        Find<Grid>(main, "ConnectPage").Visibility = Visibility.Visible;
        Invoke(main, "SkipLink_Click", main, new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left));
        Pump(40);
        Require(LastLogMatches(logList, new[] { "连接", "检测" }, "未连接到 Codex，未获取到额度信息。请打开 Codex 后重新尝试连接"),
            "Offline Skip log mismatch");

        isRunning = true;
        Find<Grid>(main, "ConnectPage").Visibility = Visibility.Visible;
        Invoke(main, "SkipLink_Click", main, new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left));
        Pump(40);
        Require(LastLogMatches(logList, new[] { "连接", "检测" }, "成功连接 Codex，未获取到额度信息。请检查网络配置"),
            "Connected no-net Skip log mismatch");
    });

    public static void RunPinnedTasksAndShutdown() => WithIsolatedWindow((main, _, _, _) =>
    {
        Loc.Set(Loc.Lang.Zh);
        Invoke(main, "ApplyLoc");
        var threads = new List<CodexService.RunningThread>
        {
            new("t-alpha", "对话甲", true, true),
            new("t-beta", "对话乙", false, true),
        };
        Set(main, "_threads", threads);
        Invoke(main, "RefreshTargetThread");

        var combo = Find<ComboBox>(main, "ConvoPick");
        var prompt = Find<TextBox>(main, "BoxPrompt");
        var multiToggle = Find<CheckBox>(main, "ChkMultiPrompt");

        // Slot 0: 2 custom prompts + QuotaContinue
        combo.SelectedIndex = 0; // t-alpha
        multiToggle.IsChecked = true;
        prompt.Text = "实现超长十个字以上的任务提示词一"; // >8 chars -> 实现超长十个字以....
        Invoke(main, "AddPromptStep");
        prompt.Text = "短任务二"; // <=8 chars -> 短任务二

        // Slot 1: quota-only
        Invoke(main, "AddTaskSlot");
        combo.SelectedIndex = 0; // t-beta

        DateTime fakeNow = new(2026, 12, 8, 10, 0, 0);
        Set(main, "_clock", (Func<DateTime>)(() => fakeNow));
        Set(main, "_completionDebounce", TimeSpan.FromSeconds(3));
        var snapshots = new Dictionary<string, CodexService.ThreadTurnSnapshot>
        {
            ["t-alpha"] = new(CodexService.ThreadLifecycleState.Running, "a-0", null, fakeNow),
            ["t-beta"] = new(CodexService.ThreadLifecycleState.UsageLimitExceeded, "b-0", "usage_limit_exceeded", fakeNow),
        };
        Set(main, "_readTurnSnapshot", (Func<string?, CodexService.ThreadTurnSnapshot>)(id => snapshots[id!]));
        Set(main, "_sendQueued", (Func<string, string?, Task<CodexService.SendResult>>)((_, _) => Task.FromResult(Sent)));

        var ready = new QuotaSnapshot(QuotaState.Ready, fakeNow.AddHours(4), "test", UsedPercent: 30, WeeklyPercent: 10, ObservedAt: fakeNow);
        Set(main, "_snap", ready);
        Invoke(main, "Arm");

        var logList = Find<StackPanel>(main, "LogList");
        var pinnedCard = Find<FrameworkElement>(main, "PinnedTasksCard");
        var pinnedList = Find<StackPanel>(main, "PinnedTasksList");

        Require(LastLogMatches(logList, new[] { "运行" }, "自动续跑开启，2 个对话共计 3 个提示词待发送"),
            "Run log count/text mismatch with quota-only slot included");
        Require(pinnedCard.Visibility == Visibility.Visible && pinnedList.Children.Count == 2,
            $"Expected 2 pinned rows, got {pinnedList.Children.Count}");

        string pinned0 = ExtractMessage(pinnedList.Children[0]);
        Require(pinned0 == "待当前任务结束，将发送 实现超长十个字以.... 任务提示词至 对话甲 对话，续跑已开启",
            $"Unexpected pinned row 0 text: '{pinned0}'");
        VerifyRedSpans(pinnedList.Children[0], new[] { "实现超长十个字以....", "对话甲", "续跑已开启" });

        // Quota exhausted -> pinned rows show ETA
        var exhausted = new QuotaSnapshot(QuotaState.Limited, new DateTime(2026, 12, 8, 21, 30, 0), "limit", UsedPercent: 100, WeeklyPercent: 10, BannerVisible: true, ObservedAt: fakeNow);
        Set(main, "_snap", exhausted);
        Set(main, "_target", exhausted.ResetAt!);
        Invoke(main, "RefreshPinnedTaskBar");
        string pinnedEta = ExtractMessage(pinnedList.Children[0]);
        Require(pinnedEta == "预计 21:30 发送 实现超长十个字以.... 任务提示词至 对话甲 对话，续跑已开启",
            $"Unexpected quota-exhausted pinned text: '{pinnedEta}'");

        // Recover quota -> completes turn a-0 -> sends step 1 -> timeline gets [发送] (NO 续跑 suffix) and pinned shifts to step 2!
        Set(main, "_snap", ready);
        Invoke(main, "RefreshPinnedTaskBar");
        snapshots["t-alpha"] = new(CodexService.ThreadLifecycleState.Completed, "a-0", null, fakeNow);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        fakeNow = fakeNow.AddSeconds(4);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);

        Require(LastLogMatches(logList, new[] { "发送" }, "已发送 实现超长十个字以.... 任务提示词至 对话甲 对话"),
            "Sent timeline log mismatch");
        VerifyRedSpans((Border)logList.Children[^1], new[] { "实现超长十个字以....", "对话甲" }, forbidSuffix: "续跑");
        string pinnedAfter1 = ExtractMessage(pinnedList.Children[0]);
        Require(pinnedAfter1 == "待当前任务结束，将发送 短任务二 任务提示词至 对话甲 对话，续跑已开启",
            $"Pinned row 0 did not advance to step 2: '{pinnedAfter1}'");

        // Complete step 1 & send step 2 -> Slot 0 has no more queued prompts, vanishes from pinned list!
        snapshots["t-alpha"] = new(CodexService.ThreadLifecycleState.Running, "a-1", null, fakeNow);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        snapshots["t-alpha"] = new(CodexService.ThreadLifecycleState.Completed, "a-1", null, fakeNow);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        fakeNow = fakeNow.AddSeconds(4);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        Require(pinnedList.Children.Count == 1 && ExtractMessage(pinnedList.Children[0]).Contains("对话乙"),
            "Completed slot prompts should disappear from pinned task bar once last prompt is sent");

        // Complete both final turns -> [关停] log, stays open (not force-closed), disarms & collapses pinned bar
        snapshots["t-alpha"] = new(CodexService.ThreadLifecycleState.Running, "a-2", null, fakeNow);
        snapshots["t-beta"] = new(CodexService.ThreadLifecycleState.Running, "b-1", null, fakeNow);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        snapshots["t-alpha"] = new(CodexService.ThreadLifecycleState.Completed, "a-2", null, fakeNow);
        snapshots["t-beta"] = new(CodexService.ThreadLifecycleState.Completed, "b-1", null, fakeNow);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        fakeNow = fakeNow.AddSeconds(4);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);

        Require(!Field<bool>(main, "_armed") && !Field<bool>(main, "_forceClose"),
            "Shutdown should disarm automation without terminating window");
        Require(pinnedCard.Visibility == Visibility.Collapsed, "PinnedTasksCard must collapse when done");
        Require(LastLogMatches(logList, new[] { "关停" }, "所有任务均已正常完成，程序自动退出"),
            "Final shutdown log wording mismatch");
    });

    static void RunWithPaths(string settingsPath, string logsPath, bool showHost, Action<MainWindow> action)
    {
        var prevSync = SynchronizationContext.Current;
        var sProp = typeof(AppSettings).GetProperty("FilePathOverride", BindingFlags.Static | BindingFlags.NonPublic)!;
        var lProp = typeof(MainWindow).GetProperty("LogFilePathOverride", BindingFlags.Static | BindingFlags.NonPublic)!;
        string? prevS = (string?)sProp.GetValue(null);
        string? prevL = (string?)lProp.GetValue(null);
        sProp.SetValue(null, settingsPath);
        lProp.SetValue(null, logsPath);
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var main = new MainWindow { Width = 1120, Height = 730, ShowActivated = false };
        Invoke(main, "ApplyLoc");
        if (showHost)
        {
            UpdateChecks.IsolateLoadedWindow(main);
            Set(main, "_scanTask", Task.CompletedTask);
            main.Show();
            Pump(60);
        }
        try { action(main); }
        finally
        {
            Field<DispatcherTimer>(main, "_scanTimer").Stop();
            Field<DispatcherTimer>(main, "_reconnectTimer").Stop();
            Field<DispatcherTimer>(main, "_connectTimer").Stop();
            Field<DispatcherTimer>(main, "_taskMonitorTimer").Stop();
            Set(main, "_forceClose", true);
            main.Close();
            SynchronizationContext.SetSynchronizationContext(prevSync);
            sProp.SetValue(null, prevS);
            lProp.SetValue(null, prevL);
        }
    }

    static void WithIsolatedWindow(Action<MainWindow, string, string, Grid> check)
    {
        string settingsPath = Path.Combine(Path.GetTempPath(), $"b13-s-{Guid.NewGuid():N}.json");
        string logsPath = Path.Combine(Path.GetTempPath(), $"b13-l-{Guid.NewGuid():N}.json");
        try
        {
            RunWithPaths(settingsPath, logsPath, showHost: false, main => check(main, settingsPath, logsPath, (Grid)main.Content));
        }
        finally
        {
            if (File.Exists(settingsPath)) try { File.Delete(settingsPath); } catch { }
            if (File.Exists(logsPath)) try { File.Delete(logsPath); } catch { }
        }
    }

    static string ExtractTimestamp(Border row)
    {
        var stack = (StackPanel)row.Child;
        var grid = (Grid)stack.Children[0];
        return ((TextBlock)grid.Children[0]).Text;
    }

    static string ExtractMessage(UIElement rowEl)
    {
        Grid grid = rowEl is Border b
            ? (Grid)((StackPanel)b.Child).Children[0]
            : (Grid)rowEl;
        var tb = grid.Children.OfType<TextBlock>().Last();
        return string.Concat(tb.Inlines.OfType<Run>().Select(r => r.Text));
    }

    static string[] ExtractBadges(Border row)
    {
        var stack = (StackPanel)row.Child;
        var grid = (Grid)stack.Children[0];
        var pillPanel = (StackPanel)grid.Children[1];
        return pillPanel.Children.OfType<Border>().Select(b => ((TextBlock)b.Child).Text).ToArray();
    }

    static bool LastLogMatches(StackPanel logList, string[] expectedBadges, string expectedMessage)
    {
        if (logList.Children.Count == 0) return false;
        var row = (Border)logList.Children[^1];
        var badges = ExtractBadges(row);
        string msg = ExtractMessage(row);
        return badges.SequenceEqual(expectedBadges) && msg == expectedMessage;
    }

    static void VerifyRedSpans(UIElement rowEl, string[] expectedRedTexts, string? forbidSuffix = null)
    {
        Grid grid = rowEl is Border b
            ? (Grid)((StackPanel)b.Child).Children[0]
            : (Grid)rowEl;
        var tb = grid.Children.OfType<TextBlock>().Last();
        var errColor = ((SolidColorBrush)Application.Current.FindResource("ErrBrush")).Color;
        var redRuns = tb.Inlines.OfType<Run>()
            .Where(r => r.Foreground is SolidColorBrush sc && sc.Color == errColor)
            .Select(r => r.Text)
            .ToArray();
        foreach (string expected in expectedRedTexts)
            Require(redRuns.Contains(expected), $"Missing ErrBrush red span '{expected}' in [{string.Join(", ", redRuns)}]");
        string full = string.Concat(tb.Inlines.OfType<Run>().Select(r => r.Text));
        if (!string.IsNullOrEmpty(forbidSuffix))
            Require(!full.Contains(forbidSuffix, StringComparison.Ordinal), $"Unexpected '{forbidSuffix}' in '{full}'");
    }

    static void Click(MainWindow main, string name)
    {
        var btn = Find<Button>(main, name);
        btn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    static T Find<T>(MainWindow main, string name) where T : class =>
        main.FindName(name) as T ?? throw new Exception("Missing control " + name);
    static object? Invoke(MainWindow main, string name, params object?[] args)
    {
        var methods = typeof(MainWindow).GetMethods(Private).Where(m => m.Name == name && m.GetParameters().Length == args.Length).ToArray();
        if (methods.Length != 1) throw new Exception($"Expected 1 overload for {name}({args.Length}), found {methods.Length}");
        return methods[0].Invoke(main, args);
    }
    static T Field<T>(MainWindow main, string name) => (T)typeof(MainWindow).GetField(name, Private)!.GetValue(main)!;
    static void Set(MainWindow main, string name, object value) =>
        (typeof(MainWindow).GetField(name, Private) ?? throw new Exception("Missing field " + name)).SetValue(main, value);
    static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }

    static void Wait(Task task)
    {
        var watch = Stopwatch.StartNew();
        while (!task.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(5)) Pump(10);
        Require(task.IsCompleted, "Isolated async step did not finish");
        task.GetAwaiter().GetResult();
    }

    static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
