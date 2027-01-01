using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // One workspace, one named pipe and a private service directory.
    // Rollback tests can restore an offline copy before the ordinary service starts.
    sealed partial class ProcessLab(string name, string home, string root, string? entry = null, string? cwd = null,
        string dataFolder = "service") : IAsyncDisposable
    {
        internal readonly string Pipe = "gyn207-" + Guid.NewGuid().ToString("N");
        internal readonly string Data = Directory.CreateDirectory(Path.Combine(home, dataFolder)).FullName;
        internal readonly string Workspace = cwd ?? Directory.CreateDirectory(Path.Combine(home, "workspace")).FullName;
        internal readonly string Root = root;
        internal bool ScriptedPeers { get; init; }
        internal string? Recording { get; init; }
        internal string? TreeRecording { get; init; }
        internal string[] OtherRoots { get; init; } = [];
        internal string[] PilotWriters { get; set; } = [];
        internal string[] PilotViewers { get; set; } = [];
        internal string[] PeerPins { get; set; } = [];
        readonly string exe = Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_EXE") ?? BridgeTests.ServiceExe();
        internal string? CatalogServiceCopy { get; set; }
        Process? service;
        Task<string>? stderr;
        string? slot;
        bool detached, ordinary;
        readonly HashSet<string> hosts = new(StringComparer.Ordinal);

        internal async Task CheckHostAsync(ProcessReader reader, int expected, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            JsonNode status;
            JsonArray attached;
            while (true)
            {
                status = (await reader.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), timeout.Token))!;
                var catalog = status["agents"]!.AsArray();
                if (ordinary)
                    Assert.IsFalse(catalog.Any(agent => (string?)agent!["name"] != name &&
                        agent?["hosts"] is JsonArray { Count: > 0 }));
                var selected = ordinary || SecondAdapterHome is not null
                    ? catalog.Single(agent => (string?)agent!["name"] == name) : catalog.Single();
                attached = selected!["hosts"]!.AsArray();
                if (attached.Count > 0) break;
                await Task.Delay(50, timeout.Token);
            }
            if (service is not null) Assert.AreEqual(service.Id, (int?)status["processId"]);
            var host = attached.Single()!;
            Assert.IsTrue((bool)host["current"]!);
            Assert.AreNotEqual((int?)status["processId"], (int?)host["processId"]);
            slot = (string)host["slot"]!;
            Assert.IsTrue(HostNames.IsHeld(Pipe, name, slot, Data));
            hosts.Add((string)host["hostId"]!);
            Assert.HasCount(expected, hosts);
            Console.WriteLine($"service={status["processId"]} host={host["processId"]} slot={slot}");
        }

        internal ProcessStartInfo Command(string command, string mode, string? scope = null)
        {
            string[] args = [command, "--pipe", Pipe, "--data", Data, "--agents", name, "--default-agent", name,
                "--hosts", "on", "--upstream-acp-v2", name, "--no-peers", "--no-channel",
                $"--{name}-executable", entry ?? ClaudeHeadlessTests.FakeClaude()];
            if (mode == OrdinaryFixture)
                Assert.IsNull(entry, "A rollback rehearsal can only open the synthetic adapter.");
            else if (mode == CatalogMode)
            {
                if (entry is not null) Assert.IsTrue(ListOnly);
                args = [command, "--pipe", Pipe, "--data", Data];
            }
            else args = [.. args, "--native-test-mode", mode];
            var binary = mode == OrdinaryFixture ? Environment.GetEnvironmentVariable("GORYNYCH_TEST_ORDINARY_EXE") ?? exe : exe;
            if (mode == CatalogMode && CatalogServiceCopy is { } copy)
            {
                Assert.IsNull(entry, "The in-place upgrade test can only open the synthetic adapter.");
                binary = copy;
            }
            var info = new ProcessStartInfo(binary, args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
                RedirectStandardInput = command == "acp", RedirectStandardOutput = command == "acp",
            };
            if (mode == OrdinaryFixture)
            {
                Assert.IsTrue(File.Exists(Path.Combine(home, "pilot.json")));
                info.Environment["GORYNYCH_TEST_REQUIRE_ISOLATION"] = "1";
            }
            if (mode is "read" or "continue" or "read-many")
            {
                info.ArgumentList.Add("--native-test-root");
                info.ArgumentList.Add(Root);
                if (mode == "read-many")
                    foreach (var selected in OtherRoots)
                    {
                        info.ArgumentList.Add("--native-test-root");
                        info.ArgumentList.Add(selected);
                    }
            }
            if (mode == "pilot")
            {
                if (command == "serve")
                    foreach (var pin in PeerPins)
                    {
                        info.ArgumentList.Add("--native-test-peer-pin");
                        info.ArgumentList.Add(pin);
                    }
                foreach (var id in PilotViewers)
                {
                    info.ArgumentList.Add("--native-test-root");
                    info.ArgumentList.Add(id);
                }
                foreach (var id in PilotWriters)
                {
                    info.ArgumentList.Add("--native-test-write-root");
                    info.ArgumentList.Add(id);
                }
            }
            if (command == "acp")
            {
                info.ArgumentList.Add("--agent");
                info.ArgumentList.Add(scope ?? name);
            }
            if (entry is null)
            {
                // UpstreamAdapter checks for a native executable. This fake never runs it.
                var tool = Path.Combine(home, TestDirs.Exe(name.Split('-')[0]));
                if (!File.Exists(tool)) File.WriteAllText(tool, "");
                info.Environment["PATH"] = home + Path.PathSeparator + info.Environment["PATH"];
                info.Environment["GORYNYCH_TEST_NATIVE_FIXTURE"] = home;
                if (mode == CatalogMode)
                {
                    info.Environment["GORYNYCH_TEST_REQUIRE_ISOLATION"] = "1";
                    if (SecondAdapterHome is not null)
                        info.Environment["GORYNYCH_TEST_NATIVE_SECOND"] = SecondAdapterHome;
                }
                if (ScriptedPeers) info.Environment["GORYNYCH_TEST_NATIVE_PEERS_EXE"] = exe;
                info.Environment["GORYNYCH_TEST_NATIVE_RECORDING"] = Recording;
                info.Environment["GORYNYCH_TEST_NATIVE_TREE_RECORDING"] = TreeRecording;
            }
            return info;
        }

        internal async Task<int> StartAsync(string mode, CancellationToken ct)
        {
            Assert.IsNull(service);
            ordinary = mode == OrdinaryFixture;
            service = Process.Start(Command("serve", mode))!;
            detached = false;
            stderr = service.StandardError.ReadToEndAsync();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(35));
            while (!service.HasExited)
            {
                await using var ready = await ServicePipe.ConnectAsync(Pipe, TimeSpan.FromMilliseconds(300), timeout.Token);
                if (ready is not null) return service.Id;
            }
            throw new AssertFailedException($"Service quit on startup ({service.ExitCode}): {await stderr}");
        }

        internal async Task StopAsync(bool restart)
        {
            if (service is null) return;
            var status = restart ? await AcpBridge.RestartAsync(Pipe, true, TimeSpan.FromSeconds(10), false)
                : await AcpBridge.ShutdownAsync(Pipe);
            Assert.AreEqual(0, status, "stop");
            await service.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreEqual(0, service.ExitCode, await stderr!);
            service.Dispose();
            service = null;
            detached = restart;
            if (slot is null) return;
            if (restart) Assert.IsTrue(HostNames.IsHeld(Pipe, name, slot, Data));
            else await LinkHarness.Until(() => !HostNames.IsHeld(Pipe, name, slot, Data), "isolated host exited", 20000);
        }

        // Stop only the service process that this fixture started and
        // identified over its own pipe. Leave its adapter host running.
        internal async Task CrashServiceAsync()
        {
            Assert.IsNull(entry, "Only the scripted adapter may use abrupt termination.");
            Assert.IsNotNull(slot);
            Assert.IsNotNull(service);
            Assert.IsFalse(service.HasExited);
            service.Kill();
            await service.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            service.Dispose();
            service = null;
            detached = true;
            Assert.IsTrue(HostNames.IsHeld(Pipe, name, slot, Data));
        }

        // A bridge can also own the first startup, before a test has a
        // service process handle. Clean up that pipe on failure too.
        internal void ExpectBridgeLaunch() => detached = true;

        internal async Task StopReattachedAsync()
        {
            Assert.IsTrue(detached);
            Assert.AreEqual(0, await AcpBridge.ShutdownAsync(Pipe));
            detached = false;
            if (slot is not null)
                await LinkHarness.Until(() => !HostNames.IsHeld(Pipe, name, slot, Data), "reattached host exited", 20000);
        }

        internal async Task<ProcessReader> ClientAsync(string mode, bool bridge, CancellationToken ct, bool requests = true,
            bool steeringIds = false, string? scope = null, bool expectCatalogArchive = true, bool forms = false)
        {
            var process = bridge ? Process.Start(Command("acp", mode, scope))! : null;
            var pipe = bridge ? null : await ServicePipe.ConnectAsync(Pipe, TimeSpan.FromSeconds(15), ct)
                ?? throw new IOException("No isolated service.");
            var reader = new ProcessReader(process, new JsonRpcConnection(
                pipe ?? process!.StandardOutput.BaseStream, pipe ?? process!.StandardInput.BaseStream, "process client"));
            try
            {
                var capabilities = new JsonObject();
                if (steeringIds) capabilities["_meta"] = new JsonObject { [SteeringId] = true };
                if (forms) capabilities["elicitation"] = new JsonObject { ["form"] = new JsonObject() };
                var response = await reader.Rpc.SendRequestAsync("initialize", new JsonObject
                {
                    ["protocolVersion"] = 2,
                    ["info"] = new JsonObject { ["name"] = "plain-client", ["version"] = "1" },
                    ["capabilities"] = capabilities,
                    ["_meta"] = requests ? null : new JsonObject { [GorynychProtocol.MetaRequests] = false },
                }, ct);
                Assert.AreEqual(2, (int?)response?["protocolVersion"]);
                reader.PromptCaps = response?["capabilities"]?["session"]?["prompt"];
                if (mode == OrdinaryFixture)
                {
                    Assert.AreEqual(true, (bool?)response?["_meta"]?[GorynychProtocol.MetaArchive]);
                    return reader;
                }
                Assert.IsNull(response?["capabilities"]?["_meta"]?[GorynychProtocol.CapPromptReceipt]);
                if (mode == CatalogMode)
                {
                    Assert.IsNull(response?["capabilities"]?["session"]?["mcp"]);
                    Assert.IsNull(response?["capabilities"]?["session"]?["delete"]);
                    if (File.Exists(Path.Combine(home, "settings-enabled")))
                        Assert.IsInstanceOfType<JsonObject>(response?["capabilities"]?["session"]?["title"]);
                    bool? expected = expectCatalogArchive ? true : null;
                    Assert.AreEqual(expected, (bool?)response?["_meta"]?[GorynychProtocol.MetaArchive]);
                    Assert.AreEqual(expected, (bool?)response?["capabilities"]?["_meta"]?[GorynychProtocol.MetaArchive]);
                    Assert.AreEqual(expected, (bool?)response?["capabilities"]?["_meta"]?[GorynychProtocol.MetaSessionsChanged]);
                }
                else Assert.IsNull(response?["_meta"]?[GorynychProtocol.MetaArchive]);
                if (mode is PilotMode or CatalogMode || mode == "new" && steeringIds && !bridge)
                {
                    Assert.AreEqual(true, (bool?)response?["_meta"]?[GorynychProtocol.MetaSteering]?["supported"]);
                    Assert.AreEqual(true, (bool?)response?["capabilities"]?["_meta"]?[GorynychProtocol.MetaSteeringEcho]);
                    Assert.AreEqual(steeringIds, (bool?)response?["_meta"]?[SteeringId] == true);
                }
                else
                {
                    Assert.IsNull(response?["_meta"]?[GorynychProtocol.MetaSteering]);
                    Assert.IsNull(response?["_meta"]?[SteeringId]);
                    Assert.IsNull(response?["capabilities"]?["_meta"]?[GorynychProtocol.MetaSteeringEcho]);
                }
                if (mode != CatalogMode) Assert.IsNull(response?["capabilities"]?["_meta"]?[GorynychProtocol.MetaArchive]);
                return reader;
            }
            catch { await reader.DisposeAsync(); throw; }
        }

        internal async Task ListAsync(ProcessReader reader, CancellationToken ct)
        {
            var result = await reader.Rpc.SendRequestAsync("session/list", new JsonObject { ["cwd"] = Workspace }, ct);
            Assert.AreEqual(1, result?["sessions"]?.AsArray().Count);
            if (entry is null) Assert.AreEqual("same question", (string?)result!["sessions"]![0]!["title"]);
            Assert.IsTrue(result?["sessions"]?.AsArray().Any(s => (string?)s?["sessionId"] == Root) == true,
                "The isolated workspace must be discovered through session/list.");
        }

        internal JsonObject[] Calls(string method) => TestDirs.FakeInputLines(Path.Combine(home, "calls.jsonl"))
            .Select(line => JsonNode.Parse(line)!.AsObject()).Where(r => (string?)r["method"] == method).ToArray();

        internal void CheckDisk(params string[] sentinels)
        {
            Assert.IsFalse(File.Exists(Path.Combine(Data, "settings.json")));
            Assert.IsFalse(File.Exists(RememberedServiceOptions.PathIn(Data)));
            foreach (var name in new[] { "gorynych.db", "gorynych.db-wal", "gorynych.db-shm", "sessions.clean", "mailbox.json" })
                Assert.IsFalse(File.Exists(Path.Combine(Data, name)), name);
            Assert.IsFalse(Directory.Exists(Path.Combine(Data, "reports")));
            Assert.IsFalse(Directory.Exists(Path.Combine(Data, "journal")));
            var remembered = RememberedServiceOptions.Read(Data);
            Assert.IsFalse(remembered.Any(a => a.StartsWith("--native-test-", StringComparison.Ordinal) || a == Root));
            var patterns = sentinels.SelectMany(text =>
                new[] { Encoding.UTF8.GetBytes(text), Encoding.Unicode.GetBytes(text) }).ToArray();
            // After a restart a host keeps its exclusive Unix lock. Even on
            // shutdown a host can still be exiting when no client queried
            // its slot. Only recognize this adapter's exact native lock paths.
            var lockPaths = OperatingSystem.IsWindows() ? null : HostNames.NativeSlots(Data, name)
                .Select(s => UnixFileLock.LockPath(Data, UnixFileLock.HostKey(name, s)))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var file in Directory.EnumerateFiles(Data, "*", SearchOption.AllDirectories))
            {
                // Check journals and their sidecars even for child sessions.
                Assert.IsFalse(Path.GetFileName(file).Contains(".jsonl", StringComparison.OrdinalIgnoreCase), file);
                if (lockPaths?.Contains(file) == true)
                {
                    Assert.AreEqual(0L, new FileInfo(file).Length, file);
                    continue;
                }
                var bytes = ReadAfterShutdown(file);
                foreach (var pattern in patterns)
                    if (bytes.AsSpan().IndexOf(pattern) >= 0) Assert.Fail($"Found transcript in {file}");
            }
        }

        // The service can exit just as a separate host flushes its last
        // log record. Require the complete log, including that final line.
        internal static byte[] ReadAfterShutdown(string file)
        {
            var until = Environment.TickCount64 + 5000;
            while (true)
            {
                try { return File.ReadAllBytes(file); }
                catch (IOException ex) when (OperatingSystem.IsWindows() &&
                    (ex.HResult & 0xffff) is 32 or 33 && Path.GetExtension(file) == ".log" &&
                    Environment.TickCount64 < until)
                {
                    Thread.Sleep(20);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (detached && await AcpBridge.ShutdownAsync(Pipe) != 0 && entry is null &&
                slot is not null && HostNames.IsHeld(Pipe, name, slot, Data))
            {
                // A failed assertion can leave only the isolated host.
                // Reattach a read-only service so it can shut the host down.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                try
                {
                    await StartAsync("read", timeout.Token);
                    await using var control = await ClientAsync("read", false, timeout.Token);
                    await CheckHostAsync(control, hosts.Count, timeout.Token);
                }
                catch (Exception e) { Console.WriteLine($"Cleanup reattachment failed: {e.Message}"); }
            }
            if (service is not { } running) return;
            try
            {
                if (!running.HasExited) await AcpBridge.ShutdownAsync(Pipe);
                if (!running.WaitForExit(5000)) running.Kill();
                Console.WriteLine(await stderr!);
            }
            finally { running.Dispose(); }
        }
    }

    sealed class ProcessReader : IAsyncDisposable
    {
        internal JsonNode? PromptCaps;
        readonly Process? process;
        readonly Task<string>? errors;
        internal Task<string>? BridgeErrors => errors;
        internal long BridgePeak => process?.PeakWorkingSet64 ?? 0;
        internal readonly JsonRpcConnection Rpc;
        internal readonly ConcurrentQueue<JsonObject> ListChanges = new();
        internal readonly ConcurrentQueue<(string Address, JsonObject Update)> Routed = new();
        internal IEnumerable<JsonObject> Rows => Routed.Select(r => r.Update);
        internal ProcessReader(Process? process, JsonRpcConnection rpc)
        {
            this.process = process;
            errors = process?.StandardError.ReadToEndAsync();
            Rpc = rpc;
            Rpc.NotificationHandler = (method, p) =>
            {
                if (method == GorynychProtocol.MethodSessionsChanged && p is JsonObject change)
                    ListChanges.Enqueue(change);
                if (method == "session/update" && p?["update"] is JsonObject row)
                    Routed.Enqueue(((string?)p["sessionId"] ?? "", row));
                return Task.CompletedTask;
            };
            Rpc.Start();
        }
        internal Task Resume(string root, CancellationToken ct) =>
            Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
        internal Task WaitForTurn(CancellationToken ct) =>
            LinkHarness.Until(() => Rows.Any(TurnEnd), "completed native turn", 90000).WaitAsync(ct);
        // A live bridge can automatically start a replacement service.
        // Let a test close it before an intentional final shutdown while
        // retaining await using for the error path.
        int disposed;
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            await Rpc.DisposeAsync();
            if (process is null) return;
            if (!process.WaitForExit(5000)) process.Kill();
            Console.WriteLine(await errors!);
            process.Dispose();
        }
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessExternalConversationSurvivesConductorThenHost(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        var source = Path.Combine(home, "source.jsonl");
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllLines(source, [
            """{"sessionUpdate":"user_message","messageId":"first","content":[{"type":"text","text":"same question"}]}""",
            """{"sessionUpdate":"agent_message","messageId":"second","content":[{"type":"text","text":"first answer"}]}""",
        ]);
        Console.WriteLine($"{name} evidence={home}");
        await using var lab = new ProcessLab(name, home, root);
        var services = new HashSet<int>();
        for (int pass = 0; pass < 3; pass++)
        {
            var mode = pass == 0 ? "continue" : "read";
            services.Add(await lab.StartAsync(mode, ct));
            await using (var ordinary = await lab.ClientAsync(mode, bridge: true, ct))
            await using (var direct = await lab.ClientAsync(mode, bridge: false, ct))
            {
                if (pass == 0) await lab.ListAsync(ordinary, ct);
                var readers = new[] { ordinary, direct };
                await Task.WhenAll(readers.Select(client => client.Resume(root, ct)));
                await lab.CheckHostAsync(direct, pass == 2 ? 2 : 1, ct);
                foreach (var reader in readers)
                {
                    Assert.AreEqual(1, reader.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
                    Check(reader);
                    var keyed = Prompt("wrong", root);
                    keyed["idempotencyKey"] = "unowned-key";
                    await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reader.Rpc.SendRequestAsync("session/prompt", keyed, ct));
                    if (pass > 0) await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                        reader.Rpc.SendRequestAsync("session/prompt", Prompt("wrong", root), ct));
                }
                if (pass == 0)
                {
                    var reply = await ordinary.Rpc.SendRequestAsync("session/prompt", Prompt("same question", root), ct);
                    await Task.WhenAll(readers.Select(client => client.WaitForTurn(ct)));
                    foreach (var reader in readers)
                    {
                        Check(reader);
                        var messages = NativeMessages(reader.Rows);
                        Assert.HasCount(4, messages);
                        Assert.AreNotEqual(messages[0].Id, messages[2].Id);
                        Assert.AreEqual((string?)reply?["messageId"], messages[2].Id);
                    }
                }
            }
            await lab.StopAsync(restart: pass == 0);
            // One fresh discovery per service, even with simultaneous readers.
            Assert.HasCount(pass + 1, lab.Calls("session/list"));
            var calls = lab.Calls("session/prompt");
            Assert.HasCount(1, calls);
            Assert.IsNull(calls[0]["params"]!["_meta"]);
            Assert.IsNull(calls[0]["params"]!["idempotencyKey"]);
            Assert.IsEmpty(lab.Calls("session/new"));
            var opens = lab.Calls("session/resume");
            Assert.HasCount(pass + 1, opens);
            Assert.IsTrue(opens.All(o => (string?)o["params"]!["replayFrom"]!["type"] == "start"));
            Assert.AreEqual(pass < 2 ? 1 : 2, opens.Select(r => (int)r["pid"]!).Distinct().Count());
        }
        Assert.HasCount(3, services);
        lab.CheckDisk("same question", "first answer", "reply-");

        void Check(ProcessReader reader)
        {
            var expected = File.ReadLines(source).Select(l => JsonNode.Parse(l)!.AsObject());
            CollectionAssert.AreEqual(NativeMessages(expected, false), NativeMessages(reader.Rows, false));
        }
    }
}
