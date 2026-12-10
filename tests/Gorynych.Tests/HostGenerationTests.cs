using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public sealed class HostGenerationTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task FreshClaudeAndCodexHostsUseTheConductorsPeerTurnReplyGeneration(bool disabled, bool fromSettings)
    {
        var data = TestDirs.New();
        var cwd = TestDirs.New();
        var pipe = "peer-generation-" + Guid.NewGuid().ToString("N");
        string[] args = ["serve", "--pipe", pipe, "--data", data, "--hosts", "on", "--no-channel", "--no-peers"];
        if (fromSettings)
        {
            DataFolder.Claim(data);
            File.WriteAllText(Path.Combine(data, "settings.json"), """{"peerTurnReplies":false}""");
        }
        else if (disabled) args = [.. args, "--no-peer-turn-replies"];
        var start = new ProcessStartInfo(BridgeTests.ServiceExe(), args) { UseShellExecute = false, CreateNoWindow = true };
        var environmentReport = Path.Combine(cwd, "guard-environment.txt");
        start.Environment["GORYNYCH_TEST_ENV_REPORT"] = environmentReport;
        start.Environment["PATH"] = string.Join(Path.PathSeparator,
            InstallHarness("claude", ClaudeHeadlessTests.FakeClaude()),
            InstallHarness("codex", ReportHostProbe.Executable()),
            start.Environment["PATH"]);
        using var service = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = timeout.Token;
        try
        {
            foreach (var adapter in new[] { "claude", "codex" })
            {
                await using var stream = await ServicePipe.ConnectAsync(pipe, TimeSpan.FromSeconds(15), ct);
                Assert.IsNotNull(stream);
                await using var rpc = new JsonRpcConnection(stream, stream, "peer-generation-" + adapter);
                rpc.RequestHandler = (req, _) =>
                {
                    Assert.AreEqual(AcpMethods.Client.SessionRequestPermission, req.Method);
                    Assert.AreEqual("trust-folder", (string?)req.Params?["toolCall"]?["toolCallId"]);
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = "allow" },
                    });
                };
                rpc.Start();
                await rpc.SendRequestAsync(AcpMethods.Agent.Initialize, new JsonObject
                {
                    ["protocolVersion"] = 1, ["clientCapabilities"] = new JsonObject(),
                    ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = adapter },
                }, ct);
                var session = await rpc.SendRequestAsync(AcpMethods.Agent.SessionNew,
                    new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() }, ct);
                var sessionId = (string)session!["sessionId"]!;
                if (adapter == "claude")
                {
                    await LinkHarness.Until(() =>
                    {
                        try { return File.ReadAllText(environmentReport) == "absent"; }
                        catch (IOException) { return false; }
                    }, "the fake adapter reports its environment");
                }
                var status = await rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
                var agent = status!["agents"]!.AsArray().Single(a => (string?)a!["name"] == adapter)!;
                var host = agent["hosts"]!.AsArray().Single(h => h!["sessions"]!.AsArray().Any(s => (string?)s == sessionId))!;
                Assert.IsTrue((bool?)host["current"] == true, host.ToJsonString());
                Assert.AreNotEqual(service.Id, (int?)host["processId"]);
                var flag = disabled ? "--no-peer-turn-replies" : "--peer-turn-replies";
                string[] expected = adapter == "claude" ? [flag, "--no-channel"] : [flag];
                CollectionAssert.AreEqual(expected, host["options"]!.AsArray().Select(v => (string)v!).ToArray());
            }
        }
        finally
        {
            if (!service.HasExited)
            {
                try { await AcpBridge.ShutdownAsync(pipe, waitSeconds: 10); }
                finally
                {
                    if (!service.HasExited) { service.Kill(); await service.WaitForExitAsync(); }
                }
            }
        }
    }

    static string InstallHarness(string name, string source)
    {
        var bin = TestDirs.New();
        foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(source)!))
            File.Copy(path, Path.Combine(bin, Path.GetFileName(path)));
        var stub = Path.Combine(bin, TestDirs.Exe(name));
        File.Copy(source, stub);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return bin;
    }

    [TestMethod]
    public void UpstreamV2ChangesOnlyTheSelectedAdaptersHostGeneration()
    {
        static ServiceOptions ReadOptions(string[] args) => ServiceSettings.FromCommandLine(CommandLine.Parse(args));
        const string claude = "claude-acp";
        const string codex = "codex-acp";
        var off = ReadOptions([]);
        var onlyCodex = ReadOptions(["--upstream-acp-v2", codex]);
        var onlyClaude = ReadOptions(["--upstream-acp-v2", claude]);
        var both = ReadOptions(["--upstream-acp-v2", "codex-acp,claude-acp"]);
        var legacy = ReadOptions(["--upstream-acp-v2"]);
        var noReplies = ReadOptions(["--upstream-acp-v2", "--no-peer-turn-replies"]);
        static HostGeneration Generation(ServiceOptions line, string adapter) =>
            new("same build", [.. line.AdapterArguments(adapter), "upstream:same executable"]);

        CollectionAssert.AreEqual(Array.Empty<string>(), off.AdapterArguments(claude));
        CollectionAssert.AreEqual(Array.Empty<string>(), off.AdapterArguments(codex));
        Assert.IsTrue(Generation(off, claude).Same(Generation(onlyCodex, claude)));
        Assert.IsFalse(Generation(off, codex).Same(Generation(onlyCodex, codex)));
        Assert.IsTrue(Generation(onlyClaude, claude).Same(Generation(both, claude)));
        Assert.IsFalse(Generation(onlyClaude, codex).Same(Generation(both, codex)));
        Assert.IsTrue(Generation(onlyCodex, codex).Same(Generation(both, codex)));
        Assert.IsFalse(Generation(onlyCodex, claude).Same(Generation(both, claude)));

        CollectionAssert.AreEqual(new[] { "--peer-turn-replies", "--upstream-acp-v2" }, legacy.AdapterArguments(claude));
        CollectionAssert.AreEqual(new[] { "--upstream-acp-v2" }, legacy.AdapterArguments(codex));
        CollectionAssert.AreEqual(new[] { "--no-peer-turn-replies", "--upstream-acp-v2" }, noReplies.AdapterArguments(claude));
        CollectionAssert.AreEqual(legacy.AdapterArguments(codex), noReplies.AdapterArguments(codex));
        foreach (var adapter in new[] { claude, codex })
        {
            Assert.IsTrue(Generation(legacy, adapter).Same(Generation(both, adapter)));
            foreach (var service in new[] { off, onlyCodex, onlyClaude, both, noReplies })
            {
                var host = ReadOptions(["host", "--adapter", adapter, .. service.AdapterArguments(adapter)]);
                Assert.AreEqual(service.UpstreamAcpV2.Contains(adapter), host.UpstreamAcpV2.Contains(adapter));
                Assert.IsTrue(Generation(host, adapter).Same(Generation(service, adapter)));
            }
        }
    }

    [TestMethod]
    [DataRow("Gorynych.Service.exe", "Gorynych.Service.dll")]
    [DataRow("Gorynych.Service", "Gorynych.Service.dll")]
    public void OnDisk_UnversionedApphost_ReadsTheMatchingAssembly(string entry, string managed)
    {
        var dir = TestDirs.New();
        var exe = Path.Combine(dir, entry);
        File.WriteAllText(exe, "an apphost without a version resource");
        var assembly = typeof(HostGeneration).Assembly.Location;
        File.Copy(assembly, Path.Combine(dir, managed));

        var disk = HostGeneration.OnDisk(exe);
        var version = FileVersionInfo.GetVersionInfo(assembly).ProductVersion;
        Assert.IsFalse(string.IsNullOrWhiteSpace(version));
        Assert.AreEqual(version, disk.Version);
        Assert.IsNotNull(disk.Build);
        StringAssert.StartsWith(disk.Build, version.Split('+')[0] + "+");
        Assert.IsNull(disk.Unread);
    }

    [TestMethod]
    public void OnDisk_UnversionedApphost_DoesNotBorrowAnUnrelatedAssemblyVersion()
    {
        var dir = TestDirs.New();
        var exe = Path.Combine(dir, TestDirs.Exe("Gorynych.Other"));
        File.WriteAllText(exe, "an apphost without a version resource");
        File.Copy(typeof(HostGeneration).Assembly.Location, Path.Combine(dir, "Gorynych.Service.dll"));

        var disk = HostGeneration.OnDisk(exe);
        Assert.IsNull(disk.Version);
        Assert.IsNotNull(disk.Build);
        StringAssert.StartsWith(disk.Build, "unknown+");
        Assert.IsNull(disk.Unread);
    }
}
