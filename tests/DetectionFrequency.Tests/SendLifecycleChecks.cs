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
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CodexContinue;

static class SendLifecycleChecks
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;
    static readonly CodexService.SendResult Sent = new(CodexService.SendOutcome.Sent, "accepted");

    public static void Once() => WithWindow(main =>
    {
        var quotaToggle = Find<CheckBox>(main, "ChkQuotaContinue");
        var multiToggle = Find<CheckBox>(main, "ChkMultiPrompt");
        Require(quotaToggle.IsChecked == true && multiToggle.IsChecked == false, "Default strategy must enable quota resume only");
        var settings = Field<AppSettings>(main, "_settings");
        var messages = new List<string>();
        Set(main, "_readTurnSnapshot", (Func<string?, CodexService.ThreadTurnSnapshot>)(_ =>
            new(CodexService.ThreadLifecycleState.UsageLimitExceeded, "t-1", "usage_limit_exceeded", DateTime.Now)));
        Set(main, "_sendQueued", (Func<string, string?, Task<CodexService.SendResult>>)((msg, _) =>
        { messages.Add(msg); return Task.FromResult(Sent); }));

        Prepare(main);
        Invoke(main, "Arm");
        var exhausted = new QuotaSnapshot(QuotaState.Limited, DateTime.Now.AddMinutes(3), "limit", 100, BannerVisible: true);
        var ready = new QuotaSnapshot(QuotaState.Ready, DateTime.Now.AddHours(5), "ready", 20);
        Require(!Observe(main, exhausted), "Exhausted quota fired early");
        Require(Observe(main, ready), "Recovery did not fire");
        Wait((Task)Invoke(main, "FireAsync")!);

        Require(messages.Count == 1 && messages[0] == CodexService.BuiltInContinuePrompt(),
            "Quota resume did not send the exact built-in continuation prompt");
        Require(Field<bool>(main, "_armed"), "Quota-resume-only should remain armed watching the resumed task until completion");
        Invoke(main, "Disarm", "stopped");
        Require(!Field<bool>(main, "_armed") && !Field<bool>(main, "_sending"), "Stop did not disarm cleanly");
        Require(Equals(Find<Button>(main, "BtnRun").Content, Loc.T("cmd.run")), "Stop face was not restored");
        Require(quotaToggle.IsEnabled && multiToggle.IsEnabled, "Stop did not unlock strategy switches");
        Require(Field<DispatcherTimer>(main, "_scanTimer").Interval == settings.GetScanInterval(false), "Stop kept running cadence");
    });

    public static void Cycles() => WithWindow(main =>
    {
        Prepare(main);
        int sent = 0;
        var currentState = CodexService.ThreadLifecycleState.UsageLimitExceeded;
        int turnCounter = 0;
        Set(main, "_readTurnSnapshot", (Func<string?, CodexService.ThreadTurnSnapshot>)(_ =>
            new(currentState, $"turn-{turnCounter}", currentState == CodexService.ThreadLifecycleState.UsageLimitExceeded ? "usage_limit_exceeded" : null, DateTime.Now)));
        Set(main, "_sendQueued", (Func<string, string?, Task<CodexService.SendResult>>)((message, thread) =>
        {
            Require(thread == "lifecycle-thread" && message == CodexService.BuiltInContinuePrompt(),
                "A cycle lost its selected chat or built-in continuation prompt");
            sent++;
            turnCounter++;
            return Task.FromResult(Sent);
        }));
        Invoke(main, "Arm");
        var now = DateTime.Now;
        var exhausted = new QuotaSnapshot(QuotaState.Limited, now.AddMinutes(3), "limit", 100, BannerVisible: true);
        var ready = new QuotaSnapshot(QuotaState.Ready, now.AddHours(5), "ready", 20);
        Require(!Observe(main, exhausted), "An unexpired exhausted quota triggered a send");
        Require(!Observe(main, QuotaSnapshot.Unknown("offline")), "Losing connection was treated as quota recovery");
        Require(Observe(main, ready), "The first recovery did not trigger");
        Wait((Task)Invoke(main, "FireAsync")!);
        Require(sent == 1 && Field<bool>(main, "_armed") && !Field<bool>(main, "_sending"),
            "Long task stopped after the first resume");
        Require(Field<DispatcherTimer>(main, "_scanTimer").Interval == Field<AppSettings>(main, "_settings").GetScanInterval(true),
            "Cycle resume restored the idle cadence");
        for (int i = 0; i < 5; i++) Require(!Observe(main, ready), "Healthy polling repeated the resume command");

        // Second cycle exhaustion -> recovery
        currentState = CodexService.ThreadLifecycleState.Running;
        main.TaskList[0].DispatchedWaitingForNewTurn = false;
        main.TaskList[0].LiveStatus = TaskLiveStatus.Running;
        currentState = CodexService.ThreadLifecycleState.UsageLimitExceeded;
        main.TaskList[0].WaitingForContinueAfterLimit = true;
        Require(!Observe(main, exhausted with { ResetAt = now.AddHours(8) }), "The next exhaustion sent before recovery");
        Require(Observe(main, ready with { ResetAt = now.AddHours(13) }), "A second quota cycle never rearmed");
        Wait((Task)Invoke(main, "FireAsync")!);
        Require(sent == 2 && Field<bool>(main, "_armed"), "The second cycle did not dispatch resume");
    });

    public static void DeliveryAndStop() => WithWindow(main =>
    {
        int fallbackCalls = 0;
        Set(main, "_sendFallback", (Func<string, Task<CodexService.SendResult>>)(_ =>
        { fallbackCalls++; return Task.FromResult(Sent); }));
        Set(main, "_readTurnSnapshot", (Func<string?, CodexService.ThreadTurnSnapshot>)(_ =>
            new(CodexService.ThreadLifecycleState.UsageLimitExceeded, "t-d1", "usage_limit_exceeded", DateTime.Now)));
        Set(main, "_sendQueued", (Func<string, string?, Task<CodexService.SendResult>>)((_, _) =>
            Task.FromResult(new CodexService.SendResult(CodexService.SendOutcome.Unknown, "timeout"))));
        Prepare(main);
        Invoke(main, "Arm");
        Wait((Task)Invoke(main, "FireAsync")!);
        Require(!Field<bool>(main, "_armed") && fallbackCalls == 0, "An uncertain delivery stayed armed or fell back to keyboard input");

        Set(main, "_sendQueued", (Func<string, string?, Task<CodexService.SendResult>>)((_, _) =>
            Task.FromException<CodexService.SendResult>(new IOException("connection lost during submission"))));
        Prepare(main);
        Invoke(main, "Arm");
        Wait((Task)Invoke(main, "FireAsync")!);
        Require(!Field<bool>(main, "_armed") && fallbackCalls == 0, "A transport interruption stayed armed");

        Set(main, "_sendQueued", (Func<string, string?, Task<CodexService.SendResult>>)((_, _) =>
            Task.FromResult(new CodexService.SendResult(CodexService.SendOutcome.Failed, "not queued"))));
        Prepare(main);
        Invoke(main, "Arm");
        for (int attempt = 0; attempt < 5; attempt++)
        {
            Set(main, "_firedThisCycle", false);
            main.TaskList[0].RetryAfter = DateTime.MinValue;
            Wait((Task)Invoke(main, "FireAsync")!);
        }
        Require(!Field<bool>(main, "_armed") && fallbackCalls == 0, "Failed queue sends fell back to keyboard input or exceeded 5 retries");

        var pending = new TaskCompletionSource<CodexService.SendResult>();
        Set(main, "_sendQueued", (Func<string, string?, Task<CodexService.SendResult>>)((_, _) => pending.Task));
        Prepare(main);
        Invoke(main, "Arm");
        var oldSend = (Task)Invoke(main, "FireAsync")!;
        Invoke(main, "Disarm", "");
        Find<CheckBox>(main, "ChkMultiPrompt").IsChecked = true;
        Find<TextBox>(main, "BoxPrompt").Text = "New queued task";
        Invoke(main, "Arm");
        pending.SetResult(Sent);
        Wait(oldSend);
        Require(Field<bool>(main, "_armed") && Find<TextBox>(main, "BoxPrompt").Text == "New queued task",
            "A stopped send completed against a newer run");
        Require(!Field<bool>(main, "_sending"), "An old completion left the new run busy");
    });

    public static void QueueProcess()
    {
        foreach (string mode in new[] { "accepted", "failed", "timeout" })
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
            start.ArgumentList.Add("--queue-process-probe");
            start.ArgumentList.Add(mode);
            using var process = Process.Start(start)!;
            try
            {
                var watch = Stopwatch.StartNew();
                var method = typeof(CodexService).GetMethod("WaitForQueueExitAsync", Private)
                    ?? throw new Exception("Queue process timeout cannot bound stream reads");
                var task = (Task<CodexService.SendResult>)method.Invoke(null, new object[] { process, TimeSpan.FromSeconds(2) })!;
                Require(task.Wait(TimeSpan.FromSeconds(5)), "Queue output reads bypassed the process timeout");
                var expected = mode == "accepted" ? CodexService.SendOutcome.Sent : mode == "failed" ? CodexService.SendOutcome.Failed : CodexService.SendOutcome.Unknown;
                Require(task.Result.Outcome == expected, "Queue completion outcome was misclassified: " + mode);
                Require(watch.Elapsed < TimeSpan.FromSeconds(5), "The bounded queue process did not return promptly");
            }
            finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(3000); } }
        }
    }

    public static int Probe(string mode)
    {
        Console.Error.Write(new string('x', 100_000));
        Console.Out.Write("queued");
        Console.Out.Flush();
        if (mode == "timeout") Thread.Sleep(20_000);
        return mode == "failed" ? 1 : 0;
    }

    public static void Surface() => WithWindow(main =>
    {
        var originalTheme = ThemeManager.Mode;
        var originalLanguage = Loc.Current;
        var root = (Grid)main.Content;
        Find<Grid>(main, "SplashPage").Visibility = Visibility.Collapsed;
        main.Content = null;
        var host = new Window { Width = 1120, Height = 730, WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.CanMinimize, ShowActivated = false, UseLayoutRounding = true, Content = root };
        try
        {
            host.Show();
            Prepare(main);
            var picker = Find<ComboBox>(main, "ConvoPick");
            var strat = Find<FrameworkElement>(main, "StrategyGrid");
            var quotaOnly = Find<FrameworkElement>(main, "QuotaOnlyPanel");
            var queuePanel = Find<FrameworkElement>(main, "PromptQueuePanel");
            var multiToggle = Find<CheckBox>(main, "ChkMultiPrompt");

            foreach (var theme in new[] { CodexContinue.ThemeMode.Light, CodexContinue.ThemeMode.Dark })
            foreach (var language in new[] { Loc.Lang.Zh, Loc.Lang.En })
            {
                ThemeManager.SetMode(theme, Application.Current);
                Loc.Set(language);
                Invoke(main, "ApplyLoc");
                multiToggle.IsChecked = false;
                Pump(250);
                Require(quotaOnly.Visibility == Visibility.Visible && queuePanel.Visibility == Visibility.Collapsed,
                    "Quota-only sheet did not render by default");
                Require(strat.TranslatePoint(new Point(), root).Y >= picker.TranslatePoint(new Point(0, picker.ActualHeight), root).Y + 6,
                    "Strategy tiles overlapped the conversation picker");
                multiToggle.IsChecked = true;
                Pump(260);
                Require(queuePanel.Visibility == Visibility.Visible && queuePanel.TranslatePoint(new Point(0, queuePanel.ActualHeight), root).Y + 6 <= Find<Button>(main, "BtnRun").TranslatePoint(new Point(), root).Y,
                    "Prompt queue panel overlapped the action buttons");
            }
        }
        finally
        {
            host.Content = null;
            host.Close();
            main.Content = root;
            Loc.Set(originalLanguage);
            ThemeManager.SetMode(originalTheme, Application.Current);
        }
    });

    static bool Observe(MainWindow main, QuotaSnapshot snapshot)
    {
        Set(main, "_snap", snapshot);
        return (bool)Invoke(main, "ShouldSendOnRecovery", snapshot)!;
    }
    static void Prepare(MainWindow main)
    {
        var thread = new CodexService.RunningThread("lifecycle-thread", "Lifecycle check", false);
        Set(main, "_threads", new List<CodexService.RunningThread> { thread });
        Invoke(main, "RefreshTargetThread");
        Find<ComboBox>(main, "ConvoPick").SelectedIndex = 0;
        Find<CheckBox>(main, "ChkQuotaContinue").IsChecked = true;
        Find<CheckBox>(main, "ChkMultiPrompt").IsChecked = false;
        Set(main, "_snap", new QuotaSnapshot(QuotaState.Ready, DateTime.Now.AddHours(5), "test", 20));
    }
    static void WithWindow(Action<MainWindow> check)
    {
        var prevSync = SynchronizationContext.Current;
        var overrideProp = typeof(AppSettings).GetProperty("FilePathOverride", BindingFlags.Static | BindingFlags.NonPublic)!;
        string? prevSettings = (string?)overrideProp.GetValue(null);
        string isolated = Path.Combine(Path.GetTempPath(), $"codex-continue-sl-{Guid.NewGuid():N}.json");
        overrideProp.SetValue(null, isolated);
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var main = new MainWindow();
        Invoke(main, "ApplyLoc");
        try { check(main); }
        finally
        {
            Field<DispatcherTimer>(main, "_scanTimer").Stop();
            Field<DispatcherTimer>(main, "_taskMonitorTimer").Stop();
            Set(main, "_forceClose", true);
            main.Close();
            SynchronizationContext.SetSynchronizationContext(prevSync);
            overrideProp.SetValue(null, prevSettings);
            if (File.Exists(isolated)) try { File.Delete(isolated); } catch { }
        }
    }
    static T Find<T>(MainWindow main, string name) where T : class => main.FindName(name) as T ?? throw new Exception("Missing control " + name);
    static object? Invoke(MainWindow main, string name, params object[] args) => (typeof(MainWindow).GetMethod(name, Private)
        ?? throw new Exception("Missing send lifecycle method " + name)).Invoke(main, args);
    static T Field<T>(MainWindow main, string name) => (T)typeof(MainWindow).GetField(name, Private)!.GetValue(main)!;
    static void Set(MainWindow main, string name, object value) => (typeof(MainWindow).GetField(name, Private)
        ?? throw new Exception("Missing isolated transport " + name)).SetValue(main, value);
    static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
    static void Wait(Task task)
    {
        var watch = Stopwatch.StartNew();
        while (!task.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(3)) Pump(10);
        Require(task.IsCompleted, "Isolated send did not finish");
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
