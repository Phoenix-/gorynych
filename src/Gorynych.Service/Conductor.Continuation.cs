using System.Text.Json.Nodes;

namespace Gorynych.Service;

// Persist only bounded evidence on a delivery claim. Never copy a tool result,
// command, schedule prompt, mailbox message or other session's identity.
[Flags]
internal enum ContinuationEvidence
{
    Unknown = 0, QueueEmpty = 1, Queued = 2, Schedule = 4, Background = 8,
    OmpAsync = 16, Held = 32, Input = 64, Stopped = 128
}

internal static class ContinuationSummary
{
    internal static string State(this ContinuationEvidence evidence)
    {
        if ((evidence & (ContinuationEvidence.Held | ContinuationEvidence.Input | ContinuationEvidence.Stopped)) != 0)
            return "unknown";
        if (evidence.HasFlag(ContinuationEvidence.Queued)) return "pending";
        if (evidence.HasFlag(ContinuationEvidence.Schedule)) return "armed";
        // No current harness provides a complete negative inventory across all producers.
        return "unknown";
    }

    internal static JsonObject Diagnostic(this ContinuationEvidence evidence) => new()
    {
        ["scope"] = "session_only", ["state"] = evidence.State(),
        ["backgroundObserved"] = evidence.HasFlag(ContinuationEvidence.Background),
        ["mailbox"] = evidence.HasFlag(ContinuationEvidence.QueueEmpty) ? "none" :
            evidence.HasFlag(ContinuationEvidence.Queued) ? "pending" : "unknown",
        ["scheduleObserved"] = evidence.HasFlag(ContinuationEvidence.Schedule),
        ["ompAsyncObserved"] = evidence.HasFlag(ContinuationEvidence.OmpAsync),
        ["restriction"] = evidence.HasFlag(ContinuationEvidence.Held) ? "held" :
            evidence.HasFlag(ContinuationEvidence.Stopped) ? "stopped" :
            evidence.HasFlag(ContinuationEvidence.Input) ? "requires_action" : null
    };

    internal static string Guidance(this ContinuationEvidence evidence)
    {
        var state = evidence.State();
        var reason = evidence.HasFlag(ContinuationEvidence.Held) ? "Delivery is held. Respect the stop." :
            evidence.HasFlag(ContinuationEvidence.Stopped) ? "The adapter is unavailable for delivery." :
            evidence.HasFlag(ContinuationEvidence.Input) ? "The child needs input." :
            state == "pending" ? "A message is queued for a new turn." :
            state == "armed" ? "Claude reported a scheduled wake." :
            evidence.HasFlag(ContinuationEvidence.Background) ? "Background work alone may never wake the child." :
            "No automatic follow-up is confirmed.";
        var omp = evidence.HasFlag(ContinuationEvidence.OmpAsync)
            ? " OMP reported an async job during the last observed prompt. Late results may wait for new input." : "";
        return $"Child session continuation at report preparation: {state}. {reason}{omp} " +
            "This is session-wide. If work remains, check who will handle the specific result before waiting or prompting again. ";
    }
}

public sealed partial class Conductor
{
    internal ContinuationEvidence ObserveContinuation(string child)
    {
        try
        {
            if (store.Get(child) is not { Deleted: false } record) return ContinuationEvidence.Unknown;
            if (record.Hold is not null) return ContinuationEvidence.Held;
            if (Draining || IsStopping(record.Agent)) return ContinuationEvidence.Stopped;
            var head = ReadManagedQueue(child, 1).FirstOrDefault();
            var evidence = head is null ? ContinuationEvidence.QueueEmpty : ContinuationEvidence.Unknown;
            if (head is not null && (bool?)head["started"] != true && (string?)head["delivery"] == "queue" &&
                head["machineOrigin"] is null && (string?)head["sender"] is { } sender &&
                !NeedsLocalMailboxConsent(sender, child, head))
                evidence |= ContinuationEvidence.Queued;
            if (agents.TryGetValue(record.Agent, out var host) && feeds.TryGetValue(child, out var feed) && !feed.Retired)
                evidence |= host.OnCurrentRoute(child, null, link =>
                {
                    if (feed.ReadOnly is not null || feed.OpenedReadOnly) return ContinuationEvidence.Input;
                    return feed.Activity.Continuation(record.Agent, link.Rpc);
                }, ContinuationEvidence.Unknown);
            if (store.Get(child) is not { Deleted: false } current || current.Agent != record.Agent)
                return ContinuationEvidence.Unknown;
            if (current.Hold is not null) return ContinuationEvidence.Held;
            if (evidence.HasFlag(ContinuationEvidence.Queued) &&
                (ReadManagedQueue(child, 1).FirstOrDefault() is not { } latest ||
                 (long?)latest["sequence"] != (long?)head!["sequence"] || (bool?)latest["started"] == true))
                return ContinuationEvidence.Unknown;
            return evidence;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException or KeyNotFoundException)
        {
            // An optional diagnostic must not block delivery.
            return ContinuationEvidence.Unknown;
        }
    }
}
