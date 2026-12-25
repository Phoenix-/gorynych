using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

public sealed partial class SessionJournal
{
    internal static readonly TimeSpan PromptReceiptRetention = TimeSpan.FromHours(24);
    const int RecentPromptReceiptCapacity = 4096;
    string PromptReceiptPath => path + ".prompt-receipts.json";

    internal enum PromptReceiptState { Pending, Handed, Cancelled }

    internal readonly record struct PromptReceipt(string MessageId, PromptReceiptState State, bool Existing,
        DispatchExecution? Dispatch = null, NativeSteerId? Native = null, SteerConsumption? Consumption = null)
    {
        public bool Accepted => State is PromptReceiptState.Handed or PromptReceiptState.Cancelled;
    }

    /// <summary>Reserves a fresh message ID or reports the state of a prior reservation.</summary>
    internal PromptReceipt ReservePromptReceipt(string key, DateTimeOffset now)
    {
        lock (gate)
        {
            using var held = JournalLock();
            var receipts = ReadPromptReceipts();
            var expired = receipts.Where(item =>
                now - DateTimeOffset.FromUnixTimeMilliseconds(item.Value!["updatedAt"]!.GetValue<long>()) > PromptReceiptRetention).ToArray();
            if (expired.Length != 0)
            {
                var retained = Load(held).Select(TryParse)
                    .Where(row => UpdateMetadata.Text(row?["sessionUpdate"]) is "user_message" or "user_message_chunk")
                    .Select(row => UpdateMetadata.Text(row?["messageId"])).OfType<string>().ToHashSet(StringComparer.Ordinal);
                foreach (var item in expired)
                    if (!retained.Contains(item.Value!["messageId"]!.GetValue<string>())) receipts.Remove(item.Key);
            }
            if (receipts[key] is JsonObject known)
            {
                var state = ReceiptState(known);
                var timestamp = now.ToUnixTimeMilliseconds();
                if (timestamp > known["updatedAt"]!.GetValue<long>())
                {
                    // A client that loses this response needs the receipt throughout
                    // its reconnect and retry window, even if the message was trimmed.
                    known["updatedAt"] = timestamp;
                    WritePromptReceipts(receipts);
                }
                return ExistingReceipt(key, known, state);
            }

            if (receipts.Count >= (long)maxEntries + RecentPromptReceiptCapacity)
                throw new JsonRpcException(JsonRpcException.InternalError, "The session's keyed prompt receipt capacity is exhausted.");
            var messageId = SessionFeed.NewMessageId();
            receipts[key] = new JsonObject
            {
                ["messageId"] = messageId, ["state"] = nameof(PromptReceiptState.Pending), ["updatedAt"] = now.ToUnixTimeMilliseconds(),
            };
            WritePromptReceipts(receipts);
            return new PromptReceipt(messageId, PromptReceiptState.Pending, Existing: false);
        }
    }

    static PromptReceipt ExistingReceipt(string key, JsonObject row, PromptReceiptState state)
    {
        var id = row["messageId"]!.GetValue<string>();
        if (state != PromptReceiptState.Handed || !key.StartsWith("steer:", StringComparison.Ordinal))
            return new(id, state, true);
        var native = ReadNative(row);
        var consumption = native is not null && row["consumption"] is JsonObject fact &&
            UpdateMetadata.Text(fact["source"]) is { Length: > 0 } source &&
            UpdateMetadata.Text(fact["evidenceId"]) is { Length: > 0 } evidence
            ? new SteerConsumption(source, evidence) : null;
        return new(id, state, true, ReadDispatch(row["dispatch"]), native, consumption);
    }

    static NativeSteerId? ReadNative(JsonObject row) =>
        row["native"] is JsonObject native &&
        UpdateMetadata.Text(native["adapter"]) is { Length: > 0 } adapter &&
        UpdateMetadata.Text(native["sessionId"]) is { Length: > 0 } session &&
        UpdateMetadata.Text(native["messageId"]) is { Length: > 0 } message && !string.IsNullOrWhiteSpace(message)
            ? new(adapter, session, message) : null;

    // Replay must not reserve a key, refresh retention or resolve ambiguous IDs.
    static (string Key, JsonObject Row)? UniqueSteer(JsonObject receipts, NativeSteerId native)
    {
        (string, JsonObject)? match = null;
        foreach (var (key, node) in receipts)
        {
            if (!key.StartsWith("steer:", StringComparison.Ordinal) || node is not JsonObject row ||
                ReceiptState(row) != PromptReceiptState.Handed || ReadNative(row) != native) continue;
            if (match is not null) return null;
            match = (key, row);
        }
        return match;
    }

    // Resolve a replay batch against one receipt snapshot. Repeated chunks
    // of the same input share one result. Child routes need their own proof.
    internal IReadOnlyDictionary<string, PromptReceipt> ReadSteerEvidence(NativeScope scope,
        IEnumerable<NativeSessionUpdate> history)
    {
        var ids = history.Where(r => r.SessionId == scope.Root && r.OwnerSessionId is null &&
                UpdateMetadata.Text(r.Update["sessionUpdate"]) is "user_message" or "user_message_chunk")
            .Select(r => UpdateMetadata.Text(r.Update["messageId"])).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return ReadScopedSteers(scope, ids);
    }

    internal IReadOnlyDictionary<string, PromptReceipt> ReadScopedSteers(NativeScope scope, HashSet<string>? ids = null)
    {
        var matches = new Dictionary<string, PromptReceipt>(StringComparer.Ordinal);
        if (ids is { Count: 0 }) return matches;
        JsonObject receipts;
        lock (gate)
        {
            using var held = JournalLock();
            receipts = ReadPromptReceipts();
        }
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, node) in receipts)
        {
            if (!key.StartsWith("steer:", StringComparison.Ordinal) || node is not JsonObject row ||
                ReceiptState(row) != PromptReceiptState.Handed || ReadNative(row) is not { } native ||
                native.Adapter != scope.Adapter || native.SessionId != scope.Root || ids?.Contains(native.MessageId) == false) continue;
            if (!matches.TryAdd(native.MessageId, ExistingReceipt(key, row, PromptReceiptState.Handed)))
                ambiguous.Add(native.MessageId);
        }
        foreach (var id in ambiguous) matches.Remove(id);
        return matches;
    }

    // Only a trusted, explicit consumption event may call this. Neither an
    // injected response nor the appearance of a user row is such an event.
    internal bool TryRecordSteerConsumption(string messageId, NativeSteerId native, SteerConsumption fact)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fact.Source);
        ArgumentException.ThrowIfNullOrWhiteSpace(fact.EvidenceId);
        lock (gate)
        {
            using var held = JournalLock();
            var receipts = ReadPromptReceipts();
            if (UniqueSteer(receipts, native) is not { } match ||
                UpdateMetadata.Text(match.Row["messageId"]) != messageId) return false;
            if (match.Row.ContainsKey("consumption"))
                return ExistingReceipt(match.Key, match.Row, PromptReceiptState.Handed).Consumption == fact;
            match.Row["consumption"] = new JsonObject { ["source"] = fact.Source, ["evidenceId"] = fact.EvidenceId };
            WritePromptReceipts(receipts);
            return true;
        }
    }

    // An old or incomplete binding cannot establish ownership. Keep the
    // receipt authoritative for deduplication even without this evidence.
    static DispatchExecution? ReadDispatch(JsonNode? node)
    {
        if (node is not JsonObject row ||
            !Guid.TryParseExact(UpdateMetadata.Text(row["executionId"]), "D", out var id) || id == Guid.Empty ||
            UpdateMetadata.Text(row["promptId"]) is not { Length: > 0 } prompt ||
            UpdateMetadata.Text(row["promptMessageId"]) is not { Length: > 0 } message) return null;
        return new(id, prompt, message);
    }

    // Refresh before appending and finalize after dispatch or a known cancellation.
    // A stale owner never edits a reservation made for a newer attempt at the same key.
    internal void UpdatePromptReceipt(string key, string messageId, DateTimeOffset now, PromptReceiptState state,
        DispatchExecution? dispatch = null, NativeSteerId? native = null)
    {
        if ((dispatch is not null || native is not null) && (state != PromptReceiptState.Handed || !key.StartsWith("steer:", StringComparison.Ordinal)))
            throw new ArgumentException("Only a handed insert-only receipt can record dispatch.", nameof(dispatch));
        lock (gate)
        {
            using var held = JournalLock();
            var receipts = ReadPromptReceipts();
            if (receipts[key] is not JsonObject row || UpdateMetadata.Text(row["messageId"]) != messageId ||
                ReceiptState(row) != PromptReceiptState.Pending)
                throw new IOException("The original keyed prompt reservation is no longer pending.");
            row["updatedAt"] = Math.Max(now.ToUnixTimeMilliseconds(), row["updatedAt"]!.GetValue<long>());
            row["state"] = state.ToString();
            row.Remove("handed");
            row.Remove("native");
            row.Remove("consumption");
            if (native is not null)
                row["native"] = new JsonObject
                {
                    ["adapter"] = native.Adapter, ["sessionId"] = native.SessionId, ["messageId"] = native.MessageId,
                };
            row.Remove("dispatch");
            if (dispatch is not null)
                row["dispatch"] = new JsonObject
                {
                    ["executionId"] = dispatch.ExecutionId.ToString("D"),
                    ["promptId"] = dispatch.PromptId,
                    ["promptMessageId"] = dispatch.PromptMessageId,
                };
            WritePromptReceipts(receipts);
        }
    }

    internal void AbandonPromptReceipt(string key, string messageId)
    {
        lock (gate)
        {
            using var held = JournalLock();
            var receipts = ReadPromptReceipts();
            if (receipts[key] is not JsonObject row || UpdateMetadata.Text(row["messageId"]) != messageId ||
                ReceiptState(row) != PromptReceiptState.Pending) return;
            receipts.Remove(key);
            WritePromptReceipts(receipts);
        }
    }

    static PromptReceiptState ReceiptState(JsonObject row) => UpdateMetadata.Text(row["state"]) switch
    {
        nameof(PromptReceiptState.Pending) => PromptReceiptState.Pending,
        nameof(PromptReceiptState.Handed) => PromptReceiptState.Handed,
        nameof(PromptReceiptState.Cancelled) => PromptReceiptState.Cancelled,
        // Earlier 4b builds persisted a single handoff bit.
        null when row["handed"] is JsonValue legacy && legacy.TryGetValue<bool>(out var handed) =>
            handed ? PromptReceiptState.Handed : PromptReceiptState.Pending,
        _ => throw new IOException("Invalid keyed prompt receipt state."),
    };

    JsonObject ReadPromptReceipts()
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(PromptReceiptPath)) as JsonObject
                ?? throw new IOException("Invalid keyed prompt receipts.");
        }
        catch (FileNotFoundException) { return []; }
        catch (System.Text.Json.JsonException e) { throw new IOException("Invalid keyed prompt receipts.", e); }
    }

    void WritePromptReceipts(JsonObject receipts) => AtomicFile.WriteAllText(PromptReceiptPath, receipts.ToJsonString(LineOptions));
}
