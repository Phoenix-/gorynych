using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Gorynych.Service;

[JsonSerializable(typeof(SessionFeed.PublishedInput[]))]
internal partial class DialogueJson : JsonSerializerContext;

internal sealed partial class SessionFeed
{
    internal sealed record HistoricalDialogue(NativeIngress.Cursor Checkpoint, PublishedInput[] Inputs,
        IReadOnlyList<(string Target, JsonObject Patch)> History);

    // Take a historical cut only. Later publication can make this a prefix
    // even without moving the native checkpoint. Never use it to attach live.
    internal async Task<bool> SaveDialogueAsync(NativeScope scope, SqliteNativeIngressStore store,
        Guid token, Func<NativeIngress.Cursor?> published, CancellationToken ct)
    {
        if (scope.Root != SessionId) return false;
        ct.ThrowIfCancellationRequested();
        var expected = store.ReadDialogueData(scope)?.Digest;
        var inputs = nativeInputs;
        if (inputs.Length == 0 || inputs.Any(x => !x.Steer && x.NativeId is null)) return false;
        var view = store.ReadVerifiedView(scope, token);
        if (view?.Base is not { } cut || NativeIngress.RestoreProjection(cut, view.Tail) is not { } rows)
            return false;

        var receipts = Journal.ReadScopedSteers(scope).ToLookup(p => p.Value.MessageId, p => p.Key);
        var frozen = inputs.ToArray();
        for (var i = 0; i < frozen.Length; i++)
        {
            var item = frozen[i];
            if (!item.Steer) continue;
            var matches = receipts[item.Id].Take(2).ToArray();
            if (matches.Length > 1) return false;
            if (matches.Length == 1) frozen[i] = item with { NativeId = matches[0] };
        }
        if (!UniqueBindings(frozen) || !PrepareNativeHistory(scope, rows, frozen, SteerIds(frozen), out _))
            return false;
        var json = JsonSerializer.Serialize(frozen, DialogueJson.Default.PublishedInputArray);
        var digest = DialogueDigest(scope, view.Checkpoint, rows, json);
        await gate.WaitAsync(ct);
        try
        {
            if (Retired || !ReferenceEquals(inputs, nativeInputs) || !view.CoversPublication(published()))
                return false;
        }
        finally { gate.Release(); }
        ct.ThrowIfCancellationRequested();
        return store.SaveDialogueData(scope, token, view.Checkpoint, expected, new(json, digest));
    }

    static Dictionary<string, string> SteerIds(PublishedInput[] inputs) =>
        inputs.Where(x => x.Steer && x.NativeId != null).ToDictionary(x => x.NativeId!, x => x.Id);

    static bool UniqueBindings(PublishedInput[] inputs)
    {
        var native = new HashSet<string>(StringComparer.Ordinal);
        return inputs.All(x => x.NativeId is null || native.Add(x.NativeId) &&
            !inputs.Any(other => other.Id != x.Id && other.Id == x.NativeId));
    }

    // Bind both independently read records to the exact verified graph,
    // including the connection and checkpoint. This is a consistency check.
    static string DialogueDigest(NativeScope scope, NativeIngress.Cursor checkpoint,
        IReadOnlyList<NativeSessionUpdate> rows, string json)
    {
        var graph = NativeRangeProof.Create(NativeRangeProof.Base, checkpoint, rows);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"dialogue-v1/{scope.Adapter}/{graph.Digest}/{json}")));
    }

    internal static HistoricalDialogue? ReadDialogue(NativeScope scope, SqliteNativeIngressStore store)
    {
        if (store.ReadDialogueData(scope) is not { } saved) return null;
        var view = store.ReadVerifiedView(scope);
        if (view?.Base is not { } cut || NativeIngress.RestoreProjection(cut, view.Tail) is not { } rows ||
            DialogueDigest(scope, view.Checkpoint, rows, saved.Json) != saved.Digest) return null;

        try
        {
            var inputs = JsonSerializer.Deserialize(saved.Json, DialogueJson.Default.PublishedInputArray);
            if (inputs is not { Length: > 0 and <= 128 } || !UniqueBindings(inputs)) return null;
            return PrepareNativeHistory(scope, rows, inputs, SteerIds(inputs), out var history)
                ? new(view.Checkpoint, inputs, history) : null;
        }
        catch (JsonException) { return null; }
    }
}
