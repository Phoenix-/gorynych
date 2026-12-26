using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeHybridStorageTests
{
    // One stopped Codex tool + Steer fixture per directory. Mutate disposable
    // SQLite backups only. A preview is never a committed continuation.
    [TestMethod]
    public void HybridPredecessorSurvivesRebindingWithoutGrantingAContinuation()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_HYBRID_COPIES") is not { Length: > 0 } paths)
        {
            Assert.Inconclusive("Set GORYNYCH_HYBRID_COPIES to the stopped capture directories.");
            return;
        }
        foreach (var directory in paths.Split(Path.PathSeparator))
            CheckCopy(directory);
    }

    static void CheckCopy(string directory)
    {
        var path = Path.Combine(TestDirs.New(), "copy.db");
        NativeScope scope;
        using (var original = StorageDatabase.OpenReadOnly(Path.Combine(directory, "capture.db")))
        using (var target = StorageDatabase.Open(path))
        {
            original.BackupDatabase(target);
            using var cmd = target.CreateCommand();
            cmd.CommandText = "SELECT adapter,root FROM native_checkpoints";
            using var row = cmd.ExecuteReader();
            Assert.IsTrue(row.Read());
            scope = new(row.GetString(0), row.GetString(1));
            Assert.AreEqual("codex-acp", scope.Adapter);
            Assert.IsFalse(row.Read());
        }

        var store = new SqliteNativeIngressStore(path);
        var previous = SessionFeed.ReadDialogue(scope, store)!;
        Assert.IsNotNull(previous);
        Assert.IsTrue(previous.Inputs is [{ Steer: false }, { Steer: true }]);
        var expected = File.ReadAllLines(Path.Combine(directory, "history.jsonl"));
        void CheckHistory(SessionFeed.HistoricalDialogue view)
        {
            Assert.IsNotNull(view);
            Assert.AreEqual(previous.Checkpoint, view.Checkpoint);
            Assert.AreEqual(previous.Digest, view.Digest);
            Assert.AreEqual(expected.Length, view.History.Count);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.AreEqual(scope.Root, view.History[i].Target);
                Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(expected[i]), view.History[i].Patch),
                    $"Historical frame {i}");
            }
        }
        CheckHistory(previous);
        var connection = Guid.NewGuid();
        var first = new NativeRouteChange(scope, store.ReadRoute(scope)?.Token, connection);
        Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(first));
        CheckHistory(SessionFeed.ReadReplacementDialogue(scope, store, first.Token, connection)!);
        var second = new NativeRouteChange(scope, first.Token, connection);
        var cold = new SqliteNativeIngressStore(path);
        Assert.AreEqual(NativeCommitResult.Committed, cold.ChangeRoute(second));
        Assert.IsNull(SessionFeed.ReadReplacementDialogue(scope, store, first.Token, connection));
        Assert.IsNull(SessionFeed.ReadReplacementDialogue(scope, store, second.Token, previous.Checkpoint.Connection));
        CheckHistory(SessionFeed.ReadReplacementDialogue(scope, cold, second.Token, connection)!);
        Assert.IsNull(cold.ReadContinuation(scope));
        Assert.AreEqual(previous.Checkpoint, cold.ReadCheckpoint(scope));

        // A syntactically valid but unrelated echo ID cannot bind a Steer.
        using (var db = StorageDatabase.Open(path))
            StorageDatabase.Execute(db, """
                UPDATE native_dialogue_v1
                SET inputs=json_set(inputs,'$[1].NativeId','unrelated')
                """);
        Assert.IsNotNull(store.ReadVerifiedView(scope));
        Assert.IsNull(SessionFeed.ReadDialogue(scope, store));
        Assert.IsNull(SessionFeed.ReadReplacementDialogue(scope, cold, second.Token, connection));
        Assert.AreEqual(previous.Checkpoint, cold.ReadCheckpoint(scope));
    }
}
