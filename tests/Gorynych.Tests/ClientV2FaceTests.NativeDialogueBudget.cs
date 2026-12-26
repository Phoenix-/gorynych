using System.Text.Json.Nodes;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    static SqliteNativeIngressStore BudgetStore(string path) => new(path, 1024 * 1024, 128 * 1024, 128 * 1024);

    static async Task CheckDialoguePressure(string path, NativeScope scope, NativeIngress ingress,
        SessionFeed feed, AgentHost.NativeWriter writer, CancellationToken ct)
    {
        var store = BudgetStore(path);
        var saved = store.ReadDialogueData(scope)!;
        var checkpoint = store.ReadCheckpoint(scope)!.Value;
        var token = store.ReadRoute(scope)!.Value.Token;
        long Count(string table)
        {
            using var db = StorageDatabase.OpenReadOnly(path);
            return (long)StorageDatabase.Scalar(db, $"SELECT count(*) FROM {table}")!;
        }
        var old = new NativeEnduranceTests.Producer(store, "neighbor", 0);
        old.Turn(0, new JsonObject { ["text"] = new string('a', 128 * 1024) });
        Assert.IsTrue(old.Flush(store));
        var current = new NativeEnduranceTests.Producer(store, "neighbor", 1);
        Assert.AreEqual(1L, Count("native_retired_views"));

        var large = new SqliteNativeIngressStore.DialogueData(new string('x', 540 * 1024), "oversized");
        Assert.IsFalse(store.SaveDialogueData(scope, token, checkpoint, "stale", large));
        Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() =>
            store.SaveDialogueData(scope, token, checkpoint, saved.Digest, large));
        Assert.AreEqual(1L, Count("native_retired_views"));
        Assert.AreEqual(3L, Count("native_retired_patches"));
        Assert.AreEqual(saved, BudgetStore(path).ReadDialogueData(scope));
        Assert.AreEqual(checkpoint, SessionFeed.ReadDialogue(scope, BudgetStore(path))!.Checkpoint);

        current.Turn(1, new JsonObject { ["text"] = new string('b', 288 * 1024) });
        Assert.IsTrue(current.Flush(store));
        Assert.AreEqual(0L, Count("native_retired_views"));
        Assert.AreEqual(checkpoint, SessionFeed.ReadDialogue(scope, BudgetStore(path))!.Checkpoint);

        // Only a different root advances. The old inputs cannot certify a new checkpoint.
        ingress.Append(new("other", null, new JsonObject { ["sessionUpdate"] = "usage_update" }));
        Assert.AreEqual(NativeCommitResult.Committed, await writer.ReceiveAsync(ct));
        Assert.IsNull(SessionFeed.ReadDialogue(scope, store));
        Assert.IsFalse(store.SaveDialogueData(scope, token, checkpoint, saved.Digest, large));
        Assert.IsTrue(await writer.SaveDialogueAsync(feed, ct));
        var latest = SessionFeed.ReadDialogue(scope, BudgetStore(path))!;
        Assert.AreEqual(checkpoint.Position + 1, latest.Checkpoint.Position);
        var after = store.ReadDialogueData(scope)!;
        Assert.AreNotEqual(saved.Digest, after.Digest);
        var route = new NativeRouteChange(scope, token, Guid.NewGuid());
        Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(route));
        Assert.IsFalse(store.SaveDialogueData(scope, token, latest.Checkpoint, after.Digest, large));
        Assert.IsFalse(store.SaveDialogueData(scope, route.Token, latest.Checkpoint, after.Digest, large));
        Assert.AreEqual(after, store.ReadDialogueData(scope));
        Assert.AreEqual(latest.Checkpoint, SessionFeed.ReadDialogue(scope, BudgetStore(path))!.Checkpoint);
    }
}
