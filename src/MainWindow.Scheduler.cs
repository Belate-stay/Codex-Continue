using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CodexContinue;

namespace CodexContinue;

/// <summary>
/// Beta 1.2 scheduler state machine: decodes real Codex rollout lifecycle events cleanly
/// across 1-3 independent conversations, dispatches built-in quota resume commands or
/// queued task prompts per thread via `codex queue`, and logs every transition.
/// </summary>
public partial class MainWindow
{
    void StartWithIdleCheck()
    {
        if (!CommandIsComplete) return;
        var multiTasks = TaskList.Where(t => t.MultiPromptEnabled && t.HasPendingPrompts).ToList();
        if (multiTasks.Count > 0 && !_snap.IsExhausted(_clock()))
        {
            var idleNames = new List<string>();
            foreach (var task in multiTasks)
            {
                var snap = _readTurnSnapshot(task.ThreadId);
                if (snap.State is CodexService.ThreadLifecycleState.Completed
                    or CodexService.ThreadLifecycleState.None
                    or CodexService.ThreadLifecycleState.Aborted)
                {
                    idleNames.Add(TaskDisplayName(task));
                }
            }

            if (idleNames.Count > 0)
            {
                string joined = string.Join(Loc.IsZh() ? "、" : ", ", idleNames);
                ShowHint(
                    Loc.T("dialog.idleStartBody", joined),
                    confirm: () => ArmCore(sendIdleFirstPrompts: true),
                    title: Loc.T("dialog.idleStartTitle"));
                return;
            }
        }

        ArmCore(sendIdleFirstPrompts: false);
    }

    void ArmCore(bool sendIdleFirstPrompts)
    {
        if (!CommandIsComplete) return;

        _runRevision++;
        int revision = _runRevision;
        _armed = true;
        _sending = false;
        _monitoringTasks = false;
        _firedThisCycle = false;
        _retryAfter = DateTime.MinValue;
        _target = null;
        _exhaustedAt = null;
        _sawExhausted = _snap.IsExhausted(_clock());
        if (_sawExhausted)
        {
            _exhaustedAt = _clock();
            _target = _snap.ResetAt ?? _exhaustedAt?.AddHours(5);
        }

        var immediateBatch = new List<(ContinueTask task, int queueIndex, DispatchKind kind)>();

        foreach (var task in TaskList)
        {
            task.ResetRuntime(preserveCompletedSteps: true);
            var baseline = _readTurnSnapshot(task.ThreadId);
            task.LastObservedTurnId = baseline.TurnId;

            switch (baseline.State)
            {
                case CodexService.ThreadLifecycleState.Running:
                    task.SawActivitySinceArm = true;
                    task.LiveStatus = TaskLiveStatus.Running;
                    break;

                case CodexService.ThreadLifecycleState.UsageLimitExceeded:
                    task.SawActivitySinceArm = true;
                    task.LastHandledCompletedTurnId = baseline.TurnId;
                    task.LiveStatus = TaskLiveStatus.WaitingQuota;
                    if (task.QuotaContinueEnabled)
                        task.WaitingForContinueAfterLimit = true;
                    break;

                default:
                    task.LastHandledCompletedTurnId = baseline.TurnId;
                    if (task.MultiPromptEnabled && task.HasPendingPrompts)
                    {
                        int nextIdx = task.NextPendingIndex;
                        if (_snap.IsExhausted(_clock()))
                        {
                            task.WaitingForNextPromptAfterLimit = true;
                            task.LiveStatus = TaskLiveStatus.WaitingQuota;
                        }
                        else if (sendIdleFirstPrompts && nextIdx >= 0)
                        {
                            immediateBatch.Add((task, nextIdx, DispatchKind.TaskPrompt));
                        }
                    }
                    break;
            }
        }

        Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED);
        BtnRun.Content = Loc.T("cmd.stop");
        SetRunFace(danger: true);
        SetCommandLocked(true);
        UpdateScanInterval();
        _taskMonitorTimer.Start();
        RebuildTaskTabs(animatePill: false);
        if (ActiveTask.MultiPromptEnabled) RebuildPromptSteps(animatePill: false);
        Render();

        int convoCount = 0;
        int promptCount = 0;
        foreach (var task in TaskList)
        {
            if (task.Completed) continue;
            if (task.MultiPromptEnabled)
            {
                int pending = task.PromptQueue.Count(p => p.State == PromptItemState.Pending);
                if (pending > 0)
                {
                    convoCount++;
                    promptCount += pending;
                }
            }
            else if (task.QuotaContinueEnabled)
            {
                convoCount++;
                promptCount += 1;
            }
        }
        WriteLog(LogCategory.Run, Loc.T("log.run.started", convoCount, promptCount));
        RefreshPinnedTaskBar();

        if (immediateBatch.Count > 0)
            _ = DispatchBatchAsync(immediateBatch, revision, quotaCycle: false);
    }

    async Task PollTaskLifecyclesAsync()
    {
        if (!_armed || _monitoringTasks || _sending) return;
        var active = TaskList.Where(t => !t.Completed && !t.Sending && !string.IsNullOrWhiteSpace(t.ThreadId)).ToList();
        if (active.Count == 0) return;

        _monitoringTasks = true;
        int revision = _runRevision;
        try
        {
            var snapshots = await Task.WhenAll(active.Select(t => Task.Run(() => (task: t, snap: _readTurnSnapshot(t.ThreadId)))));
            var toDispatch = new List<(ContinueTask task, int queueIndex, DispatchKind kind)>();

            await OnUiAsync(() =>
            {
                if (!_armed || revision != _runRevision) return;

                DateTime now = _clock();
                bool uiChanged = false;

                foreach (var (task, cur) in snapshots)
                {
                    if (task.Completed) continue;
                    string name = TaskDisplayName(task);

                    if (!string.IsNullOrEmpty(cur.TurnId) && cur.TurnId != task.LastObservedTurnId)
                        task.LastObservedTurnId = cur.TurnId;

                    // Post-dispatch handshake: wait until Codex writes a new turn_id after queue injection.
                    if (task.DispatchedWaitingForNewTurn)
                    {
                        if (cur.State == CodexService.ThreadLifecycleState.Running
                            && !string.IsNullOrEmpty(cur.TurnId)
                            && cur.TurnId != task.LastHandledCompletedTurnId)
                        {
                            task.DispatchedWaitingForNewTurn = false;
                            task.SawActivitySinceArm = true;
                            task.WaitingForContinueAfterLimit = false;
                            task.WaitingForNextPromptAfterLimit = false;
                            task.PendingConfirmTurnId = null;
                            task.LiveStatus = TaskLiveStatus.Running;
                            MarkActivePromptRunning(task, cur.TurnId);
                            uiChanged = true;
                            continue;
                        }

                        if (string.IsNullOrEmpty(cur.TurnId)
                            || cur.TurnId == task.LastHandledCompletedTurnId
                            || cur.State == CodexService.ThreadLifecycleState.None)
                        {
                            continue;
                        }

                        // A brand-new turn_id already reached a terminal or limit state between polls.
                        task.DispatchedWaitingForNewTurn = false;
                        task.SawActivitySinceArm = true;
                    }

                    switch (cur.State)
                    {
                        case CodexService.ThreadLifecycleState.Running:
                            task.PendingConfirmTurnId = null;
                            if (task.LiveStatus != TaskLiveStatus.Running)
                            {
                                task.LiveStatus = TaskLiveStatus.Running;
                                task.SawActivitySinceArm = true;
                                MarkActivePromptRunning(task, cur.TurnId);
                                uiChanged = true;
                            }
                            break;

                        case CodexService.ThreadLifecycleState.UsageLimitExceeded:
                            task.PendingConfirmTurnId = null;
                            if (!string.IsNullOrEmpty(cur.TurnId))
                                task.LastHandledCompletedTurnId = cur.TurnId;
                            if (task.LiveStatus != TaskLiveStatus.WaitingQuota)
                            {
                                task.LiveStatus = TaskLiveStatus.WaitingQuota;
                                task.SawActivitySinceArm = true;
                                task.DispatchedKind = DispatchKind.None;
                                if (task.QuotaContinueEnabled)
                                {
                                    task.WaitingForContinueAfterLimit = true;
                                    task.SentThisCycle = false;
                                    if (_firedThisCycle && _target == null)
                                    {
                                        _firedThisCycle = false;
                                        foreach (var t in TaskList) if (!t.Completed) t.SentThisCycle = false;
                                    }
                                    _sawExhausted = true;
                                    WriteLogStatus(LogCategory.Detect, true, Loc.T("log.limitHit", name), null, name);
                                }
                                else
                                {
                                    WriteLogStatus(LogCategory.Detect, true, Loc.T("log.limitHitNoContinue", name), null, name);
                                }
                                uiChanged = true;
                            }
                            break;

                        case CodexService.ThreadLifecycleState.Aborted:
                            task.PendingConfirmTurnId = null;
                            if (!string.IsNullOrEmpty(cur.TurnId) && cur.TurnId != task.LastHandledCompletedTurnId)
                            {
                                task.LastHandledCompletedTurnId = cur.TurnId;
                                task.LiveStatus = TaskLiveStatus.Aborted;
                                WriteLogStatus(LogCategory.Shutdown, true, Loc.T("log.aborted", name), cur.Detail, name);
                                uiChanged = true;
                            }
                            break;

                        case CodexService.ThreadLifecycleState.Error:
                            task.PendingConfirmTurnId = null;
                            if (!string.IsNullOrEmpty(cur.TurnId) && cur.TurnId != task.LastHandledCompletedTurnId)
                            {
                                task.LastHandledCompletedTurnId = cur.TurnId;
                                task.LiveStatus = TaskLiveStatus.Error;
                                WriteLogStatus(LogCategory.Shutdown, true, Loc.T("log.turnError", name), cur.Detail, name);
                                uiChanged = true;
                            }
                            break;

                        case CodexService.ThreadLifecycleState.Completed:
                            if (string.IsNullOrEmpty(cur.TurnId) || cur.TurnId == task.LastHandledCompletedTurnId)
                                break;

                            if (task.PendingConfirmTurnId != cur.TurnId)
                            {
                                task.PendingConfirmTurnId = cur.TurnId;
                                task.PendingConfirmSince = now;
                                break;
                            }
                            if (now - task.PendingConfirmSince < _completionDebounce)
                                break;

                            task.PendingConfirmTurnId = null;
                            task.LastHandledCompletedTurnId = cur.TurnId;
                            CompleteActiveDispatchedPrompt(task, cur.TurnId);

                            if (task.MultiPromptEnabled)
                            {
                                int nextIdx = task.NextPendingIndex;
                                if (nextIdx >= 0)
                                {
                                    if (_snap.IsExhausted(now))
                                    {
                                        task.WaitingForNextPromptAfterLimit = true;
                                        task.WaitingForContinueAfterLimit = false;
                                        task.LiveStatus = TaskLiveStatus.WaitingQuota;
                                        if (_firedThisCycle && _target == null)
                                        {
                                            _firedThisCycle = false;
                                            foreach (var t in TaskList) if (!t.Completed) t.SentThisCycle = false;
                                        }
                                        _sawExhausted = true;
                                        WriteLogStatus(LogCategory.Detect, true, Loc.T("log.completedAtLimit", name), null, name);
                                    }
                                    else
                                    {
                                        toDispatch.Add((task, nextIdx, DispatchKind.TaskPrompt));
                                    }
                                }
                                else
                                {
                                    task.Completed = true;
                                    task.LiveStatus = TaskLiveStatus.Completed;
                                }
                                uiChanged = true;
                            }
                            else if (task.SawActivitySinceArm)
                            {
                                task.Completed = true;
                                task.LiveStatus = TaskLiveStatus.Completed;
                                uiChanged = true;
                            }
                            break;
                    }
                }

                if (uiChanged)
                {
                    RebuildTaskTabs(animatePill: false);
                    if (ActiveTask.MultiPromptEnabled) RebuildPromptSteps(animatePill: false);
                    Render();
                    RefreshPinnedTaskBar();
                }

                if (toDispatch.Count == 0 && _armed && revision == _runRevision && TaskList.All(t => t.Completed))
                    Disarm(Loc.T("log.shutdown.allDone"));
            });

            if (toDispatch.Count > 0)
                await DispatchBatchAsync(toDispatch, revision, quotaCycle: false);
        }
        finally
        {
            _monitoringTasks = false;
        }
    }

    async Task FireAsync()
    {
        if (!_armed || _sending || _firedThisCycle) return;
        DateTime now = _clock();
        var batch = new List<(ContinueTask task, int queueIndex, DispatchKind kind)>();

        foreach (var task in TaskList)
        {
            if (!task.IsComplete || task.Completed || task.Sending || task.SentThisCycle || now < task.RetryAfter)
                continue;

            if (task.WaitingForNextPromptAfterLimit && task.MultiPromptEnabled && task.NextPendingIndex >= 0)
            {
                batch.Add((task, task.NextPendingIndex, DispatchKind.TaskPrompt));
                continue;
            }

            bool needsQuotaContinue = task.QuotaContinueEnabled && (
                task.WaitingForContinueAfterLimit
                || task.LiveStatus == TaskLiveStatus.WaitingQuota
                || (!task.MultiPromptEnabled && task.LiveStatus != TaskLiveStatus.Running));

            if (needsQuotaContinue)
                batch.Add((task, -1, DispatchKind.Continue));
        }

        if (batch.Count == 0)
        {
            _sawExhausted = false;
            _target = null;
            return;
        }

        _firedThisCycle = true;
        await DispatchBatchAsync(batch, _runRevision, quotaCycle: true);
    }

    async Task DispatchBatchAsync(
        List<(ContinueTask task, int queueIndex, DispatchKind kind)> batch,
        int revision,
        bool quotaCycle)
    {
        var prepared = new List<(ContinueTask task, int queueIndex, DispatchKind kind, string? baselineTurnId, string msg, string rawPromptText)>();
        bool shouldAbort = false;

        await OnUiAsync(() =>
        {
            if (!_armed || revision != _runRevision || batch.Count == 0)
            {
                shouldAbort = true;
                return;
            }

            if (quotaCycle) _sending = true;

            foreach (var (task, queueIndex, kind) in batch)
            {
                task.Sending = true;
                string? baselineTurnId = _readTurnSnapshot(task.ThreadId).TurnId ?? task.LastHandledCompletedTurnId;

                if (kind == DispatchKind.TaskPrompt && queueIndex >= 0 && queueIndex < task.PromptQueue.Count)
                {
                    var item = task.PromptQueue[queueIndex];
                    item.State = PromptItemState.Dispatched;
                    string msg = task.ComposePromptMessage(queueIndex);
                    prepared.Add((task, queueIndex, kind, baselineTurnId, msg, item.Text));
                }
                else
                {
                    string builtin = CodexService.BuiltInContinuePrompt();
                    prepared.Add((task, -1, DispatchKind.Continue, baselineTurnId, builtin, builtin));
                }
            }

            RebuildTaskTabs(animatePill: false);
            if (ActiveTask.MultiPromptEnabled) RebuildPromptSteps(animatePill: false);
            RefreshPinnedTaskBar();
            Render();
        });

        if (shouldAbort || prepared.Count == 0) return;

        // Strictly targeted per-thread `codex queue`; never fall back to foreground keyboard input.
        var results = await Task.WhenAll(prepared.Select(async entry =>
        {
            try
            {
                var res = await _sendQueued(entry.msg, entry.task.ThreadId);
                return (entry, res);
            }
            catch (Exception e)
            {
                return (entry, new CodexService.SendResult(CodexService.SendOutcome.Unknown, e.Message));
            }
        }));

        await OnUiAsync(() =>
        {
            DateTime now = _clock();
            if (!_armed || revision != _runRevision)
            {
                foreach (var (entry, _) in results) entry.task.Sending = false;
                if (quotaCycle) _sending = false;
                return;
            }

            bool anyUnknown = false;
            string unknownDetail = "";
            string lastFailure = "";
            bool anyRetryScheduled = false;

            foreach (var (entry, result) in results)
            {
                var task = entry.task;
                task.Sending = false;
                string name = TaskDisplayName(task);

                switch (result.Outcome)
                {
                    case CodexService.SendOutcome.Sent:
                        task.SendAttempts = 0;
                        task.BlockedAttempts = 0;
                        task.RetryAfter = DateTime.MinValue;
                        task.WaitingForContinueAfterLimit = false;
                        task.WaitingForNextPromptAfterLimit = false;
                        if (quotaCycle) task.SentThisCycle = true;

                        task.LastHandledCompletedTurnId = entry.baselineTurnId;
                        task.DispatchedWaitingForNewTurn = true;
                        task.DispatchedAt = now;
                        task.DispatchedKind = entry.kind;
                        task.DispatchedQueueIndex = entry.queueIndex;
                        task.LiveStatus = TaskLiveStatus.Running;

                        string preview = FormatPromptPreview(entry.rawPromptText);
                        WriteLogTemplate(
                            new[] { LogCategory.Send },
                            Loc.T("log.send.done"),
                            null,
                            new LogTemplateArg(preview, "ErrBrush"),
                            new LogTemplateArg(name, "ErrBrush"));

                        if (entry.kind == DispatchKind.TaskPrompt && !task.QuotaContinueEnabled)
                        {
                            bool isFinalStep = entry.queueIndex == task.PromptQueue.Count - 1;
                            if (isFinalStep)
                            {
                                task.PromptQueue[entry.queueIndex].State = PromptItemState.Completed;
                                task.DispatchedWaitingForNewTurn = false;
                                task.Completed = true;
                                task.LiveStatus = TaskLiveStatus.Completed;
                            }
                        }
                        break;

                    case CodexService.SendOutcome.BlockedByLimit:
                        if (entry.kind == DispatchKind.TaskPrompt && entry.queueIndex >= 0 && entry.queueIndex < task.PromptQueue.Count)
                            task.PromptQueue[entry.queueIndex].State = PromptItemState.Pending;
                        task.DispatchedKind = DispatchKind.None;

                        task.BlockedAttempts++;
                        if (task.BlockedAttempts >= 60)
                        {
                            task.Completed = true;
                            task.LiveStatus = TaskLiveStatus.Error;
                            lastFailure = result.Log;
                            WriteLogStatus(LogCategory.Shutdown, true, Loc.T("log.taskFailed", name, result.Log), null, name);
                        }
                        else
                        {
                            if (entry.kind == DispatchKind.TaskPrompt) task.WaitingForNextPromptAfterLimit = true;
                            else task.WaitingForContinueAfterLimit = true;
                            task.LiveStatus = TaskLiveStatus.WaitingQuota;
                            task.RetryAfter = now.AddSeconds(30);
                            _sawExhausted = true;
                            anyRetryScheduled = true;
                            WriteLogStatus(LogCategory.Detect, true, Loc.T("log.taskBlockedLimit", name), result.Log, name);
                        }
                        break;

                    case CodexService.SendOutcome.Unknown:
                        if (entry.kind == DispatchKind.TaskPrompt && entry.queueIndex >= 0 && entry.queueIndex < task.PromptQueue.Count)
                            task.PromptQueue[entry.queueIndex].State = PromptItemState.Pending;
                        task.DispatchedKind = DispatchKind.None;
                        anyUnknown = true;
                        unknownDetail = result.Log;
                        WriteLogStatus(LogCategory.Send, true, Loc.T("log.taskUnconfirmed", name, result.Log), null, name);
                        break;

                    default:
                        if (entry.kind == DispatchKind.TaskPrompt && entry.queueIndex >= 0 && entry.queueIndex < task.PromptQueue.Count)
                            task.PromptQueue[entry.queueIndex].State = PromptItemState.Pending;
                        task.DispatchedKind = DispatchKind.None;
                        task.SendAttempts++;
                        if (task.SendAttempts >= 5)
                        {
                            if (entry.kind == DispatchKind.TaskPrompt && entry.queueIndex >= 0 && entry.queueIndex < task.PromptQueue.Count)
                                task.PromptQueue[entry.queueIndex].State = PromptItemState.Failed;
                            task.Completed = true;
                            task.LiveStatus = TaskLiveStatus.Error;
                            lastFailure = result.Log;
                            WriteLogStatus(LogCategory.Send, true, Loc.T("log.taskFailed", name, result.Log), null, name);
                        }
                        else
                        {
                            task.RetryAfter = now.AddSeconds(10);
                            anyRetryScheduled = true;
                            if (quotaCycle) task.SentThisCycle = false;
                            WriteLogStatus(LogCategory.Send, true, Loc.T("log.taskFailed", name, result.Log), null, name);
                        }
                        break;
                }
            }

            if (quotaCycle) _sending = false;

            RebuildTaskTabs(animatePill: false);
            if (ActiveTask.MultiPromptEnabled) RebuildPromptSteps(animatePill: false);
            RefreshPinnedTaskBar();

            if (anyUnknown)
            {
                Disarm(Loc.T("log.unconfirmed", unknownDetail));
                return;
            }

            if (TaskList.All(t => t.Completed))
            {
                string doneMsg = string.IsNullOrEmpty(lastFailure)
                    ? Loc.T("log.shutdown.allDone")
                    : Loc.T("log.failed", lastFailure);
                Disarm(doneMsg);
                return;
            }

            if (quotaCycle)
            {
                bool anyUnsentInCycle = TaskList.Any(t => !t.Completed && !t.SentThisCycle && (t.WaitingForContinueAfterLimit || t.WaitingForNextPromptAfterLimit || anyRetryScheduled));
                if (anyUnsentInCycle)
                {
                    _firedThisCycle = false;
                    _retryAfter = TaskList
                        .Where(t => !t.Completed && !t.SentThisCycle)
                        .Select(t => t.RetryAfter)
                        .DefaultIfEmpty(DateTime.MinValue)
                        .Min();
                }
                else
                {
                    _sawExhausted = _snap.IsExhausted(_clock());
                    _target = _sawExhausted ? _snap.ResetAt : null;
                    _exhaustedAt = null;
                }
            }

            Render();
        });
    }

    Task OnUiAsync(Action action)
    {
        if (Dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.InvokeAsync(action).Task;
    }

    static void MarkActivePromptRunning(ContinueTask task, string? turnId)
    {
        if (!task.MultiPromptEnabled) return;
        if (task.DispatchedQueueIndex is >= 0 and int idx && idx < task.PromptQueue.Count)
        {
            task.PromptQueue[idx].State = PromptItemState.Running;
            task.PromptQueue[idx].DispatchedTurnId = turnId;
        }
    }

    static void CompleteActiveDispatchedPrompt(ContinueTask task, string turnId)
    {
        if (!task.MultiPromptEnabled) return;
        QueuedPromptItem? match = task.PromptQueue.FirstOrDefault(p =>
            p.State is PromptItemState.Running or PromptItemState.Dispatched
            && (!string.IsNullOrEmpty(p.DispatchedTurnId) ? p.DispatchedTurnId == turnId : true));
        if (match == null && task.DispatchedQueueIndex is >= 0 and int idx && idx < task.PromptQueue.Count)
            match = task.PromptQueue[idx];

        if (match != null)
            match.State = PromptItemState.Completed;

        task.DispatchedKind = DispatchKind.None;
        task.DispatchedQueueIndex = -1;
    }

    static string TaskDisplayName(ContinueTask t) =>
        !string.IsNullOrWhiteSpace(t.ThreadName) ? t.ThreadName : (t.ThreadId ?? "");
}
