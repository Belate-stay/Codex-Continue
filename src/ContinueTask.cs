using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace CodexContinue;

public enum PromptItemState { Pending, Dispatched, Running, Completed, Failed }

public enum TaskLiveStatus { Idle, Running, WaitingQuota, Completed, Aborted, Error }

public enum DispatchKind { None, Continue, TaskPrompt }

/// <summary>One queued prompt step (with independent attachments) inside a conversation's queue.</summary>
public sealed class QueuedPromptItem
{
    public string Text { get; set; } = "";
    public List<string> Attachments { get; set; } = new();

    [JsonIgnore] public PromptItemState State { get; set; } = PromptItemState.Pending;
    [JsonIgnore] public string? DispatchedTurnId { get; set; }

    public string ComposeMessage() => CodexService.ComposeMessage(Text ?? "", Attachments);

    public QueuedPromptItem CloneForSave() => new()
    {
        Text = Text ?? "",
        Attachments = Attachments != null
            ? Attachments.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToList()
            : new(),
    };
}

/// <summary>
/// One independent continuation / prompt-queue configuration bound to a Codex conversation.
/// Beta 1.2 supports up to 3 conversations, each with independent strategies:
/// (1) QuotaContinueEnabled (auto send fixed built-in continue on quota recovery)
/// (2) MultiPromptEnabled (up to 3 sequential queued task prompts triggered on turn completion).
/// </summary>
public sealed class ContinueTask
{
    public const int MaxPromptItems = 3;

    public string? ThreadId { get; set; }
    public string ThreadName { get; set; } = "";
    public bool QuotaContinueEnabled { get; set; } = true;
    public bool MultiPromptEnabled { get; set; }
    public List<QueuedPromptItem> PromptQueue { get; set; } = new();

    // Legacy Beta 1.1 fields accepted smoothly during settings migration, omitted on new saves.
    [JsonPropertyName("Prompt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyPrompt { get; set; }

    [JsonPropertyName("Attachments")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? LegacyAttachments { get; set; }

    [JsonIgnore] public int ActivePromptIndex { get; set; }
    [JsonIgnore] public bool Completed { get; set; }
    [JsonIgnore] public TaskLiveStatus LiveStatus { get; set; } = TaskLiveStatus.Idle;
    [JsonIgnore] public string? LastObservedTurnId { get; set; }
    [JsonIgnore] public string? LastHandledCompletedTurnId { get; set; }
    [JsonIgnore] public bool SawActivitySinceArm { get; set; }
    [JsonIgnore] public bool WaitingForContinueAfterLimit { get; set; }
    [JsonIgnore] public bool WaitingForNextPromptAfterLimit { get; set; }
    [JsonIgnore] public string? PendingConfirmTurnId { get; set; }
    [JsonIgnore] public DateTime PendingConfirmSince { get; set; } = DateTime.MinValue;
    [JsonIgnore] public bool DispatchedWaitingForNewTurn { get; set; }
    [JsonIgnore] public DateTime DispatchedAt { get; set; } = DateTime.MinValue;
    [JsonIgnore] public DispatchKind DispatchedKind { get; set; } = DispatchKind.None;
    [JsonIgnore] public int DispatchedQueueIndex { get; set; } = -1;
    [JsonIgnore] public int SendAttempts { get; set; }
    [JsonIgnore] public int BlockedAttempts { get; set; }
    [JsonIgnore] public DateTime RetryAfter { get; set; } = DateTime.MinValue;
    [JsonIgnore] public bool Sending { get; set; }

    // Compatibility shims for lightweight property inspection / single-slot helpers
    [JsonIgnore] public bool SentThisCycle { get; set; }

    public void Normalize()
    {
        PromptQueue ??= new();
        if (PromptQueue.Count == 0 && (!string.IsNullOrWhiteSpace(LegacyPrompt) || (LegacyAttachments is { Count: > 0 })))
        {
            string migrated = (LegacyPrompt ?? "").Trim();
            if (!string.Equals(migrated, "/Continue", StringComparison.OrdinalIgnoreCase) && migrated.Length > 0)
            {
                MultiPromptEnabled = true;
                PromptQueue.Add(new QueuedPromptItem
                {
                    Text = migrated,
                    Attachments = LegacyAttachments != null
                        ? LegacyAttachments.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToList()
                        : new(),
                });
            }
        }
        LegacyPrompt = null;
        LegacyAttachments = null;

        if (PromptQueue.Count > MaxPromptItems)
            PromptQueue = PromptQueue.Take(MaxPromptItems).ToList();
        foreach (var item in PromptQueue)
            item.Attachments ??= new();

        if (MultiPromptEnabled && PromptQueue.Count == 0)
            PromptQueue.Add(new QueuedPromptItem());
        if (!QuotaContinueEnabled && !MultiPromptEnabled)
            QuotaContinueEnabled = true;

        ActivePromptIndex = PromptQueue.Count == 0 ? 0 : Math.Clamp(ActivePromptIndex, 0, PromptQueue.Count - 1);
    }

    public QueuedPromptItem EnsureActivePromptItem()
    {
        PromptQueue ??= new();
        if (PromptQueue.Count == 0) PromptQueue.Add(new QueuedPromptItem());
        ActivePromptIndex = Math.Clamp(ActivePromptIndex, 0, PromptQueue.Count - 1);
        return PromptQueue[ActivePromptIndex];
    }

    [JsonIgnore]
    public int NextPendingIndex
    {
        get
        {
            if (!MultiPromptEnabled || PromptQueue == null) return -1;
            for (int i = 0; i < PromptQueue.Count; i++)
            {
                if (PromptQueue[i].State != PromptItemState.Completed)
                    return i;
            }
            return -1;
        }
    }

    /// <summary>Index of the next prompt still waiting to be sent (Pending only); skips already dispatched/running steps.</summary>
    [JsonIgnore]
    public int NextUnsentIndex
    {
        get
        {
            if (!MultiPromptEnabled || PromptQueue == null) return -1;
            for (int i = 0; i < PromptQueue.Count; i++)
            {
                if (PromptQueue[i].State == PromptItemState.Pending)
                    return i;
            }
            return -1;
        }
    }

    [JsonIgnore]
    public bool HasPendingPrompts => NextPendingIndex >= 0;

    /// <summary>True when this slot relies solely on built-in quota continuation (no custom prompt steps).</summary>
    [JsonIgnore]
    public bool HasBuiltinContinuePending =>
        QuotaContinueEnabled && !Completed && (!MultiPromptEnabled || PromptQueue == null || PromptQueue.Count == 0);

    [JsonIgnore]
    public bool HasAnyCompletedPrompt => PromptQueue != null && PromptQueue.Any(p => p.State == PromptItemState.Completed);

    [JsonIgnore]
    public bool IsComplete
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ThreadId)) return false;
            if (!QuotaContinueEnabled && !MultiPromptEnabled) return false;
            if (MultiPromptEnabled)
            {
                if (PromptQueue == null || PromptQueue.Count == 0 || PromptQueue.Count > MaxPromptItems)
                    return false;
                if (PromptQueue.Any(p => string.IsNullOrWhiteSpace(p.Text)))
                    return false;
                if (NextPendingIndex < 0)
                    return false;
            }
            return true;
        }
    }

    public string ComposePromptMessage(int index)
    {
        if (index < 0 || index >= PromptQueue.Count) return "";
        return PromptQueue[index].ComposeMessage();
    }

    public void ResetRuntime(bool preserveCompletedSteps = true)
    {
        Completed = false;
        LiveStatus = TaskLiveStatus.Idle;
        LastObservedTurnId = null;
        LastHandledCompletedTurnId = null;
        SawActivitySinceArm = false;
        WaitingForContinueAfterLimit = false;
        WaitingForNextPromptAfterLimit = false;
        PendingConfirmTurnId = null;
        PendingConfirmSince = DateTime.MinValue;
        DispatchedWaitingForNewTurn = false;
        DispatchedAt = DateTime.MinValue;
        DispatchedKind = DispatchKind.None;
        DispatchedQueueIndex = -1;
        SendAttempts = 0;
        BlockedAttempts = 0;
        RetryAfter = DateTime.MinValue;
        Sending = false;
        SentThisCycle = false;

        foreach (var item in PromptQueue)
        {
            if (!preserveCompletedSteps || item.State != PromptItemState.Completed)
            {
                item.State = PromptItemState.Pending;
                item.DispatchedTurnId = null;
            }
        }
    }

    public void ResetAllProgress() => ResetRuntime(preserveCompletedSteps: false);

    public ContinueTask CloneForSave()
    {
        var copy = new ContinueTask
        {
            ThreadId = string.IsNullOrWhiteSpace(ThreadId) ? null : ThreadId,
            ThreadName = ThreadName ?? "",
            QuotaContinueEnabled = QuotaContinueEnabled,
            MultiPromptEnabled = MultiPromptEnabled,
            PromptQueue = PromptQueue != null
                ? PromptQueue.Take(MaxPromptItems).Select(p => p.CloneForSave()).ToList()
                : new(),
        };
        copy.Normalize();
        return copy;
    }
}
