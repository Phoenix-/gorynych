using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // All three services and the scripted adapter belong to this invocation.
    // Restore into a new directory. Neither copy ever becomes the pilot store.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativePilotRollbackRestoresAStoppedStoreAfterNewInputs(string name)
    {
        const string control = "stored";
        const string before = "before pilot", key = "retained-key";
        const string during = "pilot input", correction = "pilot correction";
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var pilot = sample.Prepare(name);
        string Fixture(string file) => Path.Combine(sample.Home, file);
        string[] roots = [sample.First, sample.Second];
        ProcessLab Control(string stage) => new(name, Fixture(stage), roots[0], cwd: pilot.Workspace)
        {
            StoredFixture = sample.Home,
        };
        await using var original = Control("original");
        await using var restored = Control("restore");
        var receipts = new Dictionary<string, string>();
        Assert.AreNotEqual(original.Pipe, pilot.Pipe);
        Assert.AreNotEqual(restored.Pipe, pilot.Pipe);
        await original.StartAsync(control, ct);
        await using (var client = await original.ClientAsync(control, true, ct))
        {
            await OpenAsync(client, "original");
            await original.CheckHostAsync(client, 1, ct);
            foreach (var root in roots)
            {
                receipts[root] = await SubmitAsync(client, root);
                await EndedAsync(client, root);
            }
            Save(client, "original-live");
        }
        await StopAsync(original);
        Assert.HasCount(2, pilot.Calls("session/prompt"));
        var image = Fixture("backup");
        Assert.IsTrue(SessionStorage.HasCleanMarker(original.Data));
        CopyStoppedStore(original.Data, image);
        CheckCopy(original.Data, image);
        Console.WriteLine($"Backup verified, {StoreFiles(image).Length} files, {roots.Length} roots.");

        File.WriteAllText(Fixture("steering"), "ack-first");
        File.WriteAllText(Fixture("await-cancel"), sample.First);
        await pilot.StartAsync(PilotMode, ct);
        await using (var client = await pilot.ClientAsync(PilotMode, true, ct))
        {
            await OpenAsync(client, "pilot");
            await pilot.CheckHostAsync(client, 1, ct);
            foreach (var root in roots)
            {
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => SubmitAsync(client, root));
                await PilotSend(client, root, ct, during);
                if (root == sample.First)
                {
                    await LinkHarness.Until(() => PilotRunning(client, root), "pilot foreground").WaitAsync(ct);
                    var reply = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, PilotSteer(root, correction), ct);
                    Assert.AreEqual("injected", (string?)reply?["outcome"]);
                }
                await EndedAsync(client, root);
            }
            Save(client, "pilot-live");
        }
        await StopAsync(pilot);
        pilot.CheckDisk(before, during, correction, key);
        CheckCopy(original.Data, image);
        Assert.HasCount(4, pilot.Calls("session/prompt"));
        Assert.HasCount(1, pilot.Calls(GorynychProtocol.MethodSteering));
        var native = File.ReadAllBytes(Fixture("pilot-events.jsonl"));
        foreach (var root in roots)
            CollectionAssert.AreEqual(new[] { before, during }, pilot.Calls("session/prompt")
                .Where(r => (string?)r["params"]?["sessionId"] == root)
                .Select(r => (string)r["params"]!["prompt"]![0]!["text"]!).ToArray());

        CopyStoppedStore(image, restored.Data);
        CheckCopy(image, restored.Data);
        await restored.StartAsync(control, ct);
        await using (var client = await restored.ClientAsync(control, true, ct))
        {
            await OpenAsync(client, "restore");
            await restored.CheckHostAsync(client, 1, ct);
            foreach (var root in roots)
                Assert.AreEqual(receipts[root], await SubmitAsync(client, root));
            await using var again = await restored.ClientAsync(control, true, ct);
            await OpenAsync(again, "verified");
            Save(client, "restore-live");
        }
        await StopAsync(restored);
        Assert.IsTrue(native.SequenceEqual(File.ReadAllBytes(Fixture("pilot-events.jsonl"))));
        Assert.HasCount(4, pilot.Calls("session/prompt"));
        Assert.HasCount(1, pilot.Calls(GorynychProtocol.MethodSteering));
        Assert.IsEmpty(pilot.Calls("session/new"));
        Assert.IsEmpty(pilot.Calls("session/cancel"));
        CheckCopy(original.Data, image);
        foreach (var root in roots)
            Assert.AreEqual(3, pilot.Calls("session/resume").Count(c => (string?)c["params"]?["sessionId"] == root));
        Console.WriteLine("Restored both service receipts with no additional native input.");

        async Task<string> SubmitAsync(ProcessReader client, string root)
        {
            var reply = await client.Rpc.SendRequestAsync("session/prompt", Keyed(root, key, before), ct);
            return (string)reply!["messageId"]!;
        }

        Task EndedAsync(ProcessReader client, string root) =>
            LinkHarness.Until(() => client.Routed.Any(r => r.Address == root && TurnEnd(r.Update)),
                "addressed answer", 20000).WaitAsync(ct);

        void Save(ProcessReader client, string phase)
        {
            File.WriteAllLines(Fixture(phase + ".jsonl"), client.Routed.Select(r => new JsonObject
            {
                ["sessionId"] = r.Address, ["update"] = r.Update.DeepClone(),
            }.ToJsonString()));
        }

        async Task OpenAsync(ProcessReader client, string phase)
        {
            var listed = await client.Rpc.SendRequestAsync("session/list", new JsonObject { ["cwd"] = pilot.Workspace }, ct);
            foreach (var root in roots)
                Assert.IsTrue(listed!["sessions"]!.AsArray().Any(s => (string?)s?["sessionId"] == root), phase);
            foreach (var root in roots) await client.Resume(root, ct);
            // The first reader on a restored journal receives the saved
            // prefix and a marker immediately. Let its background open
            // append the adapter's newer turns. A second reader on the
            // same host must then receive all of them before its marker.
            if (phase == "restore")
                foreach (var root in roots)
                {
                    var tail = Expected(root)[^1];
                    await LinkHarness.Until(() => NativeMessages(client.Routed.Where(r => r.Address == root)
                        .Select(r => r.Update), trim: false).Contains(tail), "restored native tail", 15000).WaitAsync(ct);
                }
            Save(client, phase + "-open");
            foreach (var root in roots)
            {
                var history = client.Routed.Where(r => r.Address == root).Select(r => r.Update).ToArray();
                Assert.AreEqual(1, history.Count(r => (string?)r["sessionUpdate"] == "replay_complete"), phase);
                var end = Array.FindIndex(history, r => (string?)r["sessionUpdate"] == "replay_complete");
                var expected = Expected(root);
                var actual = NativeMessages(history, trim: false);
                var prefix = NativeMessages(history[..end], trim: false);
                if (phase == "restore")
                {
                    Assert.HasCount(4, prefix);
                    CollectionAssert.AreEqual(prefix, actual[..prefix.Length]);
                    CollectionAssert.AreEqual(expected[prefix.Length..], NativeMessages(history[(end + 1)..], trim: false));
                }
                else Assert.IsEmpty(NativeMessages(history[(end + 1)..]));
                Console.WriteLine($"{phase} {root} expected={expected.Length} messages={actual.Length}");
                CollectionAssert.AreEqual(expected.Select(m => (m.Kind, m.Text)).ToArray(),
                    actual.Select(m => (m.Kind, m.Text)).ToArray(), phase);
                if (phase == "pilot") CollectionAssert.AreEqual(expected, actual);
            }
        }

        (string Kind, string Id, string Text)[] Expected(string root) =>
            NativeMessages(File.ReadLines(Fixture("pilot-events.jsonl")).Select(line => JsonNode.Parse(line)!)
                .Where(e => (string?)e["sessionId"] == root).Select(e => e["update"]!.AsObject()), trim: false);

        async Task StopAsync(ProcessLab lab)
        {
            await lab.StopAsync(false);
            await using (var unexpected = await ServicePipe.ConnectAsync(lab.Pipe, TimeSpan.FromMilliseconds(500), ct))
                if (unexpected is null) return;
            await AcpBridge.ShutdownAsync(lab.Pipe);
            Assert.Fail("Test service still accepts connections after shutdown.");
        }
    }

    static string[] StoreFiles(string dir) => Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
        .Select(p => Path.GetRelativePath(dir, p)).Order(StringComparer.Ordinal).ToArray();

    static void CopyStoppedStore(string source, string destination)
    {
        Assert.IsTrue(File.Exists(Path.Combine(source, "gorynych.db")));
        Assert.IsTrue(Directory.Exists(Path.Combine(source, "journal")));
        Directory.CreateDirectory(destination);
        Assert.IsEmpty(Directory.EnumerateFileSystemEntries(destination));
        // Even the disposable service tokens stay in an owner-only folder.
        if (DataFolder.Protect(destination) is { Failed: true } failed) Assert.Fail(failed.Said);
        foreach (var name in StoreFiles(source))
        {
            var path = Path.Combine(destination, name);
            Assert.IsFalse(File.GetAttributes(Path.Combine(source, name)).HasFlag(FileAttributes.ReparsePoint));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Protect writes the Windows ACL marker. Compare that file
            // with the source as well, without replacing the new marker.
            if (name != DataFolder.ClosedFile || !File.Exists(path)) File.Copy(Path.Combine(source, name), path);
        }
    }

    static void CheckCopy(string source, string destination)
    {
        var files = StoreFiles(source);
        CollectionAssert.AreEqual(files, StoreFiles(destination));
        foreach (var name in files)
            Assert.IsTrue(File.ReadAllBytes(Path.Combine(source, name)).SequenceEqual(
                File.ReadAllBytes(Path.Combine(destination, name))), name);
    }
}
