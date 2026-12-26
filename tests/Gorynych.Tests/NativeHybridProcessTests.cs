using System.Diagnostics;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeHybridProcessTests
{
    // Use the real host bindings from the completed experiment. Start a new
    // diagnostic attachment on a disposable backup, before its first pair.
    [TestMethod, DoNotParallelize]
    public async Task NativeHybridCrashAfterCommitBeforeAcknowledgement()
    {
        const string worker = "GORYNYCH_HYBRID_CRASH_WORKER";
        if (Environment.GetEnvironmentVariable("GORYNYCH_HYBRID_RESTART_COPY") is not { Length: > 0 } directory)
        {
            Assert.Inconclusive("Set GORYNYCH_HYBRID_RESTART_COPY to the stopped two-replacement fixture.");
            return;
        }
        var original = Path.Combine(directory, "capture.db");
        var selected = Environment.GetEnvironmentVariable(worker);
        var dir = selected == null ? TestDirs.New() :
            Path.Combine(Path.GetTempPath(), "gorynych-tests", Guid.ParseExact(selected, "N").ToString("N"));
        var path = Path.Combine(dir, "copy.db");
        NativeScope scope;
        using (var db = StorageDatabase.OpenReadOnly(original))
        {
            if (selected == null)
            {
                using var copy = StorageDatabase.Open(path);
                db.BackupDatabase(copy);
                StorageDatabase.Execute(copy, "DROP TABLE native_hybrid_v1");
            }
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT adapter,root FROM native_hybrid_v1";
            using var row = cmd.ExecuteReader();
            Assert.IsTrue(row.Read());
            scope = new(row.GetString(0), row.GetString(1));
            Assert.IsFalse(row.Read());
        }

        var snapshot = new SqliteNativeIngressStore(original).ReadHybrid(scope)!;
        Assert.IsNotNull(snapshot);
        var store = new SqliteNativeIngressStore(path);
        if (selected != null)
        {
            var owner = store.ReadRoute(scope)!.Value;
            Assert.AreEqual(NativeCommitResult.Committed, store.CommitHybrid(scope, owner.Token, snapshot));
            await Task.Delay(TimeSpan.FromSeconds(60));
            Assert.Fail("Worker survived until acknowledgement");
            return;
        }

        var route = new NativeRouteChange(scope, store.ReadRoute(scope)?.Token, snapshot.First.After.Connection);
        Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(route));
        Assert.IsNull(store.ReadHybrid(scope));
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, TestDirs.Exe("Gorynych.Tests")),
            ["--filter", $"FullyQualifiedName~{nameof(NativeHybridCrashAfterCommitBeforeAcknowledgement)}"])
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = dir
        };
        info.Environment[worker] = Path.GetFileName(dir);
        info.Environment["GORYNYCH_HYBRID_RESTART_COPY"] = Path.GetFullPath(directory);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var child = Process.Start(info)!;
        try
        {
            // The parent observes only committed data, never a reply from the writer.
            while (store.ReadHybrid(scope) == null)
            {
                Assert.IsFalse(child.HasExited, "Writer exited before commit");
                await Task.Delay(30, limit.Token);
            }
            Assert.IsFalse(child.HasExited);
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync();
        }

        var reopened = new SqliteNativeIngressStore(path);
        Assert.AreEqual(NativeCommitResult.Unchanged, reopened.CommitHybrid(scope, route.Token, snapshot));
        var restored = reopened.ReadHybrid(scope)!;
        Assert.AreEqual(snapshot.First.Binding, restored.First.Binding);
        Assert.AreEqual(snapshot.Second.Binding, restored.Second.Binding);
        Assert.AreEqual(snapshot.First.End, restored.First.End);
        Assert.AreEqual(restored.First.End, restored.Second.After);
        Assert.AreEqual(snapshot.Second.End, restored.Second.End);
        Assert.AreEqual(snapshot.Preview.Previous.Checkpoint, reopened.ReadCheckpoint(scope));
    }
}
