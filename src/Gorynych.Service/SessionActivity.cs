using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

/// <summary>Live aggregate activity, independent of history and individual prompt responses.</summary>
internal sealed class SessionActivity(string epoch, Action<JsonObject>? changed = null)
{
    readonly Lock gate = new();
    int work;
    string native = "idle";
    string state = "idle";
    JsonArray? background;
    JsonArray? backgroundKnown;
    long revision;

    public JsonObject Snapshot()
    {
        lock (gate) return SnapshotLocked();
    }

    JsonObject SnapshotLocked() => new() { ["state"] = state, ["epoch"] = epoch, ["revision"] = revision, ["background"] = background?.DeepClone(), ["backgroundKnown"] = backgroundKnown?.DeepClone() };

    public void ReportKnownBackground(BackgroundWorkSnapshot? tasks, bool clearComplete = false)
    {
        JsonObject? snapshot = null;
        var next = tasks?.ToJson();
        lock (gate)
        {
            if (!JsonNode.DeepEquals(backgroundKnown, next) || clearComplete && background is not null)
            {
                backgroundKnown = next;
                if (clearComplete) background = null;
                revision++;
                snapshot = SnapshotLocked();
            }
        }
        if (snapshot is not null) changed?.Invoke(snapshot);
    }

    // Observations must not keep an unloaded adapter connection alive.
    WeakReference<JsonRpcConnection>? scheduleRoute;

    /// <summary>Replaces the live background snapshot; null means it is unavailable.</summary>
    public void ReportBackground(BackgroundWorkSnapshot? tasks, bool clearKnown = false, JsonRpcConnection? source = null)
    {
        JsonObject? snapshot = null;
        var next = tasks?.ToJson();
        lock (gate)
        {
            scheduleRoute = source is not null && next?.Any(item => JsonNode.DeepEquals(item?["type"], "_claude/scheduled")) == true
                ? new(source) : null;
            if (!JsonNode.DeepEquals(background, next) || clearKnown && backgroundKnown is not null)
            {
                background = next;
                if (clearKnown) backgroundKnown = null;
                revision++;
                snapshot = SnapshotLocked();
            }
        }
        if (snapshot is not null) changed?.Invoke(snapshot);
    }

    WeakReference<JsonRpcConnection>? ompAsyncRoute;

    // OMP exposes job starts in tool results but has no live inventory over
    // ACP v1. Keep a prompt-scoped observation, never a resource hold.
    internal void ObserveOmpJob(JsonRpcConnection source, JsonObject update)
    {
        if (update["rawOutput"] is not JsonObject output || output["details"] is not JsonObject details ||
            details["async"] is not JsonObject job || !JsonNode.DeepEquals(job["state"], "running") ||
            job["jobId"] is not JsonValue id || !id.TryGetValue<string>(out var value) || string.IsNullOrWhiteSpace(value)) return;
        lock (gate) if (work > 0) ompAsyncRoute = new(source);
    }

    internal ContinuationEvidence Continuation(string agent, JsonRpcConnection source)
    {
        lock (gate)
        {
            if (state == "requires_action") return ContinuationEvidence.Input;
            var evidence = background?.Count > 0 || backgroundKnown?.Count > 0
                ? ContinuationEvidence.Background : ContinuationEvidence.Unknown;
            if (agent == "claude-acp" && background is not null &&
                scheduleRoute?.TryGetTarget(out var scheduled) == true && scheduled == source)
                evidence |= ContinuationEvidence.Schedule;
            if (agent == "omp" && ompAsyncRoute?.TryGetTarget(out var omp) == true && omp == source)
                evidence |= ContinuationEvidence.OmpAsync;
            return evidence;
        }
    }

    public void Begin() => Change(() => { if (work++ == 0) ompAsyncRoute = null; });
    public void End() => Change(() => { if (work > 0) work--; });

    /// <summary>Only an authoritative adapter observation may declare the whole workflow blocked.</summary>
    public void Report(string value)
    {
        if (value is "running" or "idle" or "requires_action") Change(() => native = value);
    }

    void Change(Action update)
    {
        JsonObject? snapshot = null;
        lock (gate)
        {
            update();
            var next = native == "requires_action" ? native : work > 0 || native == "running" ? "running" : "idle";
            if (next != state)
            {
                state = next;
                revision++;
                snapshot = SnapshotLocked();
            }
        }
        // Never call the conductor under this lock: listing takes the store lock before reading us.
        // Concurrent publishers may arrive out of order; clients reconcile by epoch and revision.
        if (snapshot is not null) changed?.Invoke(snapshot);
    }
}
