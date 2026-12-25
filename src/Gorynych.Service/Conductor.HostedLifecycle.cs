using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    // Private ACP v2 experiment. Only self-contained text Steers participate.
    // The host application supplies an authenticated local actor, never the client.
    const string HostedPrefix = "acp-steer-";
    internal const string PendingCapability = "gorynych/pendingSteering";
    internal const string PendingList = "_gorynych/pendingSteering";
    internal const string PendingDismiss = "_gorynych/dismissSteering";

    internal bool OffersPending(ClientConnection client) =>
        options.HostedSteeringQueue != null && options.HostedActor?.Invoke(client) is { Length: > 0 };

    static InputChat? HostedChat(SessionRecord record) =>
        record.HostedInputIncarnation is { } id && id.StartsWith(HostedPrefix, StringComparison.Ordinal)
            ? new(record.SessionId, record.SessionId, id) : null;

    // BeginDrain is recorded only after a positive native delete. A crash can
    // leave the old catalogue row in place, or a new incarnation may own its ID.
    void RecoverClosingInputs()
    {
        if (options.HostedSteeringQueue is not { } queue) return;
        foreach (var chat in queue.ClosingChats(HostedPrefix))
        {
            if (chat.Root != chat.Session) continue;
            if (store.Get(chat.Session) is { Deleted: false } old && HostedChat(old) == chat)
            {
                Forget(Feed(chat.Session), old, tombstone: false, durable: true);
                store.FlushDurable();
            }
            Track(Task.Run(() => FinishClosingInputAsync(chat, cleanupStop.Token)));
        }
    }

    async Task FinishClosingInputAsync(InputChat chat, CancellationToken ct)
    {
        var queue = options.HostedSteeringQueue!;
        await queue.DrainAsync(chat, ct);
        queue.Retire(chat);
    }

    static JsonRpcException InvalidPending(string message) => new(JsonRpcException.InvalidParams, message);

    async Task<(InputChat Chat, string Actor)> PendingContextAsync(ClientConnection client, string session,
        bool enroll, CancellationToken ct)
    {
        if (!client.PendingEnabled || options.HostedSteeringQueue is not { } queue ||
            options.HostedActor?.Invoke(client) is not { Length: > 0 } actor || client.Rpc.IsClosed ||
            !feeds.TryGetValue(session, out var feed)) throw NotFound(session);
        await feed.LifeGate.WaitAsync(ct);
        try
        {
            if (feed.Retired || feed.OpenedReadOnly || !feed.Clients().Contains(client) ||
                store.Get(session) is not { Deleted: false, Agent: "claude-acp", PendingSpawn: false } record)
                throw NotFound(session);
            if (enroll && record.HostedInputIncarnation == null)
            {
                record = store.Update(session, record.Agent, r =>
                    r.HostedInputIncarnation ??= HostedPrefix + Guid.NewGuid().ToString("N"), durable: true)
                    ?? throw NotFound(session);
            }
            var chat = HostedChat(record) ?? throw NotFound(session);
            if (enroll) store.FlushDurable();
            if (queue.IsClosing(chat)) throw NotFound(session);
            return (chat, actor);
        }
        finally { feed.LifeGate.Release(); }
    }

    internal async Task<JsonNode> PendingAsync(ClientConnection client, string session, JsonRpcRequest request, CancellationToken ct)
    {
        var listing = request.Method == PendingList;
        var (chat, actor) = await PendingContextAsync(client, session, listing, ct);
        var queue = options.HostedSteeringQueue!;
        if (!listing)
        {
            if (request.Params?["confirmed"] is not JsonValue flag || !flag.TryGetValue<bool>(out var yes) || !yes ||
                UpdateMetadata.Text(request.Params?["confirmation"]) is not { } token ||
                UpdateMetadata.Text(request.Params?["id"]) is not { } id ||
                !client.ConfirmPending(chat, actor, queue, id, token))
                throw InvalidPending("Confirmation is missing or stale. Refresh pending steering.");
        }

        var view = HostedPending.Restore(queue, chat, actor);
        var handles = new Dictionary<string, (string Id, HostedPending.Dismissal Action)>();
        var entries = new JsonArray();
        foreach (var row in view.Ordered)
        {
            var item = new JsonObject
            {
                ["id"] = row.Id, ["state"] = row.State.ToString(),
                ["prompt"] = JsonNode.Parse(row.Envelope)!["prompt"]!.DeepClone()
            };
            if (row.Confirmation is { } action)
            {
                var token = Guid.NewGuid().ToString("N");
                handles.Add(token, (row.Id, action));
                item["confirmation"] = token;
            }
            entries.Add((JsonNode)item);
        }
        client.ReplaceConfirmations(handles);
        return new JsonObject { ["incarnation"] = chat.Incarnation, ["items"] = entries };
    }

    internal async Task<JsonNode?> SubmitPendingAsync(ClientConnection client, JsonRpcRequest request,
        AcpSteering.Request steer, JsonNode? value, CancellationToken ct)
    {
        if (value is not JsonObject key || UpdateMetadata.Text(key["id"]) is not { Length: > 0 and <= 128 } id ||
            string.IsNullOrWhiteSpace(id) || id.Contains('\0') || !steer.PromptRequired || steer.PromptId != null ||
            steer.Prompt.Any(b => b is not TextContent) || request.Params?["prompt"] is not JsonArray blocks ||
            blocks.Any(b => b is not JsonObject text || UpdateMetadata.Text(text["text"]) is null ||
                text.Any(p => p.Key is not ("type" or "text"))) ||
            !steer.Prompt.OfType<TextContent>().Any(b => !string.IsNullOrWhiteSpace(b.Text)))
            throw InvalidPending("Expected an insert-only text Steer with a pending ID.");
        var (chat, actor) = await PendingContextAsync(client, steer.SessionId, false, ct);
        if (UpdateMetadata.Text(key["incarnation"]) != chat.Incarnation) throw NotFound(chat.Session);
        var queue = options.HostedSteeringQueue!;
        var envelope = new JsonObject { ["sessionId"] = chat.Session, ["prompt"] = blocks.DeepClone() };
        var row = queue.Set(chat, id, actor, InputKind.Steering, envelope.ToJsonString())
            ?? throw InvalidPending("Pending ID unavailable.");
        var sent = await TryDispatchHostedAsync(queue, chat, row.Revision, row.Kind, actor, client, request.Sequence, ct);
        if (sent?.Steering is not { } result)
            throw InvalidPending("No new dispatch. Refresh pending steering.");
        if (result.Outcome == InsertOutcome.Injected) return AcpSteering.Result(AcpSteering.Injected);
        if (result.Outcome == InsertOutcome.StartedNewTurn) return AcpSteering.Result(AcpSteering.StartedNewTurn);
        if (result.Outcome is InsertOutcome.PromptRequired or InsertOutcome.Refused)
        {
            queue.Remove(chat, row.Revision);
            if (result.Outcome == InsertOutcome.PromptRequired) return AcpSteering.PromptRequiredResult();
        }
        throw result.Error ?? InvalidPending("Steering outcome unresolved. Refresh pending steering.");
    }
}
