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
using System.Windows.Documents;
using System.Windows.Threading;
using CodexContinue;

static class LiveDiagChecks
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;

    public static void LiveGitHubUpdates()
    {
        using var client = new GitHubUpdates();

        foreach (string older in new[] { "Version 1.0", "Beta 1.4.6" })
        {
            var olderTarget = ReleaseVersion.Parse(older) ?? throw new Exception($"Failed to parse {older}");
            var found = client.FindUpdateAsync(olderTarget, CancellationToken.None).GetAwaiter().GetResult();
            Require(found != null, $"Live GitHub Releases query did not detect published v1.5.0 for {older}");
            Require(found!.TagName == "v1.5.0", $"Expected live GitHub tag v1.5.0 for {older}, got {found.TagName}");
            Require(found.Asset != null && found.Asset.Name == "Codex-Continue.exe" && found.Asset.Size > 0,
                "Live GitHub v1.5.0 release asset Codex-Continue.exe was not resolved cleanly");
            Require(found.Asset!.Sha256 is { Length: 64 }, "Live GitHub v1.5.0 release asset lacks a valid SHA-256 digest");
            Require(!string.IsNullOrWhiteSpace(found.Notes), "Live GitHub v1.5.0 release notes are empty");
            if (older == "Beta 1.4.6")
                Console.WriteLine($"  LIVE GITHUB ({older} ->): tag={found.TagName}, title={found.Title}, pub={found.PublishedAt:u}, asset={found.Asset!.Name} ({found.Asset.Size} bytes), sha256={found.Asset.Sha256![..12]}..., notesLen={found.Notes.Length}");
        }

        var currentTarget = ReleaseVersion.Parse("Version 1.5.0") ?? throw new Exception("Failed to parse Version 1.5.0");
        var forCurrent = client.FindUpdateAsync(currentTarget, CancellationToken.None).GetAwaiter().GetResult();
        Require(forCurrent == null, $"Unexpected update offered for Version 1.5.0: {forCurrent?.TagName}");
        Console.WriteLine("  LIVE GITHUB: Version 1.5.0 correctly reports up-to-date (no newer release on GitHub).");
    }

    public static void WeeklyQuotaRegression()
    {
        DateTime now = new(2026, 12, 8, 8, 50, 0);
        DateTime primaryReset = now.AddHours(5);
        DateTime weeklyReset = new(2026, 12, 10, 21, 48, 32);

        var liveReading = new RateLimitsClient.Reading(
            new RateLimitsClient.Window(0, primaryReset, 300),
            new RateLimitsClient.Window(100, weeklyReset, 10080),
            UsageAllowed: false,
            ReachedType: "rate_limit_reached",
            PlanType: "plus",
            UpsellResetAt: weeklyReset);

        DateTime? effectiveReset = InvokeStatic<DateTime?>(typeof(CodexService), "ResolveEffectiveResetAt", liveReading);
        Require(effectiveReset == weeklyReset,
            $"Weekly quota exhausted should resolve to weekly reset {weeklyReset}, got {effectiveReset}");

        var weeklySnapBanner = new QuotaSnapshot(
            QuotaState.Limited,
            effectiveReset,
            "weekly limit",
            UsedPercent: 0,
            WeeklyPercent: 100,
            BannerVisible: true,
            ObservedAt: now);
        Require(weeklySnapBanner.IsExhausted(now.AddHours(6)),
            "Weekly-exhausted QuotaSnapshot (banner visible) must stay exhausted past the 5h window");

        var weeklySnapRolloutFallback = new QuotaSnapshot(
            QuotaState.Ready,
            effectiveReset,
            "rollout",
            UsedPercent: 0,
            WeeklyPercent: 100,
            BannerVisible: false,
            ObservedAt: now);
        Require(weeklySnapRolloutFallback.IsExhausted(now.AddHours(6)),
            "Weekly-exhausted QuotaSnapshot (rollout fallback, WeeklyPercent=100) must count as exhausted until weekly ResetAt");

        var prevLang = Loc.Current;
        var prevSync = SynchronizationContext.Current;
        var sProp = typeof(AppSettings).GetProperty("FilePathOverride", BindingFlags.Static | BindingFlags.NonPublic)!;
        var lProp = typeof(MainWindow).GetProperty("LogFilePathOverride", BindingFlags.Static | BindingFlags.NonPublic)!;
        string? prevS = (string?)sProp.GetValue(null);
        string? prevL = (string?)lProp.GetValue(null);
        string tmpSettings = Path.Combine(Path.GetTempPath(), $"wk-s-{Guid.NewGuid():N}.json");
        string tmpLogs = Path.Combine(Path.GetTempPath(), $"wk-l-{Guid.NewGuid():N}.json");

        try
        {
            sProp.SetValue(null, tmpSettings);
            lProp.SetValue(null, tmpLogs);
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            Loc.Set(Loc.Lang.Zh);

            var main = new MainWindow { Width = 1120, Height = 730, ShowActivated = false };
            try
            {
                Invoke(main, "ApplyLoc");
                DateTime fakeNow = now;
                Set(main, "_clock", (Func<DateTime>)(() => fakeNow));

                var thread = new CodexService.RunningThread("wk-thread", "周额度回归对话", false);
                Set(main, "_threads", new List<CodexService.RunningThread> { thread });
                Invoke(main, "RefreshTargetThread");
                Find<ComboBox>(main, "ConvoPick").SelectedIndex = 0;
                Find<CheckBox>(main, "ChkQuotaContinue").IsChecked = true;
                Find<CheckBox>(main, "ChkMultiPrompt").IsChecked = true;
                Find<TextBox>(main, "BoxPrompt").Text = "继续诊断任务";

                var readySnap = new QuotaSnapshot(QuotaState.Ready, primaryReset, "ok", UsedPercent: 0, WeeklyPercent: 80, BannerVisible: false, ObservedAt: fakeNow);
                Set(main, "_snap", readySnap);
                Invoke(main, "Arm");

                bool sendAtExhaustion = (bool)Invoke(main, "ShouldSendOnRecovery", weeklySnapBanner)!;
                Require(!sendAtExhaustion, "Weekly exhaustion must not trigger immediate recovery send");

                string expectedEta = InvokeStatic<string>(typeof(MainWindow), "FormatResetEta", weeklyReset, fakeNow);
                Require(expectedEta == "12月10日 21:48", $"Unexpected cross-day Zh ETA format: {expectedEta}");

                var logList = Find<StackPanel>(main, "LogList");
                Require(logList.Children.Count > 0, "Expected weekly quota log entry");
                string lastLogText = ExtractMessage((Border)logList.Children[^1]);
                Require(lastLogText == Loc.T("log.weeklyQuotaExhausted", expectedEta),
                    $"Expected weekly exhaustion log text, got: {lastLogText}");

                Set(main, "_snap", weeklySnapBanner);
                Invoke(main, "RefreshPinnedTaskBar");
                var pinnedCard = Find<FrameworkElement>(main, "PinnedTasksCard");
                var pinnedList = Find<StackPanel>(main, "PinnedTasksList");
                Require(pinnedCard.Visibility == Visibility.Visible && pinnedList.Children.Count == 1,
                    "Pinned task bar must stay visible on weekly exhaustion");
                string pinnedText = ExtractMessage(pinnedList.Children[0]);
                Require(pinnedText.Contains(expectedEta, StringComparison.Ordinal),
                    $"Pinned task ETA missing cross-day reset timestamp '{expectedEta}': {pinnedText}");

                fakeNow = now.AddHours(6);
                Set(main, "_snap", weeklySnapBanner);
                bool sendAfter5hWindow = (bool)Invoke(main, "ShouldSendOnRecovery", weeklySnapBanner)!;
                Require(!sendAfter5hWindow,
                    "Weekly exhaustion must NOT falsely trigger recovery after 5h primary window passes");

                string btnStatus = Find<TextBlock>(main, "BtnStatus").Text;
                Invoke(main, "Render");
                btnStatus = Find<TextBlock>(main, "BtnStatus").Text;
                Require(btnStatus.Contains(expectedEta, StringComparison.Ordinal),
                    $"BtnStatus must display cross-day reset ETA '{expectedEta}', got: {btnStatus}");

                Console.WriteLine($"  WEEKLY REGRESSION: log='{lastLogText}', pinned='{pinnedText}', status='{btnStatus}'");
            }
            finally
            {
                Field<DispatcherTimer>(main, "_scanTimer").Stop();
                Field<DispatcherTimer>(main, "_reconnectTimer").Stop();
                Field<DispatcherTimer>(main, "_connectTimer").Stop();
                Field<DispatcherTimer>(main, "_taskMonitorTimer").Stop();
                Set(main, "_forceClose", true);
                main.Close();
            }
        }
        finally
        {
            Loc.Set(prevLang);
            SynchronizationContext.SetSynchronizationContext(prevSync);
            sProp.SetValue(null, prevS);
            lProp.SetValue(null, prevL);
            if (File.Exists(tmpSettings)) try { File.Delete(tmpSettings); } catch { }
            if (File.Exists(tmpLogs)) try { File.Delete(tmpLogs); } catch { }
        }
    }

    public static void LiveCodexEngineProbe()
    {
        string engine = CodexService.FindCodexEngine();
        Require(!string.IsNullOrWhiteSpace(engine), "FindCodexEngine returned empty path");
        Console.WriteLine($"  LIVE CODEX ENGINE: {engine}");

        using var rpc = new RateLimitsClient();
        var account = rpc.ReadAccount();
        var live = rpc.Read();
        var threads = rpc.ListThreads(10);

        Require(account != null, "Live Codex account/read returned null");
        Require(live != null, "Live Codex account/rateLimits/read returned null");
        Require(threads != null && threads.Count > 0, "Live Codex thread/list returned empty/null");

        DateTime? effectiveReset = InvokeStatic<DateTime?>(typeof(CodexService), "ResolveEffectiveResetAt", live!);
        Console.WriteLine($"  LIVE ACCOUNT: email={account!.Email}, plan={account.PlanType}");
        Console.WriteLine($"  LIVE QUOTA: usageAllowed={live!.UsageAllowed}, reachedType={live.ReachedType ?? "none"}, primaryUsed={live.Primary.UsedPercent}%, primaryReset={live.Primary.ResetsAt:yyyy-MM-dd HH:mm:ss}, weeklyUsed={live.Secondary.UsedPercent}%, weeklyReset={live.Secondary.ResetsAt:yyyy-MM-dd HH:mm:ss}, upsellReset={live.UpsellResetAt:yyyy-MM-dd HH:mm:ss}, effectiveReset={effectiveReset:yyyy-MM-dd HH:mm:ss}");
        Console.WriteLine($"  LIVE THREADS: count={threads!.Count}");

        foreach (var th in threads.Take(4))
        {
            var snap = CodexService.ReadThreadTurnSnapshot(th.Id);
            Console.WriteLine($"    THREAD id={th.Id[..8]}... name=\"{th.Name}\" state={snap.State} mtime={snap.Mtime:yyyy-MM-dd HH:mm:ss}" +
                (string.IsNullOrEmpty(snap.Detail) ? "" : $" detail={snap.Detail[..Math.Min(70, snap.Detail.Length)]}..."));
        }

        string lockDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "thread-writer-locks");
        string[] lockFiles = Directory.Exists(lockDir)
            ? Directory.EnumerateFiles(lockDir, "*.lock").Select(Path.GetFileName).Where(n => n != null).Cast<string>().ToArray()
            : Array.Empty<string>();
        int activeThreadLocks = lockFiles.Count(n => !string.Equals(n, ".coordination.lock", StringComparison.OrdinalIgnoreCase));
        Console.WriteLine($"  LIVE WRITER LOCKS: total={lockFiles.Length}, conversationLocks={activeThreadLocks} ({string.Join(", ", lockFiles)})");

        // Verify QueueSend guard against an unconnected UUID without touching any real user conversation.
        var bogusSend = CodexService.QueueSend("diag-nonexistent-guard", "00000000-0000-0000-0000-000000000000").GetAwaiter().GetResult();
        Require(bogusSend.Outcome == CodexService.SendOutcome.Failed,
            $"Expected lock-guarded failure on bogus thread UUID, got {bogusSend.Outcome}: {bogusSend.Log}");
        Console.WriteLine($"  QUEUE GUARD CHECK: outcome={bogusSend.Outcome}, msg={bogusSend.Log}");
    }

    static string ExtractMessage(UIElement rowEl)
    {
        Grid grid = rowEl is Border b
            ? (Grid)((StackPanel)b.Child).Children[0]
            : (Grid)rowEl;
        var tb = grid.Children.OfType<TextBlock>().Last();
        return string.Concat(tb.Inlines.OfType<Run>().Select(r => r.Text));
    }

    static T Find<T>(MainWindow main, string name) where T : class =>
        main.FindName(name) as T ?? throw new Exception("Missing control " + name);
    static T InvokeStatic<T>(Type type, string name, params object?[] args) =>
        (T)(type.GetMethod(name, Private) ?? throw new Exception($"Missing static method {type.Name}.{name}")).Invoke(null, args)!;
    static object? Invoke(MainWindow main, string name, params object?[] args)
    {
        var methods = typeof(MainWindow).GetMethods(Private).Where(m => m.Name == name && m.GetParameters().Length == args.Length).ToArray();
        if (methods.Length != 1) throw new Exception($"Expected 1 overload for {name}({args.Length}), found {methods.Length}");
        return methods[0].Invoke(main, args);
    }
    static T Field<T>(MainWindow main, string name) =>
        (T)(typeof(MainWindow).GetField(name, Private) ?? throw new Exception("Missing field " + name)).GetValue(main)!;
    static void Set(MainWindow main, string name, object value) =>
        (typeof(MainWindow).GetField(name, Private) ?? throw new Exception("Missing field " + name)).SetValue(main, value);
    static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
