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
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CodexContinue;

static class MultiTaskChecks
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    static readonly CodexService.SendResult Sent = new(CodexService.SendOutcome.Sent, "accepted");

    public static void SlotsAndPromptQueue() => WithIsolatedWindow(main =>
    {
        var threads = new List<CodexService.RunningThread>
        {
            new("thread-1", "示例项目对话一", true, true),
            new("thread-2", "Codex-Continue_Windows", false, true),
            new("thread-3", "示例项目对话三", false, false),
            new("thread-4", "示例项目对话四", false, false),
        };
        Set(main, "_threads", threads);
        Invoke(main, "RefreshTargetThread");

        var combo = Find<ComboBox>(main, "ConvoPick");
        var prompt = Find<TextBox>(main, "BoxPrompt");
        var quotaToggle = Find<CheckBox>(main, "ChkQuotaContinue");
        var multiToggle = Find<CheckBox>(main, "ChkMultiPrompt");
        var addSlotBtn = Find<Button>(main, "BtnAddTask");
        var addPromptBtn = Find<Button>(main, "BtnAddPrompt");
        var runBtn = Find<Button>(main, "BtnRun");

        Require(main.TaskList.Count == 1 && addSlotBtn.IsEnabled, "Initial task list must start with 1 slot");

        // Slot 1: pick thread-1, enable MultiPrompt, configure 3 queued prompts with independent attachments
        combo.SelectedIndex = 0; // thread-1
        Require(main.TaskList[0].ThreadId == "thread-1" && runBtn.IsEnabled, "Slot 1 did not bind thread-1");
        multiToggle.IsChecked = true;
        Require(main.TaskList[0].PromptQueue.Count == 1 && !runBtn.IsEnabled, "Empty step 1 should keep Run disabled");
        prompt.Text = "Version 1.1";
        Field<List<string>>(main, "_attachments").Add("v11.md");
        Require(runBtn.IsEnabled, "Filled step 1 should enable Run");

        Invoke(main, "AddPromptStep");
        Require(main.TaskList[0].PromptQueue.Count == 2, "Failed to add prompt step 2");
        prompt.Text = "Version 1.2";
        Field<List<string>>(main, "_attachments").Add("v12.md");

        Invoke(main, "AddPromptStep");
        Require(main.TaskList[0].PromptQueue.Count == 3 && !addPromptBtn.IsEnabled, "Step limit of 3 was not enforced");
        Invoke(main, "AddPromptStep");
        Require(main.TaskList[0].PromptQueue.Count == 3, "Bypassed MaxPromptItems = 3");
        prompt.Text = "Version 1.3";

        // Move step 3 left twice -> becomes index 0 ("Version 1.3", "Version 1.1", "Version 1.2"), then restore
        Invoke(main, "MovePromptStep", -1);
        Invoke(main, "MovePromptStep", -1);
        Require(main.TaskList[0].PromptQueue.Select(p => p.Text).SequenceEqual(new[] { "Version 1.3", "Version 1.1", "Version 1.2" }),
            "Moving prompt steps did not update queue order");
        Invoke(main, "MovePromptStep", 1);
        Invoke(main, "MovePromptStep", 1);
        Require(main.TaskList[0].PromptQueue.Select(p => p.Text).SequenceEqual(new[] { "Version 1.1", "Version 1.2", "Version 1.3" }),
            "Moving prompt step back did not restore order");

        // Switch back to step 0 and verify independent prompt & attachment survived
        Invoke(main, "SwitchActivePrompt", 0, false);
        Require(prompt.Text == "Version 1.1" && Field<List<string>>(main, "_attachments").SequenceEqual(new[] { "v11.md" }),
            "Step 1 lost its prompt or attachments");
        Invoke(main, "SwitchActivePrompt", 1, false);
        Require(prompt.Text == "Version 1.2" && Field<List<string>>(main, "_attachments").SequenceEqual(new[] { "v12.md" }),
            "Step 2 leaked or lost attachments");

        // Completed progress survives Stop-Edit-Resume, and editing a completed step resets it to Pending
        main.TaskList[0].PromptQueue[0].State = PromptItemState.Completed;
        main.TaskList[0].ResetRuntime(preserveCompletedSteps: true);
        Require(main.TaskList[0].PromptQueue[0].State == PromptItemState.Completed && main.TaskList[0].NextPendingIndex == 1,
            "ResetRuntime erased completed queue progress instead of preserving it across pause/resume");
        Invoke(main, "SwitchActivePrompt", 0, false);
        prompt.Text = "Version 1.1 edited";
        Require(main.TaskList[0].PromptQueue[0].State == PromptItemState.Pending && main.TaskList[0].NextPendingIndex == 0,
            "Editing a completed prompt step while stopped did not re-arm it as Pending");

        // Slot 2 & 3 + duplicate thread exclusion
        Invoke(main, "AddTaskSlot");
        var slot2Options = ((IEnumerable<CodexService.RunningThread>)combo.ItemsSource).ToList();
        Require(!slot2Options.Any(t => t.Id == "thread-1"), "Slot 2 still offers thread-1");
        combo.SelectedIndex = 0; // thread-2
        Require(quotaToggle.IsChecked == true && multiToggle.IsChecked == false, "New slot did not start with Scenario 1 defaults");

        Invoke(main, "AddTaskSlot");
        Require(main.TaskList.Count == 3 && !addSlotBtn.IsEnabled, "MaxTasks = 3 was not enforced");
        combo.SelectedIndex = 0; // thread-3
        Require(runBtn.IsEnabled, "All 3 slots complete did not enable Run");

        // Deferred refresh while dropdown is open (in a shown host window)
        var dropHost = new Window { Width = 960, Height = 680, ShowActivated = false, WindowStyle = WindowStyle.None };
        var root = (Grid)main.Content;
        main.Content = null;
        dropHost.Content = root;
        try
        {
            dropHost.Show();
            Pump(50);
            combo.IsDropDownOpen = true;
            Pump(50);
            Set(main, "_threads", new List<CodexService.RunningThread> { threads[3], threads[0], threads[1], threads[2] });
            Invoke(main, "RefreshTargetThread");
            Require(Field<bool>(main, "_pendingThreadRefresh") && combo.IsDropDownOpen, "Refresh while dropdown open ignored deferral");
            combo.IsDropDownOpen = false;
            Pump(260);
            Require(!Field<bool>(main, "_pendingThreadRefresh"), "Closing dropdown did not flush deferred refresh");
        }
        finally
        {
            combo.IsDropDownOpen = false;
            dropHost.Content = null;
            dropHost.Close();
            main.Content = root;
        }

        // Legacy Beta 1.1 settings migration
        var legacy = JsonSerializer.Deserialize<ContinueTask>("{\"ThreadId\":\"old-1\",\"ThreadName\":\"Legacy\",\"Prompt\":\"Finish tests\",\"Attachments\":[\"a.txt\"],\"LoopSend\":true}")!;
        legacy.Normalize();
        Require(legacy.QuotaContinueEnabled && legacy.MultiPromptEnabled && legacy.PromptQueue.Count == 1 &&
            legacy.PromptQueue[0].Text == "Finish tests" && legacy.PromptQueue[0].Attachments.SequenceEqual(new[] { "a.txt" }),
            "Legacy Beta 1.1 settings migration lost custom prompt or attachments");
    });

    public static void Scenario1QuotaContinueOnly() => WithIsolatedWindow(main =>
    {
        var threads = new List<CodexService.RunningThread>
        {
            new("t-long-a", "Long Task A", false, true),
            new("t-long-b", "Long Task B", true, true),
        };
        Set(main, "_threads", threads);
        Invoke(main, "RefreshTargetThread");

        var combo = Find<ComboBox>(main, "ConvoPick");
        combo.SelectedIndex = 0; // t-long-a (default: QuotaContinueEnabled=true, MultiPromptEnabled=false)
        Invoke(main, "AddTaskSlot");
        combo.SelectedIndex = 0; // t-long-b

        DateTime fakeNow = new(2026, 12, 7, 18, 0, 0);
        Set(main, "_clock", (Func<DateTime>)(() => fakeNow));
        Set(main, "_completionDebounce", TimeSpan.FromSeconds(3));

        var snapshots = new Dictionary<string, CodexService.ThreadTurnSnapshot>
        {
            ["t-long-a"] = new(CodexService.ThreadLifecycleState.UsageLimitExceeded, "a-1", "usage_limit_exceeded", fakeNow),
            ["t-long-b"] = new(CodexService.ThreadLifecycleState.Running, "b-1", null, fakeNow),
        };
        Set(main, "_readTurnSnapshot", (Func<string?, CodexService.ThreadTurnSnapshot>)(id => snapshots[id!]));

        var deliveries = new List<(string tid, string msg)>();
        Set(main, "_sendQueued", (Func<string, string?, Task<CodexService.SendResult>>)((msg, tid) =>
        {
            deliveries.Add((tid!, msg));
            return Task.FromResult(Sent);
        }));

        var exhausted = new QuotaSnapshot(QuotaState.Limited, fakeNow.AddMinutes(30), "limit", 100, BannerVisible: true);
        var ready = new QuotaSnapshot(QuotaState.Ready, fakeNow.AddHours(5), "ready", 20);
        Set(main, "_snap", exhausted);
        Invoke(main, "Arm");

        // Recovery Cycle 1: ONLY t-long-a is waiting on limit! t-long-b is still running cleanly.
        Require(Observe(main, ready), "Cycle 1 recovery did not trigger");
        Wait((Task)Invoke(main, "FireAsync")!);
        Require(deliveries.Count == 1 && deliveries[0].tid == "t-long-a" && deliveries[0].msg == CodexService.BuiltInContinuePrompt(),
            "Cycle 1 should resume only the limit-interrupted chat with the built-in continue prompt");

        // t-long-a starts running resumed turn a-2
        snapshots["t-long-a"] = new(CodexService.ThreadLifecycleState.Running, "a-2", null, fakeNow);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        Require(!main.TaskList[0].DispatchedWaitingForNewTurn && main.TaskList[0].LiveStatus == TaskLiveStatus.Running,
            "t-long-a did not clear post-dispatch handshake on task_started");

        // Cycle 2: both chats hit usage_limit_exceeded
        deliveries.Clear();
        fakeNow = fakeNow.AddMinutes(10);
        snapshots["t-long-a"] = new(CodexService.ThreadLifecycleState.UsageLimitExceeded, "a-2", "usage_limit_exceeded", fakeNow);
        snapshots["t-long-b"] = new(CodexService.ThreadLifecycleState.UsageLimitExceeded, "b-1", "usage_limit_exceeded", fakeNow);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        Require(!Observe(main, exhausted with { ResetAt = fakeNow.AddHours(4) }), "Cycle 2 exhaustion fired prematurely");
        Require(Observe(main, ready with { ResetAt = fakeNow.AddHours(9) }), "Cycle 2 recovery did not trigger");
        Wait((Task)Invoke(main, "FireAsync")!);
        Require(deliveries.Count == 2 && deliveries.All(d => d.msg == CodexService.BuiltInContinuePrompt()),
            "Cycle 2 recovery did not concurrently resume both interrupted long tasks");

        // t-long-a aborted once -> must NOT complete; then both emit Completed and settle after debounce
        snapshots["t-long-a"] = new(CodexService.ThreadLifecycleState.Aborted, "a-3", "interrupted", fakeNow);
        snapshots["t-long-b"] = new(CodexService.ThreadLifecycleState.Running, "b-2", null, fakeNow);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        Require(Field<bool>(main, "_armed") && main.TaskList[0].LiveStatus == TaskLiveStatus.Aborted && !main.TaskList[0].Completed,
            "Aborted event falsely completed Scenario 1");

        snapshots["t-long-a"] = new(CodexService.ThreadLifecycleState.Completed, "a-4", null, fakeNow);
        snapshots["t-long-b"] = new(CodexService.ThreadLifecycleState.Completed, "b-2", null, fakeNow);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!); // t0 starts 3s debounce
        Require(Field<bool>(main, "_armed"), "Completed before 3s debounce elapsed");
        fakeNow = fakeNow.AddSeconds(4);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        Require(!Field<bool>(main, "_armed") && main.TaskList.All(t => t.Completed),
            "Completed long tasks did not automatically disarm after debounce");
    });

    public static void Scenario2MidTaskLimitAndEdgeCase() => WithIsolatedWindow(main =>
    {
        var threads = new List<CodexService.RunningThread>
        {
            new("t-mid", "Project Mid-Limit", true, true),
            new("t-edge", "Project Edge-Limit", true, true),
        };
        Set(main, "_threads", threads);
        Invoke(main, "RefreshTargetThread");

        var combo = Find<ComboBox>(main, "ConvoPick");
        var prompt = Find<TextBox>(main, "BoxPrompt");
        var multiToggle = Find<CheckBox>(main, "ChkMultiPrompt");

        // Slot 0: Version 1.0 running -> Step A -> Step B (QuotaContinue + MultiPrompt)
        combo.SelectedIndex = 0; // t-mid
        multiToggle.IsChecked = true;
        prompt.Text = "Version 1.1 task";
        Invoke(main, "AddPromptStep");
        prompt.Text = "Version 1.2 final";

        // Slot 1: Version 1.0 finishes right at exhaustion -> Edge Next Prompt
        Invoke(main, "AddTaskSlot");
        combo.SelectedIndex = 0; // t-edge
        multiToggle.IsChecked = true;
        prompt.Text = "Edge Next Prompt";

        DateTime fakeNow = new(2026, 12, 7, 19, 0, 0);
        Set(main, "_clock", (Func<DateTime>)(() => fakeNow));
        Set(main, "_completionDebounce", TimeSpan.FromSeconds(3));

        var snapshots = new Dictionary<string, CodexService.ThreadTurnSnapshot>
        {
            ["t-mid"] = new(CodexService.ThreadLifecycleState.Running, "m-v10", null, fakeNow),
            ["t-edge"] = new(CodexService.ThreadLifecycleState.Running, "e-v10", null, fakeNow),
        };
        Set(main, "_readTurnSnapshot", (Func<string?, CodexService.ThreadTurnSnapshot>)(id => snapshots[id!]));

        var deliveries = new List<(string tid, string msg)>();
        Set(main, "_sendQueued", (Func<string, string?, Task<CodexService.SendResult>>)((msg, tid) =>
        {
            deliveries.Add((tid!, msg));
            return Task.FromResult(Sent);
        }));

        var ready = new QuotaSnapshot(QuotaState.Ready, fakeNow.AddHours(5), "ready", 30);
        var exhausted = new QuotaSnapshot(QuotaState.Limited, fakeNow.AddMinutes(20), "limit", 100, BannerVisible: true);
        Set(main, "_snap", ready);
        Invoke(main, "Arm");

        // Moment 1: t-mid hits usage limit mid-task; t-edge completes right as quota is exhausted!
        Set(main, "_snap", exhausted);
        snapshots["t-mid"] = new(CodexService.ThreadLifecycleState.UsageLimitExceeded, "m-v10", "usage_limit_exceeded", fakeNow);
        snapshots["t-edge"] = new(CodexService.ThreadLifecycleState.Completed, "e-v10", null, fakeNow);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        fakeNow = fakeNow.AddSeconds(4);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        Require(deliveries.Count == 0, "Dispatched while quota was exhausted!");
        Require(main.TaskList[0].WaitingForContinueAfterLimit && !main.TaskList[0].WaitingForNextPromptAfterLimit,
            "Mid-task limit must mark WaitingForContinueAfterLimit");
        Require(main.TaskList[1].WaitingForNextPromptAfterLimit && !main.TaskList[1].WaitingForContinueAfterLimit,
            "Completed-at-limit edge case must mark WaitingForNextPromptAfterLimit");

        // Quota recovers! t-mid gets BuiltInContinue, t-edge gets "Edge Next Prompt" directly!
        Require(Observe(main, ready with { ResetAt = fakeNow.AddHours(6) }), "Recovery did not trigger");
        Wait((Task)Invoke(main, "FireAsync")!);
        Require(deliveries.Any(d => d.tid == "t-mid" && d.msg == CodexService.BuiltInContinuePrompt()),
            "Mid-task limit did not resume unfinished work before queuing next step");
        Require(deliveries.Any(d => d.tid == "t-edge" && d.msg == "Edge Next Prompt"),
            "Completed-at-limit edge case sent an unnecessary Continue prompt instead of next prompt directly");

        // t-mid resumes m-v10-res and completes it -> now dispatches Step 1 ("Version 1.1 task")!
        deliveries.Clear();
        snapshots["t-mid"] = new(CodexService.ThreadLifecycleState.Running, "m-v10-res", null, fakeNow);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        snapshots["t-mid"] = new(CodexService.ThreadLifecycleState.Completed, "m-v10-res", null, fakeNow);
        snapshots["t-edge"] = new(CodexService.ThreadLifecycleState.Running, "e-next", null, fakeNow);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        fakeNow = fakeNow.AddSeconds(4);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        Require(deliveries.Count == 1 && deliveries[0].tid == "t-mid" && deliveries[0].msg == "Version 1.1 task",
            "After resumed turn completed, t-mid did not dispatch Step 1");

        // t-mid Step 1 completes -> dispatches final Step 2 ("Version 1.2 final")
        deliveries.Clear();
        snapshots["t-mid"] = new(CodexService.ThreadLifecycleState.Running, "m-s1", null, fakeNow);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        snapshots["t-mid"] = new(CodexService.ThreadLifecycleState.Completed, "m-s1", null, fakeNow);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        fakeNow = fakeNow.AddSeconds(4);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        Require(deliveries.Count == 1 && deliveries[0].msg == "Version 1.2 final", "Step 2 was not dispatched");
        Require(!main.TaskList[0].Completed && Field<bool>(main, "_armed"),
            "With QuotaContinueEnabled on, final step marked done prematurely before executing");

        // Final step hits limit -> resumed -> completes -> slot completes!
        deliveries.Clear();
        fakeNow = fakeNow.AddMinutes(5);
        snapshots["t-mid"] = new(CodexService.ThreadLifecycleState.UsageLimitExceeded, "m-s2", "usage_limit_exceeded", fakeNow);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        Require(!Observe(main, exhausted with { ResetAt = fakeNow.AddHours(8) }), "Cycle 2 exhaustion triggered send early");
        Require(Observe(main, ready with { ResetAt = fakeNow.AddHours(13) }), "Cycle 2 recovery missed final step limit");
        Wait((Task)Invoke(main, "FireAsync")!);
        Require(deliveries.Count == 1 && deliveries[0].msg == CodexService.BuiltInContinuePrompt(),
            "Final guarded step was not resumed on quota recovery");

        snapshots["t-mid"] = new(CodexService.ThreadLifecycleState.Completed, "m-s2-res", null, fakeNow);
        snapshots["t-edge"] = new(CodexService.ThreadLifecycleState.Completed, "e-next", null, fakeNow);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        fakeNow = fakeNow.AddSeconds(4);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        Require(!Field<bool>(main, "_armed") && main.TaskList.All(t => t.Completed),
            "Both multi-prompt guarded slots did not finish cleanly after final step completions");
    });

    public static void Scenario3SmoothRelayAndIdleDialog() => WithIsolatedWindow(main =>
    {
        var threads = new List<CodexService.RunningThread> { new("t-idle", "Idle Project", false, true) };
        Set(main, "_threads", threads);
        Invoke(main, "RefreshTargetThread");

        var combo = Find<ComboBox>(main, "ConvoPick");
        var prompt = Find<TextBox>(main, "BoxPrompt");
        var quotaToggle = Find<CheckBox>(main, "ChkQuotaContinue");
        var multiToggle = Find<CheckBox>(main, "ChkMultiPrompt");

        combo.SelectedIndex = 0;
        quotaToggle.IsChecked = false; // Queue-only!
        multiToggle.IsChecked = true;
        prompt.Text = "Prompt 1";
        Field<List<string>>(main, "_attachments").Add("p1.md");
        Invoke(main, "AddPromptStep");
        prompt.Text = "Prompt 2";
        Invoke(main, "AddPromptStep");
        prompt.Text = "Prompt 3";

        DateTime fakeNow = new(2026, 12, 7, 20, 0, 0);
        Set(main, "_clock", (Func<DateTime>)(() => fakeNow));
        Set(main, "_completionDebounce", TimeSpan.FromSeconds(3));
        Set(main, "_readTurnSnapshot", (Func<string?, CodexService.ThreadTurnSnapshot>)(_ =>
            new(CodexService.ThreadLifecycleState.Completed, "idle-prev", null, fakeNow)));

        var deliveries = new List<string>();
        Set(main, "_sendQueued", (Func<string, string?, Task<CodexService.SendResult>>)((msg, _) =>
        {
            deliveries.Add(msg);
            return Task.FromResult(Sent);
        }));
        Set(main, "_snap", new QuotaSnapshot(QuotaState.Ready, fakeNow.AddHours(5), "ready", 10));

        // 1. Clicking Run on idle chat must open HintDialog and Cancel keeps disarmed!
        Invoke(main, "StartWithIdleCheck");
        var dialog = Find<Grid>(main, "HintDialog");
        Require(dialog.Visibility == Visibility.Visible && Find<TextBlock>(main, "HintBody").Text.Contains("Idle Project"),
            "Idle confirmation dialog did not appear with conversation name");
        Invoke(main, "HintCancel_Click", main, new RoutedEventArgs());
        Require(!Field<bool>(main, "_armed") && deliveries.Count == 0, "Cancelling idle dialog still started or sent");

        // 2. Confirm sends Prompt 1 immediately!
        Invoke(main, "StartWithIdleCheck");
        Invoke(main, "HintOk_Click", main, new RoutedEventArgs());
        Pump(40);
        Require(Field<bool>(main, "_armed") && deliveries.Count == 1 && deliveries[0].Contains("Prompt 1") && deliveries[0].Contains("p1.md"),
            "Confirming idle dialog did not dispatch Prompt 1 with its attachment immediately");

        // Step 1 finishes -> Step 2 dispatches cleanly
        Set(main, "_readTurnSnapshot", (Func<string?, CodexService.ThreadTurnSnapshot>)(_ =>
            new(CodexService.ThreadLifecycleState.Completed, "turn-step1", null, fakeNow)));
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        fakeNow = fakeNow.AddSeconds(4);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        Require(deliveries.Count == 2 && deliveries[1] == "Prompt 2", "Step 2 did not chain cleanly after Step 1 completed");

        // Step 2 finishes -> Step 3 dispatches AND completes immediately since QuotaContinueEnabled == false!
        Set(main, "_readTurnSnapshot", (Func<string?, CodexService.ThreadTurnSnapshot>)(_ =>
            new(CodexService.ThreadLifecycleState.Completed, "turn-step2", null, fakeNow)));
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        fakeNow = fakeNow.AddSeconds(4);
        Wait((Task)Invoke(main, "PollTaskLifecyclesAsync")!);
        Require(deliveries.Count == 3 && deliveries[2] == "Prompt 3" && !Field<bool>(main, "_armed") && main.TaskList[0].Completed,
            "Queue-only mode did not complete immediately after sending the final prompt");

        // Structured Run Log assertions & non-destructive filters
        var logList = Find<StackPanel>(main, "LogList");
        Require(logList.Children.Count >= 5, "Structured Run Log did not capture detailed run actions");
        Find<RadioButton>(main, "LogFilterRun").IsChecked = true;
        int runVisible = logList.Children.OfType<UIElement>().Count(c => c.Visibility == Visibility.Visible);
        Find<RadioButton>(main, "LogFilterAlert").IsChecked = true;
        int alertVisible = logList.Children.OfType<UIElement>().Count(c => c.Visibility == Visibility.Visible);
        Find<RadioButton>(main, "LogFilterAll").IsChecked = true;
        int allVisible = logList.Children.OfType<UIElement>().Count(c => c.Visibility == Visibility.Visible);
        Require(runVisible > 0 && alertVisible > 0 && runVisible < allVisible && alertVisible < allVisible,
            "Run Log category filters failed");
    });

    public static void SurfaceAndVisuals() => WithIsolatedWindow(main =>
    {
        var originalTheme = ThemeManager.Mode;
        var originalLanguage = Loc.Current;
        var root = (Grid)main.Content;
        Find<Grid>(main, "SplashPage").Visibility = Visibility.Collapsed;
        main.Content = null;
        var host = new Window
        {
            Width = 1120, Height = 730, WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.CanMinimize, ShowActivated = false, UseLayoutRounding = true, Content = root,
        };
        host.SetResourceReference(Control.BackgroundProperty, "CanvasBrush");
        try
        {
            Set(main, "_threads", new List<CodexService.RunningThread>
            {
                new("ui-1", "示例项目对话一", true, true),
                new("ui-2", "Codex-Continue_Windows", false, true),
                new("ui-3", "示例项目对话三", false, false),
            });
            Invoke(main, "RefreshTargetThread");

            var combo = Find<ComboBox>(main, "ConvoPick");
            var prompt = Find<TextBox>(main, "BoxPrompt");
            var multiToggle = Find<CheckBox>(main, "ChkMultiPrompt");

            // Slot 0: Multi-prompt 3 steps + chip + long 22-line prompt on active step 3
            combo.SelectedIndex = 0;
            multiToggle.IsChecked = true;
            prompt.Text = "Version 1.1: 实现本地 rollout 生命周期状态解析并支持多对话并发调度。";
            Field<List<string>>(main, "_attachments").Add(@"D:\Desktop\Codex-Continue\docs\spec.md");
            Invoke(main, "AddPromptStep");
            prompt.Text = "Version 1.2: 优化 Fluent UI 卡片排版、开关阻尼动效与运行日志筛选体验。";
            Invoke(main, "AddPromptStep");
            prompt.Text = string.Join("\n", Enumerable.Range(1, 22).Select(i => $"步骤 {i}: 验证桌面视口锁高、统一对话高度，以及仅在提示词框内部局部滚动。"));

            // Slot 1 & 2
            Invoke(main, "AddTaskSlot");
            combo.SelectedIndex = 0; // Quota-only
            Invoke(main, "AddTaskSlot");
            combo.SelectedIndex = 0;
            multiToggle.IsChecked = true;
            prompt.Text = "生成场景架构与模块清单说明。";

            Set(main, "_conn", Enum.Parse(typeof(MainWindow).GetNestedType("ConnState", BindingFlags.NonPublic)!, "Online"));
            Set(main, "_snap", new QuotaSnapshot(QuotaState.Ready, DateTime.Now.AddHours(3), "ui", UsedPercent: 24, WeeklyPercent: 18, ObservedAt: DateTime.Now));

            host.Show();
            // Add representative Beta 1.3.0 log entries for visual check of LogPage
            var catType = typeof(MainWindow).GetNestedType("LogCategory", BindingFlags.NonPublic)!;
            var addLog = typeof(MainWindow).GetMethods(Private).Single(m => m.Name == "WriteLog" && m.GetParameters().Length == 4);
            var addMulti = typeof(MainWindow).GetMethods(Private).Single(m => m.Name == "WriteLogMulti");
            void LogSample(string cat, string msg, string? det, params string[] hi) =>
                addLog.Invoke(main, new object?[] { Enum.Parse(catType, cat), msg, det, hi });
            void LogMulti(string[] cats, string msg, string[]? red, string[]? acc)
            {
                var arr = Array.CreateInstance(catType, cats.Length);
                for (int i = 0; i < cats.Length; i++) arr.SetValue(Enum.Parse(catType, cats[i]), i);
                addMulti.Invoke(main, new object?[] { arr, msg, null, red, acc, null });
            }
            LogMulti(new[] { "Connect", "Detect" }, "成功连接 Codex 并获取额度信息", null, null);
            LogSample("Run", "自动续跑开启，3 个对话共计 4 个提示词待发送", null);
            LogMulti(new[] { "Send" }, "已发送 Version .... 任务提示词至 示例项目对话一 对话", new[] { "Version ....", "示例项目对话一" }, null);
            LogSample("Detect", "已更新额度信息，当前剩余 76%", null, "76%");
            LogSample("Disconnect", "未连接到 Codex，未获取到额度信息。请确保 Codex 正常运行中", null);
            LogSample("Shutdown", "所有任务均已正常完成，程序自动退出", null);

            var runScroll = Find<ScrollViewer>(main, "RunScroll");
            var cmdScroll = Find<ScrollViewer>(main, "CommandBodyScroll");
            var cmdCard = Find<ContentControl>(main, "CommandCard");
            var runBtn = Find<Button>(main, "BtnRun");

            foreach (var (slot, theme, lang, w, h, view, tag) in new[]
            {
                (1, CodexContinue.ThemeMode.Light, Loc.Lang.Zh, 1120, 730, "Auto", "b12-quota-only-light-zh"),
                (0, CodexContinue.ThemeMode.Light, Loc.Lang.Zh, 1120, 730, "Auto", "b12-windowed-queue-1120"),
                (0, CodexContinue.ThemeMode.Light, Loc.Lang.Zh, 1707, 1019, "Auto", "b12-maximized-1707x1019-zh"),
                (0, CodexContinue.ThemeMode.Dark, Loc.Lang.En, 1707, 1019, "Auto", "b12-maximized-1707x1019-dark-en"),
                (0, CodexContinue.ThemeMode.Light, Loc.Lang.Zh, 960, 540, "Auto", "b12-short-960x540-zh"),
                (0, CodexContinue.ThemeMode.Light, Loc.Lang.Zh, 640, 480, "Auto", "b12-compact-light-zh-640"),
                (0, CodexContinue.ThemeMode.Light, Loc.Lang.Zh, 1120, 730, "Log", "b13-log-light-zh"),
                (0, CodexContinue.ThemeMode.Dark, Loc.Lang.En, 1120, 730, "Log", "b13-log-dark-en"),
                (0, CodexContinue.ThemeMode.Light, Loc.Lang.Zh, 1120, 730, "Settings", "b13-settings-light-zh"),
                (0, CodexContinue.ThemeMode.Dark, Loc.Lang.En, 1120, 730, "Settings", "b13-settings-dark-en"),
            })
            {
                root.Width = host.Width = w;
                root.Height = host.Height = h;
                ThemeManager.SetMode(theme, Application.Current);
                Loc.Set(lang);
                Set(main, "_armed", view == "Log");
                Invoke(main, "ApplyLoc");
                Invoke(main, "SwitchActiveTask", slot, false);
                Invoke(main, "SwitchView", Enum.Parse(typeof(MainWindow).GetNestedType("ViewMode", BindingFlags.NonPublic)!, view));
                Invoke(main, "Render");
                var settleWatch = Stopwatch.StartNew();
                while (settleWatch.Elapsed < TimeSpan.FromMilliseconds(2000))
                {
                    Pump(60);
                    string pageName = view == "Log" ? "LogPage" : view == "Settings" ? "SettingsPage" : "RunPage";
                    if (view == "Auto" || (Find<FrameworkElement>(main, pageName).Visibility == Visibility.Visible && Find<Grid>(main, "ContentHost").Opacity > 0.99))
                        break;
                }
                Pump(view == "Auto" ? 280 : 120);

                var tabAuto = Find<RadioButton>(main, "TabAuto");
                if (lang == Loc.Lang.Zh)
                    Require(Equals(tabAuto.Content, "控制面板"), $"Expected Zh TabAuto content '控制面板', got '{tabAuto.Content}'");
                else
                    Require(Equals(tabAuto.Content, "Control Panel"), $"Expected En TabAuto content 'Control Panel', got '{tabAuto.Content}'");

                if (view == "Log")
                {
                    Require(Find<FrameworkElement>(main, "LogPage").Visibility == Visibility.Visible, $"LogPage did not become visible in {tag}");
                    Require(Find<Grid>(main, "ContentHost").Opacity > 0.95, $"ContentHost did not settle after crossfade in {tag}");
                    Require(Find<StackPanel>(main, "LogList").Children.Count >= 6, $"LogList missing sample rows in {tag}");
                    Require(Find<FrameworkElement>(main, "PinnedTasksCard").Visibility == Visibility.Visible &&
                        Find<StackPanel>(main, "PinnedTasksList").Children.Count == 3,
                        $"PinnedTasksCard missing 3 upcoming rows in {tag}");
                }
                if (view == "Settings")
                {
                    Require(Find<FrameworkElement>(main, "SettingsPage").Visibility == Visibility.Visible, $"SettingsPage did not become visible in {tag}");
                    var settingsScroll = Find<ScrollViewer>(main, "SettingsScroll");
                    settingsScroll.ScrollToBottom();
                    Pump(120);
                }

                foreach (var border in Descendants(root).OfType<Border>().Where(Presented))
                    Require(!VisibleStroke(border), $"Visible solid outline on {border.Name} ({border.TemplatedParent?.GetType().Name}) in {tag}");

                if (view == "Auto")
                {
                    var header = Find<FrameworkElement>(main, "CommandHeaderGrid");
                    var tabsHost = Find<FrameworkElement>(main, "TaskTabsHost");
                    var titleCmd = Find<FrameworkElement>(main, "TitleCommand");
                    var tabsRect = tabsHost.TransformToAncestor(cmdCard).TransformBounds(new Rect(0, 0, tabsHost.ActualWidth, tabsHost.ActualHeight));
                    var titleRect = titleCmd.TransformToAncestor(cmdCard).TransformBounds(new Rect(0, 0, titleCmd.ActualWidth, titleCmd.ActualHeight));
                    Require(tabsRect.Right <= cmdCard.ActualWidth + 1 && tabsRect.Bottom <= header.ActualHeight + cmdCard.Padding.Top + 2,
                        $"Task tabs clipped at {tag}");
                    bool sideBySide = tabsRect.Left >= titleRect.Right + 4 && tabsRect.Bottom > titleRect.Top;
                    bool stacked = tabsRect.Top >= titleRect.Bottom - 1;
                    Require(sideBySide || stacked, $"Task tabs overlapped title at {tag}");

                    if (w >= 960)
                    {
                        Require(runScroll.ScrollableHeight <= 1, $"Desktop mode {tag} must not scroll the outer page ({runScroll.ScrollableHeight})");
                        double cardBottom = cmdCard.TranslatePoint(new Point(0, cmdCard.ActualHeight), root).Y;
                        Require(cardBottom >= h - 30, $"CommandCard leaves excessive bottom whitespace at {tag}: bottom={cardBottom}, h={h}");
                        double runBottom = runBtn.TranslatePoint(new Point(0, runBtn.ActualHeight), cmdCard).Y;
                        Require(runBottom <= cmdCard.ActualHeight + 1, $"Pinned Run button overflowed CommandCard at {tag}");
                    }

                    if (tag == "b12-windowed-queue-1120")
                    {
                        double hQueue = cmdCard.ActualHeight;
                        double runYQueue = runBtn.TranslatePoint(new Point(), root).Y;
                        var promptScroll = Descendants(prompt).OfType<ScrollViewer>().FirstOrDefault();
                        Require(promptScroll != null && promptScroll.ScrollableHeight > 20, "Long 22-line prompt must scroll inside BoxPrompt");
                        Require(cmdScroll.ScrollableHeight <= 1, $"1120x730 desktop view should house BoxPrompt cleanly without scrolling CommandBodyScroll ({cmdScroll.ScrollableHeight})");

                        // Verify top-bar optical edge alignment with HeroCard
                        var heroRect = new Rect(Find<ContentControl>(main, "HeroCard").TranslatePoint(new Point(), root),
                            Find<ContentControl>(main, "HeroCard").RenderSize);
                        var leftTrack = Find<FrameworkElement>(main, "RunModeTrack");
                        var rightTools = Find<FrameworkElement>(main, "ToolsTrackWrap");
                        var leftTrackX = leftTrack.TranslatePoint(new Point(), root).X;
                        var rightToolsRight = rightTools.TranslatePoint(new Point(rightTools.ActualWidth, 0), root).X;
                        Require(Math.Abs(leftTrackX - heroRect.Left) < 1 && Math.Abs(rightToolsRight - heroRect.Right) < 1,
                            $"Top bar does not align flush with HeroCard: track={leftTrackX}/{rightToolsRight} vs hero={heroRect.Left}/{heroRect.Right}");

                        // Verify strategy tile card background does NOT toggle switch (switch-only click)
                        bool beforeTileClick = multiToggle.IsChecked == true;
                        var multiTile = Find<FrameworkElement>(main, "MultiPromptTile");
                        Require(multiTile.Cursor != System.Windows.Input.Cursors.Hand, "Strategy card still uses clickable Hand cursor");
                        multiTile.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
                            System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left)
                        { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
                        Pump(80);
                        Require((multiToggle.IsChecked == true) == beforeTileClick, "Clicking strategy card background unexpectedly toggled the switch");

                        // Verify PromptRing has full gutter inside CommandBodyScroll (no ScaleTransform jitter, fixed Margin="-2") & capture focused halo
                        var promptRing = Find<Border>(main, "PromptRing");
                        promptRing.BeginAnimation(UIElement.OpacityProperty, null);
                        promptRing.Opacity = 0.85;
                        Pump(30);
                        var ringBoundsInScroll = promptRing.TransformToAncestor(cmdScroll).TransformBounds(new Rect(0, 0, promptRing.ActualWidth, promptRing.ActualHeight));
                        double ringLeftInScroll = ringBoundsInScroll.Left;
                        double ringRightGap = cmdScroll.ActualWidth - ringBoundsInScroll.Right;
                        Require(ringLeftInScroll >= 5.5 && ringRightGap >= 5.5,
                            $"PromptRing lacks unclipped blur gutter in CommandBodyScroll: left={ringLeftInScroll}, right={ringRightGap}");
                        Capture(root, "b12-focused-prompt-1120.png");
                        promptRing.Opacity = 0;

                        // Verify non-overlapping single-panel strategy switching & rapid consecutive toggle recovery
                        int VisibleStrategyCount() =>
                            new[] { "QuotaOnlyPanel", "PromptQueuePanel", "NoStrategyPanel" }
                                .Count(name => Find<FrameworkElement>(main, name).Visibility == Visibility.Visible);

                        multiToggle.IsChecked = false;
                        Pump(50);
                        Require(VisibleStrategyCount() <= 1, "Multiple strategy panels visible simultaneously at 50ms");
                        Pump(70);
                        Require(VisibleStrategyCount() <= 1, "Multiple strategy panels visible simultaneously at 120ms");
                        Pump(80);
                        Require(VisibleStrategyCount() <= 1, "Multiple strategy panels visible simultaneously at 200ms");
                        Pump(280);
                        var quotaPanel = Find<FrameworkElement>(main, "QuotaOnlyPanel");
                        var queuePanel = Find<FrameworkElement>(main, "PromptQueuePanel");
                        var nonePanel = Find<FrameworkElement>(main, "NoStrategyPanel");
                        Require(quotaPanel.Visibility == Visibility.Visible && quotaPanel.Clip == null && quotaPanel.Opacity > 0.99,
                            "Strategy transition did not settle cleanly to QuotaOnlyPanel");

                        multiToggle.IsChecked = true;
                        Pump(480);
                        Require(queuePanel.Visibility == Visibility.Visible && queuePanel.Clip == null && queuePanel.Opacity > 0.99,
                            "Strategy transition did not settle cleanly to PromptQueuePanel");

                        // Rapid toggles must never leave overlapping panels or stuck opacity
                        multiToggle.IsChecked = false; Pump(30); Require(VisibleStrategyCount() <= 1, "Overlap during rapid toggle #1");
                        multiToggle.IsChecked = true; Pump(30); Require(VisibleStrategyCount() <= 1, "Overlap during rapid toggle #2");
                        multiToggle.IsChecked = false; Pump(30); Require(VisibleStrategyCount() <= 1, "Overlap during rapid toggle #3");
                        multiToggle.IsChecked = true; Pump(520);
                        Require(queuePanel.Visibility == Visibility.Visible && queuePanel.Opacity > 0.99
                            && quotaPanel.Visibility == Visibility.Collapsed && nonePanel.Visibility == Visibility.Collapsed,
                            "Rapid strategy toggling did not recover cleanly to PromptQueuePanel");

                        Invoke(main, "SwitchActiveTask", 1, false);
                        Pump(160);
                        double hQuota = cmdCard.ActualHeight;
                        double runYQuota = runBtn.TranslatePoint(new Point(), root).Y;
                        Require(Math.Abs(hQueue - hQuota) < 1 && Math.Abs(runYQueue - runYQuota) < 1,
                            $"Switching conversations changed card/button height: queue={hQueue}/{runYQueue} vs quota={hQuota}/{runYQuota}");
                        Invoke(main, "SwitchActiveTask", 0, false);
                        Pump(160);
                    }

                    if (tag is "b12-maximized-1707x1019-zh" or "b12-maximized-1707x1019-dark-en")
                    {
                        var hero = Find<ContentControl>(main, "HeroCard");
                        Require(hero.ActualWidth >= w - 64, $"Fullscreen layout at {tag} left blank side bands (hero={hero.ActualWidth}, win={w})");
                        Require(cmdScroll.ScrollableHeight <= 1, $"Fullscreen CommandBodyScroll unnecessarily scrollable at {tag}");
                        var heroRect = new Rect(hero.TranslatePoint(new Point(), root), hero.RenderSize);
                        var leftTrackX = Find<FrameworkElement>(main, "RunModeTrack").TranslatePoint(new Point(), root).X;
                        var rightTools = Find<FrameworkElement>(main, "ToolsTrackWrap");
                        var rightToolsRight = rightTools.TranslatePoint(new Point(rightTools.ActualWidth, 0), root).X;
                        Require(Math.Abs(leftTrackX - heroRect.Left) < 1 && Math.Abs(rightToolsRight - heroRect.Right) < 1,
                            $"Fullscreen top bar misaligned with HeroCard at {tag}: {leftTrackX}/{rightToolsRight} vs {heroRect.Left}/{heroRect.Right}");
                    }

                    if (tag == "b12-short-960x540-zh")
                    {
                        Require(cmdScroll.ScrollableHeight > 10, "Short desktop 960x540 should scroll locally inside CommandBodyScroll rather than scrolling the page");
                    }
                }

                // Detach briefly for large viewports (> physical display) and flush visual clip
                host.Content = null;
                Pump(20);
                root.InvalidateMeasure();
                root.InvalidateArrange();
                root.Measure(new Size(w, h));
                root.Arrange(new Rect(0, 0, w, h));
                root.UpdateLayout();
                root.InvalidateVisual();
                try { Capture(root, $"{tag}.png"); }
                finally { host.Content = root; }
            }

            // Capture floating DisconnectToast over MainWindow (light theme Zh)
            ThemeManager.SetMode(CodexContinue.ThemeMode.Light, Application.Current);
            Loc.Set(Loc.Lang.Zh);
            Invoke(main, "ApplyLoc");
            Set(main, "_armed", false);
            Invoke(main, "SwitchView", Enum.Parse(typeof(MainWindow).GetNestedType("ViewMode", BindingFlags.NonPublic)!, "Auto"));
            Pump(180);
            Invoke(main, "ShowDisconnectToast");
            Pump(320);
            Require(Find<FrameworkElement>(main, "DisconnectToast").Visibility == Visibility.Visible, "DisconnectToast did not become visible");
            Capture(root, "b13-disconnect-toast-light-zh.png");
            Invoke(main, "DismissDisconnectToast");
            Pump(220);

            // Verify unified capsule morph (Add/Remove) and in-place pill switching for TaskTabs & PromptSteps
            root.Width = host.Width = 1120;
            root.Height = host.Height = 730;
            Invoke(main, "SwitchView", Enum.Parse(typeof(MainWindow).GetNestedType("ViewMode", BindingFlags.NonPublic)!, "Auto"));
            Invoke(main, "SwitchActiveTask", 0, false);
            Pump(160);

            var morphTabsHost = Find<Border>(main, "TaskTabsHost");
            var morphTabsPanel = Find<StackPanel>(main, "TaskTabsPanel");
            var morphTabGhost = Find<Canvas>(main, "TaskTabGhostLayer");
            var initialTabBorders = morphTabsPanel.Children.Cast<Border>().ToArray();
            Invoke(main, "SwitchActiveTask", 1, true);
            Pump(420);
            Require(morphTabsPanel.Children.Count == initialTabBorders.Length, "SwitchActiveTask unexpectedly altered TaskTabsPanel count");
            for (int i = 0; i < initialTabBorders.Length; i++)
                Require(ReferenceEquals(morphTabsPanel.Children[i], initialTabBorders[i]), $"SwitchActiveTask recreated tab {i} instead of updating in place");

            Invoke(main, "RemoveTaskSlot", 2);
            Pump(420);
            Require(main.TaskList.Count == 2 && double.IsNaN(morphTabsHost.Width) && morphTabGhost.Children.Count == 0,
                $"RemoveTaskSlot morph did not settle cleanly: count={main.TaskList.Count}, width={morphTabsHost.Width}, ghosts={morphTabGhost.Children.Count}");

            Invoke(main, "AddTaskSlot");
            Pump(440);
            Require(main.TaskList.Count == 3 && double.IsNaN(morphTabsHost.Width) && morphTabGhost.Children.Count == 0,
                $"AddTaskSlot morph did not settle cleanly: count={main.TaskList.Count}, width={morphTabsHost.Width}, ghosts={morphTabGhost.Children.Count}");

            Invoke(main, "SwitchActiveTask", 0, false);
            Pump(160);
            var morphStepsHost = Find<Border>(main, "PromptStepsHost");
            var morphStepsPanel = Find<StackPanel>(main, "PromptStepsPanel");
            var morphStepGhost = Find<Canvas>(main, "PromptStepGhostLayer");
            var initialStepBorders = morphStepsPanel.Children.Cast<Border>().ToArray();
            Invoke(main, "SwitchActivePrompt", 1, true);
            Pump(420);
            Require(morphStepsPanel.Children.Count == initialStepBorders.Length, "SwitchActivePrompt unexpectedly altered PromptStepsPanel count");
            for (int i = 0; i < initialStepBorders.Length; i++)
                Require(ReferenceEquals(morphStepsPanel.Children[i], initialStepBorders[i]), $"SwitchActivePrompt recreated step {i} instead of updating in place");

            Invoke(main, "RemovePromptStep", 2);
            Pump(420);
            Require(main.TaskList[0].PromptQueue.Count == 2 && double.IsNaN(morphStepsHost.Width) && morphStepGhost.Children.Count == 0,
                $"RemovePromptStep morph did not settle cleanly: count={main.TaskList[0].PromptQueue.Count}, width={morphStepsHost.Width}, ghosts={morphStepGhost.Children.Count}");

            Invoke(main, "AddPromptStep");
            Pump(440);
            Require(main.TaskList[0].PromptQueue.Count == 3 && double.IsNaN(morphStepsHost.Width) && morphStepGhost.Children.Count == 0,
                $"AddPromptStep morph did not settle cleanly: count={main.TaskList[0].PromptQueue.Count}, width={morphStepsHost.Width}, ghosts={morphStepGhost.Children.Count}");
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

    public static void LiveMotionIntegrity() => WithIsolatedWindow(main =>
    {
        var originalTheme = ThemeManager.Mode;
        var originalLanguage = Loc.Current;
        main.Width = 1120;
        main.Height = 730;
        main.ShowActivated = false;
        ThemeManager.SetMode(CodexContinue.ThemeMode.Light, Application.Current);
        Loc.Set(Loc.Lang.Zh);
        Invoke(main, "ApplyLoc");

        main.Show();
        Find<Grid>(main, "SplashPage").Visibility = Visibility.Collapsed;
        Invoke(main, "SwitchView", Enum.Parse(typeof(MainWindow).GetNestedType("ViewMode", BindingFlags.NonPublic)!, "Auto"));
        Pump(520);

        var convoRow = Find<FrameworkElement>(main, "ConvoRow");
        var strategyGrid = Find<FrameworkElement>(main, "StrategyGrid");
        Require(convoRow.Visibility == Visibility.Visible, "ConvoRow must stay visible before conversations load");
        double stratYEmpty = strategyGrid.TranslatePoint(new Point(), main).Y;

        var threads = new List<CodexService.RunningThread>
        {
            new("thread-1", "示例项目对话一", true, true),
            new("thread-2", "Codex-Continue_Windows", false, true),
            new("thread-3", "示例项目对话三", false, false),
        };
        Set(main, "_threads", threads);
        Invoke(main, "RefreshTargetThread");
        Pump(120);
        double stratYAfter = strategyGrid.TranslatePoint(new Point(), main).Y;
        Require(Math.Abs(stratYAfter - stratYEmpty) < 0.5,
            $"Loading conversations shifted StrategyGrid downward: before={stratYEmpty:F2}, after={stratYAfter:F2}");

        try
        {
            var combo = Find<ComboBox>(main, "ConvoPick");
            var quotaToggle = Find<CheckBox>(main, "ChkQuotaContinue");
            var multiToggle = Find<CheckBox>(main, "ChkMultiPrompt");
            var tabsHost = Find<Border>(main, "TaskTabsHost");
            var tabsViewport = Find<FrameworkElement>(main, "TaskTabsViewport");
            var tabsPanel = Find<StackPanel>(main, "TaskTabsPanel");
            var tabPill = Find<Border>(main, "TaskTabPill");
            var addTabWrap = Find<FrameworkElement>(main, "BtnAddTaskWrap");
            var tabGhost = Find<Canvas>(main, "TaskTabGhostLayer");
            var stepsHost = Find<Border>(main, "PromptStepsHost");
            var stepsViewport = Find<FrameworkElement>(main, "PromptStepsViewport");
            var stepsPanel = Find<StackPanel>(main, "PromptStepsPanel");
            var stepPill = Find<Border>(main, "PromptStepPill");
            var addStepWrap = Find<FrameworkElement>(main, "BtnAddPromptWrap");
            var stepGhost = Find<Canvas>(main, "PromptStepGhostLayer");
            var attachRow = Find<FrameworkElement>(main, "AttachRowGrid");
            var attachList = Find<WrapPanel>(main, "AttachList");
            var btnAttach = Find<Button>(main, "BtnAttach");
            var bodyGrid = Find<FrameworkElement>(main, "CommandBodyGrid");
            var editorHost = Find<FrameworkElement>(main, "PromptEditorHost");
            var promptRing = Find<Border>(main, "PromptRing");
            var boxPrompt = Find<TextBox>(main, "BoxPrompt");

            combo.SelectedIndex = 0;
            multiToggle.IsChecked = true;
            Pump(500);
            Require(attachList.Margin.Left >= 10 && attachList.Margin.Top >= 8 && attachList.Margin.Bottom >= 12,
                $"AttachList shadow gutter insufficient: {attachList.Margin}");

            void VerifyPillAlignment(Border pill, StackPanel panel, FrameworkElement viewport, FrameworkElement addWrap, string activeTag, string label)
            {
                var selected = panel.Children.OfType<Border>().FirstOrDefault(b => Equals(b.Tag, activeTag))
                    ?? throw new Exception($"Missing active pill {activeTag} in {label}");
                var vpRect = new Rect(viewport.TranslatePoint(new Point(), main), viewport.RenderSize);
                var addRect = new Rect(addWrap.TranslatePoint(new Point(), main), addWrap.RenderSize);
                Require(addRect.Left >= vpRect.Right - 0.5,
                    $"Add button overlaps viewport in {label}: addLeft={addRect.Left}, vpRight={vpRect.Right}");

                double pillX = ((TranslateTransform)pill.RenderTransform).X;
                double expectedX = selected.TranslatePoint(new Point(), viewport).X;
                double diffX = Math.Abs(pillX - expectedX);
                double diffW = Math.Abs(pill.ActualWidth - selected.ActualWidth);
                Require(diffX < 1.5 && diffW < 1.5,
                    $"Active pill misaligned in {label}: x={pillX:F2} vs {expectedX:F2}, w={pill.ActualWidth:F2} vs {selected.ActualWidth:F2}");
            }

            // 1. Add/Remove TaskSlots + Add/Remove PromptSteps on live window (verify SizeChanged doesn't kill frame 1)
            Invoke(main, "AddTaskSlot");
            Pump(80);
            var activeTabMid = tabsPanel.Children.OfType<Border>().First(b => Equals(b.Tag, "active-pill"));
            double activeTabTargetX = activeTabMid.TranslatePoint(new Point(), tabsViewport).X;
            double midTabPillX = ((TranslateTransform)tabPill.RenderTransform).X;
            Require(!double.IsNaN(tabsHost.Width) && midTabPillX < activeTabTargetX - 0.5,
                $"AddTaskSlot interrupted early: width={tabsHost.Width}, midPillX={midTabPillX:F2}, targetX={activeTabTargetX:F2}");
            Pump(480);
            Require(double.IsNaN(tabsHost.Width) && tabGhost.Children.Count == 0,
                $"AddTaskSlot did not settle cleanly: width={tabsHost.Width}, actual={tabsHost.ActualWidth}, ghosts={tabGhost.Children.Count}");
            VerifyPillAlignment(tabPill, tabsPanel, tabsViewport, addTabWrap, "active-pill", "AddTaskSlot#2");

            combo.SelectedIndex = 0;
            Invoke(main, "AddTaskSlot");
            Pump(560);
            Require(double.IsNaN(tabsHost.Width) && tabGhost.Children.Count == 0,
                $"AddTaskSlot#3 did not settle cleanly: width={tabsHost.Width}, actual={tabsHost.ActualWidth}, ghosts={tabGhost.Children.Count}");
            VerifyPillAlignment(tabPill, tabsPanel, tabsViewport, addTabWrap, "active-pill", "AddTaskSlot#3");

            // 2. In-place tab switch preserves Border refs, constant width, and zero horizontal body shake
            var tabBordersBefore = tabsPanel.Children.Cast<Border>().ToArray();
            double tabHostWidthBefore = tabsHost.ActualWidth;
            Invoke(main, "SwitchActiveTask", 0, true);
            Pump(60);
            Require(Math.Abs((bodyGrid.RenderTransform as TranslateTransform)?.X ?? 0) < 0.01,
                $"CommandBodyGrid shifted horizontally on SwitchActiveTask: X={(bodyGrid.RenderTransform as TranslateTransform)?.X}");
            Pump(420);
            Require(Math.Abs((bodyGrid.RenderTransform as TranslateTransform)?.X ?? 0) < 0.01,
                $"CommandBodyGrid retained horizontal shift on SwitchActiveTask: X={(bodyGrid.RenderTransform as TranslateTransform)?.X}");
            for (int i = 0; i < tabBordersBefore.Length; i++)
                Require(ReferenceEquals(tabsPanel.Children[i], tabBordersBefore[i]), $"Live SwitchActiveTask recreated tab {i}");
            Require(Math.Abs(tabsHost.ActualWidth - tabHostWidthBefore) < 0.5,
                $"TaskTabsHost jittered width on switch: {tabHostWidthBefore} -> {tabsHost.ActualWidth}");
            VerifyPillAlignment(tabPill, tabsPanel, tabsViewport, addTabWrap, "active-pill", "SwitchActiveTask(0)");

            Invoke(main, "RemoveTaskSlot", 2);
            Pump(520);
            Require(main.TaskList.Count == 2 && double.IsNaN(tabsHost.Width) && tabGhost.Children.Count == 0,
                $"Live RemoveTaskSlot did not settle cleanly: count={main.TaskList.Count}, width={tabsHost.Width}, ghosts={tabGhost.Children.Count}");
            VerifyPillAlignment(tabPill, tabsPanel, tabsViewport, addTabWrap, "active-pill", "RemoveTaskSlot");

            // Typing into BoxPrompt must never rebuild TaskTabsPanel
            var tabsBeforeTyping = tabsPanel.Children.Cast<Border>().ToArray();
            boxPrompt.Text = "typing test";
            Pump(80);
            Require(tabsPanel.Children.Count == tabsBeforeTyping.Length, "Typing into BoxPrompt changed TaskTabsPanel count");
            for (int i = 0; i < tabsBeforeTyping.Length; i++)
                Require(ReferenceEquals(tabsPanel.Children[i], tabsBeforeTyping[i]), $"Typing into BoxPrompt rebuilt tab {i}");

            // PromptSteps Add, in-place Switch (zero horizontal editor shake, zero BtnAttach flicker), and Remove
            Invoke(main, "AddPromptStep");
            Pump(60);
            Require(btnAttach.Opacity >= 0.99 && attachList.Opacity >= 0.99,
                $"BtnAttach flickered on AddPromptStep: btn={btnAttach.Opacity}, list={attachList.Opacity}");
            Pump(500);
            Invoke(main, "AddPromptStep"); Pump(560);
            Require(double.IsNaN(stepsHost.Width) && stepGhost.Children.Count == 0,
                $"Live AddPromptStep did not settle: width={stepsHost.Width}, actual={stepsHost.ActualWidth}, ghosts={stepGhost.Children.Count}");
            VerifyPillAlignment(stepPill, stepsPanel, stepsViewport, addStepWrap, "active-step", "AddPromptStep");

            var stepBordersBefore = stepsPanel.Children.Cast<Border>().ToArray();
            double stepHostWidthBefore = stepsHost.ActualWidth;
            Invoke(main, "SwitchActivePrompt", 1, true);
            Pump(60);
            Require(Math.Abs((editorHost.RenderTransform as TranslateTransform)?.X ?? 0) < 0.01,
                $"PromptEditorHost shifted horizontally on SwitchActivePrompt: X={(editorHost.RenderTransform as TranslateTransform)?.X}");
            Require(btnAttach.Opacity >= 0.99 && attachList.Opacity >= 0.99,
                $"BtnAttach flickered on SwitchActivePrompt: btn={btnAttach.Opacity}, list={attachList.Opacity}");
            Pump(420);
            Require(Math.Abs((editorHost.RenderTransform as TranslateTransform)?.X ?? 0) < 0.01,
                $"PromptEditorHost retained horizontal shift on SwitchActivePrompt: X={(editorHost.RenderTransform as TranslateTransform)?.X}");
            for (int i = 0; i < stepBordersBefore.Length; i++)
                Require(ReferenceEquals(stepsPanel.Children[i], stepBordersBefore[i]), $"Live SwitchActivePrompt recreated step {i}");
            Require(Math.Abs(stepsHost.ActualWidth - stepHostWidthBefore) < 0.5,
                $"PromptStepsHost jittered width on switch: {stepHostWidthBefore} -> {stepsHost.ActualWidth}");
            VerifyPillAlignment(stepPill, stepsPanel, stepsViewport, addStepWrap, "active-step", "SwitchActivePrompt");

            Invoke(main, "RemovePromptStep", 2);
            Pump(520);
            Require(main.TaskList[0].PromptQueue.Count == 2 && double.IsNaN(stepsHost.Width) && stepGhost.Children.Count == 0,
                $"Live RemovePromptStep did not settle: count={main.TaskList[0].PromptQueue.Count}, width={stepsHost.Width}, ghosts={stepGhost.Children.Count}");
            VerifyPillAlignment(stepPill, stepsPanel, stepsViewport, addStepWrap, "active-step", "RemovePromptStep");

            // 3. Banner lockstep height keeps AttachRowGrid pinned within <= 3px across full animation
            var bannerSlot = Find<FrameworkElement>(main, "QueueBannerSlot");
            double attachYBefore = attachRow.TranslatePoint(new Point(), main).Y;
            quotaToggle.IsChecked = false;
            foreach (int waitMs in new[] { 80, 80, 80, 220 })
            {
                Pump(waitMs);
                double curY = attachRow.TranslatePoint(new Point(), main).Y;
                Require(Math.Abs(curY - attachYBefore) <= 3.0,
                    $"AttachRowGrid jumped during banner open: before={attachYBefore:F2}, cur={curY:F2}, slotH={bannerSlot.ActualHeight:F2}, boxH={boxPrompt.ActualHeight:F2}");
            }
            quotaToggle.IsChecked = true;
            foreach (int waitMs in new[] { 80, 80, 80, 220 })
            {
                Pump(waitMs);
                double curY = attachRow.TranslatePoint(new Point(), main).Y;
                Require(Math.Abs(curY - attachYBefore) <= 3.0,
                    $"AttachRowGrid jumped during banner close: before={attachYBefore:F2}, cur={curY:F2}, slotH={bannerSlot.ActualHeight:F2}, boxH={boxPrompt.ActualHeight:F2}");
            }

            // 4. PromptRing has no ScaleTransform (static BlurEffect) and smooth opacity focus/blur
            Require(promptRing.RenderTransform == null || promptRing.RenderTransform is MatrixTransform mt && mt.Matrix.IsIdentity,
                $"PromptRing must not hold ScaleTransform: {promptRing.RenderTransform?.GetType().Name}");
            main.Activate();
            boxPrompt.Focus();
            Pump(440);
            if (boxPrompt.IsKeyboardFocusWithin)
            {
                Require(promptRing.Opacity >= 0.80, $"PromptRing did not reach focus opacity 0.85: {promptRing.Opacity}");
                System.Windows.Input.Keyboard.ClearFocus();
                Pump(440);
                Require(promptRing.Opacity <= 0.05, $"PromptRing did not blur to 0: {promptRing.Opacity}");
            }
        }
        finally
        {
            Loc.Set(originalLanguage);
            ThemeManager.SetMode(originalTheme, Application.Current);
        }
    });

    static bool Presented(Border border)
    {
        if (!border.IsVisible) return false;
        double opacity = 1;
        for (DependencyObject? current = border; current != null; current = VisualTreeHelper.GetParent(current))
            if (current is UIElement element) opacity *= element.Opacity;
        return opacity > .01;
    }

    static bool VisibleStroke(Border border) => border.BorderThickness != new Thickness(0) && border.BorderBrush is { Opacity: > 0 } brush &&
        (brush is not SolidColorBrush solid || solid.Color.A != 0);

    static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var d in Descendants(child)) yield return d;
        }
    }

    static bool Observe(MainWindow main, QuotaSnapshot snapshot)
    {
        Set(main, "_snap", snapshot);
        return (bool)Invoke(main, "ShouldSendOnRecovery", snapshot)!;
    }

    static void WithIsolatedWindow(Action<MainWindow> check)
    {
        var prevSync = SynchronizationContext.Current;
        var overrideProp = typeof(AppSettings).GetProperty("FilePathOverride", BindingFlags.Static | BindingFlags.NonPublic)!;
        var logOverrideProp = typeof(MainWindow).GetProperty("LogFilePathOverride", BindingFlags.Static | BindingFlags.NonPublic)!;
        string? prevSettings = (string?)overrideProp.GetValue(null);
        string? prevLogs = (string?)logOverrideProp.GetValue(null);
        string isolated = Path.Combine(Path.GetTempPath(), $"codex-continue-mt-{Guid.NewGuid():N}.json");
        string isolatedLogs = Path.Combine(Path.GetTempPath(), $"codex-continue-mt-logs-{Guid.NewGuid():N}.json");
        overrideProp.SetValue(null, isolated);
        logOverrideProp.SetValue(null, isolatedLogs);
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var main = new MainWindow();
        Invoke(main, "ApplyLoc");
        try { check(main); }
        finally
        {
            Field<DispatcherTimer>(main, "_scanTimer").Stop();
            Field<DispatcherTimer>(main, "_reconnectTimer").Stop();
            Field<DispatcherTimer>(main, "_taskMonitorTimer").Stop();
            Set(main, "_forceClose", true);
            main.Close();
            SynchronizationContext.SetSynchronizationContext(prevSync);
            overrideProp.SetValue(null, prevSettings);
            logOverrideProp.SetValue(null, prevLogs);
            if (File.Exists(isolated)) try { File.Delete(isolated); } catch { }
            if (File.Exists(isolatedLogs)) try { File.Delete(isolatedLogs); } catch { }
        }
    }

    static T Find<T>(MainWindow main, string name) where T : class => main.FindName(name) as T ?? throw new Exception("Missing control " + name);
    static object? Invoke(MainWindow main, string name, params object[] args) => (typeof(MainWindow).GetMethod(name, Private)
        ?? throw new Exception("Missing method " + name)).Invoke(main, args);
    static T Field<T>(MainWindow main, string name) => (T)typeof(MainWindow).GetField(name, Private)!.GetValue(main)!;
    static void Set(MainWindow main, string name, object value) => (typeof(MainWindow).GetField(name, Private)
        ?? throw new Exception("Missing field " + name)).SetValue(main, value);
    static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }

    static void Wait(Task task)
    {
        var watch = Stopwatch.StartNew();
        while (!task.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(4)) Pump(10);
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

    static void Capture(FrameworkElement root, string name)
    {
        root.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth), (int)Math.Ceiling(root.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            var bounds = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
            drawing.DrawRectangle((Brush)Application.Current.FindResource("CanvasBrush"), null, bounds);
            drawing.DrawRectangle(new VisualBrush(root) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = bounds }, null, bounds);
        }
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        string directory = Path.Combine(AppContext.BaseDirectory, "Artifacts");
        Directory.CreateDirectory(directory);
        using var file = File.Create(Path.Combine(directory, name));
        encoder.Save(file);
    }
}
