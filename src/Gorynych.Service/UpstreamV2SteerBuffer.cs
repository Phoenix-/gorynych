using System.Text.Json.Nodes;

namespace Gorynych.Service;

/// <summary>Holds a Codex v2 steering echo and subsequent projections in their wire order until it can be classified.</summary>
/// <remarks>All calls are serialized by the adapter's projection gate.</remarks>
internal sealed class UpstreamV2SteerBuffer
{
    internal sealed record Steer(string MessageId, JsonArray Blocks)
    {
        public bool Injected { get; set; }
    }

    internal sealed class Candidate(string nativeId, List<Steer> matches)
    {
        public string NativeId { get; } = nativeId;
        public List<Steer> Matches { get; } = matches;
        public bool HadMatchingPrefix { get; } = matches.Count > 0;
        public int Count { get; set; }
        public bool Sealed { get; set; }
        public bool? Suppress { get; set; }
    }

    readonly List<Steer> steers = [];
    readonly Dictionary<string, Candidate> candidates = new(StringComparer.Ordinal);
    readonly Queue<(string SessionId, UpstreamV2Session.ProjectedUpdate Update, Candidate? Candidate)> pending = new();
    Candidate? lastChunk;
    object? hold;

    public Steer Expect(string messageId, JsonArray blocks)
    {
        if (steers.Count == 64) Remove(steers[0]);
        var steer = new Steer(messageId, blocks);
        steers.Add(steer);
        return steer;
    }

    // Before the reply, any new native user ID could belong to an outstanding request.
    // Once identified, the session's ordinary prompt mapping handles all later chunks.
    public Candidate? OnIdentifiedUpdate(JsonObject update, Func<string, bool> canMatch)
    {
        if (steers.Count == 0 || UpdateMetadata.Text(update["sessionUpdate"]) != "user_message_chunk" ||
            UpdateMetadata.Text(update["messageId"]) is not { Length: > 0 } id) return null;
        if (candidates.TryGetValue(id, out var existing)) return existing;
        if (!canMatch(id) || candidates.Count >= 128) return null;
        return candidates[id] = new Candidate(id, [.. steers]);
    }

    public void OnIdentifiedResult(Steer steer, string? nativeId, Action<string, string> remember)
    {
        if (nativeId is { Length: > 0 })
        {
            remember(nativeId, steer.MessageId);
            if (candidates.TryGetValue(nativeId, out var echo) && echo.Matches.Contains(steer))
                echo.Suppress = true;
        }
        Remove(steer);
        if (steers.Count == 0) candidates.Clear();
    }

    public void OnResult(Steer steer, bool injected, Action<string, string> remember)
    {
        if (!steers.Contains(steer)) return;
        if (injected) steer.Injected = true;
        else Remove(steer);
        foreach (var candidate in candidates.Values) Resolve(candidate, remember);
    }

    public Candidate? OnRootUpdate(JsonObject update, Func<string, bool> canMatch, Action<string, string> remember)
    {
        var kind = UpdateMetadata.Text(update["sessionUpdate"]);
        var nativeId = kind == "user_message_chunk" ? UpdateMetadata.Text(update["messageId"]) : null;

        // A later frame marks the end of a run of chunks that matched all the blocks.
        // Another chunk with that same ID can still prove the run was only a prefix.
        if (lastChunk is { Suppress: null } last && last.NativeId != nativeId &&
            (nativeId is not null || last.Matches.Any(steer => steer.Blocks.Count == last.Count)))
        {
            last.Sealed = true;
            Resolve(last, remember);
            lastChunk = null;
        }

        if (kind == "state_update" && UpdateMetadata.Text(update["state"]) == "idle") FinishTurn(remember);
        if (nativeId is null) return null;
        if (!candidates.TryGetValue(nativeId, out var candidate))
        {
            if (steers.Count == 0 || !canMatch(nativeId) || candidates.Count >= 256) return null;
            var matching = steers.Where(steer => JsonNode.DeepEquals(steer.Blocks[0], update["content"])).ToList();
            candidate = new Candidate(nativeId, matching);
            candidates.Add(nativeId, candidate);
        }
        if (candidate.Suppress is null)
        {
            var content = update["content"];
            candidate.Matches.RemoveAll(steer => candidate.Count >= steer.Blocks.Count ||
                !JsonNode.DeepEquals(steer.Blocks[candidate.Count], content));
            candidate.Count++;
            candidate.Sealed = false;
            lastChunk = candidate;
            Resolve(candidate, remember);
        }
        return candidate.HadMatchingPrefix ? candidate : null;
    }

    public void Enqueue(string sessionId, UpstreamV2Session.ProjectedUpdate update, Candidate? candidate)
    {
        // Keep only the candidate's own user chunks conditional. Projection can also
        // flush a preceding complete agent message when it sees this chunk.
        if (candidate is not null &&
            (UpdateMetadata.Text(update.Update["sessionUpdate"]) != "user_message_chunk" ||
             UpdateMetadata.Text(update.Update["messageId"]) != candidate.NativeId))
            candidate = null;
        pending.Enqueue((sessionId, update, candidate));
        if (pending.Count >= 128) KeepUnresolved();
    }

    // One deadline for the whole blocked queue. Later chunks cannot extend it.
    public object? BeginHold()
    {
        if (pending.Count == 0 || hold is not null) return null;
        return hold = new object();
    }

    public bool ReleaseHold(object token)
    {
        if (!ReferenceEquals(token, hold)) return false;
        KeepUnresolved();
        return true;
    }

    public async Task DrainAsync(Func<string, JsonObject, string?, JsonObject?, Task> send)
    {
        while (pending.TryPeek(out var item) && (item.Candidate is null || item.Candidate.Suppress is not null))
        {
            pending.Dequeue();
            if (item.Candidate?.Suppress != true)
                await send(item.SessionId, item.Update.Update, item.Update.CapturePromptId, item.Update.Native);
        }
        if (pending.Count == 0) hold = null;
    }

    public void FinishTurn(Action<string, string> remember)
    {
        foreach (var candidate in candidates.Values)
        {
            candidate.Sealed = true;
            Resolve(candidate, remember);
        }
        KeepUnresolved();
        steers.Clear();
        candidates.Clear();
        lastChunk = null;
    }

    public void KeepUnresolved()
    {
        foreach (var candidate in candidates.Values)
            candidate.Suppress ??= false;
    }

    void Resolve(Candidate candidate, Action<string, string> remember)
    {
        if (candidate.Suppress is not null) return;
        if (candidate.Matches.Count == 0) { candidate.Suppress = false; return; }
        if (!candidate.Sealed) return;
        if (candidate.Matches.Find(steer => steer.Injected && steer.Blocks.Count == candidate.Count) is { } accepted)
        {
            candidate.Suppress = true;
            remember(candidate.NativeId, accepted.MessageId);
            Remove(accepted);
        }
        else if (!candidate.Matches.Any(steer => steer.Blocks.Count == candidate.Count))
            candidate.Suppress = false;
    }

    void Remove(Steer steer)
    {
        steers.Remove(steer);
        foreach (var candidate in candidates.Values)
        {
            candidate.Matches.Remove(steer);
            if (candidate.Matches.Count == 0) candidate.Suppress ??= false;
        }
    }
}
