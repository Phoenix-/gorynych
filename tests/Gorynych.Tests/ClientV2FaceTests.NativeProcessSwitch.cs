using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Test harness selector only. Omit the experimental switches from the
    // old and restored service and never run this exercise on a real CLI.
    const string OrdinaryFixture = "ordinary-scripted";

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessSwitchReturnsToAnIndependentBackup(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var pilot = sample.Prepare(name);
        await using var before = new ProcessLab(name, sample.Home, sample.First, dataFolder: "ordinary");
        var backup = Path.Combine(sample.Home, "backup");
        var restored = Path.Combine(sample.Home, "restore");
        var native = Path.Combine(sample.Home, "pilot-events.jsonl");
        string[] roots = [sample.First, sample.Second];
        string[] titles = ["Amber", "Blue"];
        var letters = new[] { "first pilot submission", "second pilot submission" };
        var baseline = File.ReadAllBytes(native);

        await before.StartAsync(OrdinaryFixture, ct);
        await using (var editor = await before.ClientAsync(OrdinaryFixture, true, ct))
        {
            await OpenOrdinary(editor);
            await before.CheckHostAsync(editor, 1, ct);
            for (int i = 0; i < roots.Length; i++)
                await WaitOrdinary(editor, roots[i], titles[i] + " reply 1");
        }
        await before.StopAsync(false);
        await Vacant(before);
        Assert.IsTrue(SessionStorage.HasCleanMarker(before.Data));
        Assert.IsTrue(Directory.EnumerateFiles(before.Data, "*.jsonl", SearchOption.AllDirectories).Any());
        CollectionAssert.AreEqual(baseline, File.ReadAllBytes(native));

        // Keep real SQLite state outside the two selected roots. A fresh
        // service directory has no authority to release a hold or replay a
        // delivery with an unknown outcome.
        var db = Path.Combine(before.Data, "gorynych.db");
        var mailbox = new MailboxStore(db);
        mailbox.Accept("unknown", sample.First, sample.Watch, "Unconfirmed before switching");
        mailbox.MarkStarted("unknown", sample.Watch);
        Assert.IsTrue(mailbox.MarkFailed("unknown", sample.Watch, "Lost acknowledgement", uncertain: true));
        var pending = mailbox.Accept("waiting", sample.Second, sample.Watch, "Waiting on hold");
        var hold = new SessionHold
        {
            Owner = "user", Since = DateTimeOffset.UtcNow, Sequence = (long)pending["sequence"]!, NoticesCaptured = true,
        };
        new SessionStore(db).Update(sample.Watch, name, r => r.Hold = hold, durable: true);
        var original = Manifest(before.Data);
        CopyChecked(before.Data, backup, original);
        Assert.IsEmpty(Directory.EnumerateFileSystemEntries(pilot.Data));
        Assert.AreNotEqual(before.Pipe, pilot.Pipe);
        pilot.PilotViewers = [];
        await pilot.StartAsync(PilotMode, ct);
        await using (var editor = await pilot.ClientAsync(PilotMode, true, ct))
        {
            var list = await editor.Rpc.SendRequestAsync("session/list", new JsonObject { ["cwd"] = pilot.Workspace }, ct);
            CollectionAssert.AreEquivalent(roots, list!["sessions"]!.AsArray().Select(s => (string)s!["sessionId"]!).ToArray());
            foreach (var id in roots) await editor.Resume(id, ct);
            await pilot.CheckHostAsync(editor, 1, ct);
            CollectionAssert.AreEqual(baseline, File.ReadAllBytes(native));
            for (int i = 0; i < roots.Length; i++)
            {
                var id = await PilotSend(editor, roots[i], ct, letters[i]);
                Assert.AreEqual("input-2", id);
                await PilotWait(editor, roots[i], titles[i] + " reply 2", ct);
            }
        }
        await pilot.StopAsync(false);
        await Vacant(pilot);
        var advanced = File.ReadAllBytes(native);
        Assert.IsTrue(advanced.Length > baseline.Length && advanced.AsSpan().StartsWith(baseline));
        pilot.CheckDisk(letters);
        CollectionAssert.AreEqual(original, Manifest(before.Data));
        CollectionAssert.AreEqual(original, Manifest(backup));

        // Restore into a new directory. Running the old service will mutate
        // its own copy, so neither the original nor the backup is opened.
        CopyChecked(backup, restored, original);
        await using var after = new ProcessLab(name, sample.Home, sample.First, dataFolder: "restore");
        Assert.AreNotEqual(pilot.Pipe, after.Pipe);
        var restoredDb = Path.Combine(after.Data, "gorynych.db");
        CheckMail();
        await after.StartAsync(OrdinaryFixture, ct);
        await using (var editor = await after.ClientAsync(OrdinaryFixture, true, ct))
        {
            await OpenOrdinary(editor);
            await after.CheckHostAsync(editor, 1, ct);
            for (int i = 0; i < roots.Length; i++)
            {
                await WaitOrdinary(editor, roots[i], titles[i] + " reply 2");
                var actual = NativeMessages(editor.Routed.Where(e => e.Address == roots[i]).Select(e => e.Update), trim: false);
                CollectionAssert.AreEqual(new[]
                {
                    ("user_message", "input-1", "same question"),
                    ("agent_message", "answer-1", titles[i] + " reply 1"),
                    ("user_message", "input-2", letters[i]),
                    ("agent_message", "answer-2", titles[i] + " reply 2"),
                }, actual.ToArray());
            }
        }
        await after.StopAsync(false);
        await Vacant(after);
        CheckMail();
        CollectionAssert.AreEqual(advanced, File.ReadAllBytes(native));
        CollectionAssert.AreEqual(original, Manifest(before.Data));
        CollectionAssert.AreEqual(original, Manifest(backup));
        var prompts = after.Calls("session/prompt");
        CollectionAssert.AreEqual(roots, prompts.Select(p => (string)p["params"]!["sessionId"]!).ToArray());
        CollectionAssert.AreEqual(letters, prompts.Select(p => (string)p["params"]!["prompt"]![0]!["text"]!).ToArray());
        Assert.IsEmpty(after.Calls(GorynychProtocol.MethodSteering));
        Assert.IsEmpty(after.Calls("session/cancel"));

        void CheckMail()
        {
            var box = new MailboxStore(restoredDb);
            Assert.AreEqual(true, (bool?)box.Find("unknown")!["handoffUncertain"]);
            var deferred = box.Read(sample.Watch, 0, 5, pendingOnly: true).Single();
            Assert.AreEqual("waiting", (string?)deferred["id"]);
            Assert.IsNull(deferred["started"]);
            var retained = new SessionStore(restoredDb).Get(sample.Watch)!.Hold;
            Assert.IsNotNull(retained);
            Assert.AreEqual("user", retained.Owner);
            Assert.AreEqual(hold.Since, retained.Since);
            Assert.AreEqual(hold.Sequence, retained.Sequence);
        }

        async Task WaitOrdinary(ProcessReader editor, string root, string answer)
        {
            // The ordinary projection can use an empty header and chunks.
            var rows = editor.Routed.Where(e => e.Address == root).Select(e => e.Update);
            try
            {
                await LinkHarness.Until(() => NativeMessages(rows, trim: false)
                    .Any(m => m.Kind == "agent_message" && m.Text == answer), "restored " + answer, 10000).WaitAsync(ct);
            }
            catch
            {
                Console.WriteLine($"Expected {answer}, got {string.Join(", ", NativeMessages(rows, trim: false))}");
                throw;
            }
        }

        async Task OpenOrdinary(ProcessReader editor)
        {
            await editor.Rpc.SendRequestAsync("session/list", new JsonObject { ["cwd"] = pilot.Workspace }, ct);
            foreach (var id in roots) await editor.Resume(id, ct);
        }

        async Task Vacant(ProcessLab lab)
        {
            await using var surprise = await ServicePipe.ConnectAsync(lab.Pipe, TimeSpan.FromMilliseconds(300), ct);
            Assert.IsNull(surprise, "A reconnecting bridge relaunched a stopped service.");
        }

        static string[] Manifest(string path) => Directory.GetFiles(path, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(path, f) + "=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))))
            .Order(StringComparer.Ordinal).ToArray();

        static void CopyChecked(string source, string destination, string[] expected)
        {
            Assert.IsFalse(Directory.Exists(destination));
            Directory.CreateDirectory(destination);
            foreach (var path in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var file = Path.Combine(destination, Path.GetRelativePath(source, path));
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.Copy(path, file);
            }
            CollectionAssert.AreEqual(expected, Manifest(destination));
        }
    }
}
