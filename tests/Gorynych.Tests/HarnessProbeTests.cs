using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Adapters.Claude;
using Gorynych.Adapters.Codex;
using Gorynych.Adapters.Dsh;
using Gorynych.Adapters.Kimi;
using Gorynych.Adapters.Omp;

namespace Gorynych.Tests;

/// <summary>Opt-in ACP capability inventory. Never sends a prompt.</summary>
[TestClass]
public sealed class HarnessProbeTests
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);
    sealed record Target(string Name, IAgentAdapter Adapter, string? Version, bool Delete);

    static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Gorynych.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Repository root not found");
    }

    static async Task<string?> VersionAsync(string executable, string cwd)
    {
        try
        {
            using var p = new Process { StartInfo = new ProcessStartInfo(executable)
            {
                WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            } };
            p.StartInfo.ArgumentList.Add("--version");
            if (!p.Start()) return null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                var output = p.StandardOutput.ReadToEndAsync(timeout.Token);
                var error = p.StandardError.ReadToEndAsync(timeout.Token);
                await p.WaitForExitAsync(timeout.Token);
                var line = (await output).Trim(); await error;
                return p.ExitCode == 0 && line is { Length: > 0 and <= 256 } ? line : null;
            }
            finally { if (!p.HasExited) try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException)
        { Console.WriteLine($"version unavailable: {e.Message}"); return null; }
    }

    static async Task<List<Target>> TargetsAsync(string temp)
    {
        var targets = new List<Target>();
        var omp = ExecutableLocator.Find("omp");
        if (omp is not null) targets.Add(new("omp", new OmpAdapter(new OmpAdapterOptions { DataDirectory = Path.Combine(temp, "omp") }), await VersionAsync(omp, temp), false));
        else Console.WriteLine("SKIP omp: not on PATH");
        var kimi = ExecutableLocator.Find("kimi");
        if (kimi is not null) targets.Add(new("kimi", new KimiAdapter(new KimiAdapterOptions { Executable = kimi }), await VersionAsync(kimi, temp), true));
        else Console.WriteLine("SKIP kimi: not on PATH");
        var package = DshAdapter.FindPackage();
        if (package is not null && ExecutableLocator.Find("node") is not null)
        {
            string? version = null;
            try { version = (string?)JsonNode.Parse(File.ReadAllText(Path.Combine(package, "package.json")))?["version"]; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { Console.WriteLine($"dsh version unavailable: {e.Message}"); }
            targets.Add(new("dsh", new DshAdapter(new DshAdapterOptions { Package = package, DataDirectory = Path.Combine(temp, "dsh") }), version, false));
        }
        else Console.WriteLine("SKIP dsh: package or node not on PATH");
        var claude = ExecutableLocator.Find("claude");
        if (claude is not null && !claude.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
            targets.Add(new("claude", new ClaudeAdapter(new ClaudeAdapterOptions { DataDirectory = Path.Combine(temp, "claude"), FetchCatalog = false }), await VersionAsync(claude, temp), false));
        else Console.WriteLine("SKIP claude: native executable not on PATH");
        var codex = CodexAdapter.FindCodex();
        if (codex is not null && !codex.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) && !codex.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            targets.Add(new("codex", new CodexAdapter(new CodexAdapterOptions { Executable = codex }), await VersionAsync(codex, temp), true));
        else Console.WriteLine("SKIP codex: native executable not on PATH");
        return targets;
    }

    static JsonNode? Comparable(JsonNode? value)
    {
        var copy = value?.DeepClone();
        // A newly created session necessarily has a fresh identity. Keep it in the record, omit it from the diff.
        if (copy?["sessionNew"] is JsonObject session) session.Remove("sessionId");
        if (copy is JsonObject root) { root.Remove("recordedAtUtc"); root.Remove("cleanup"); }
        return copy;
    }

    internal static List<string> Diff(JsonNode? before, JsonNode? after)
    {
        List<string> changes = [];
        void Walk(JsonNode? a, JsonNode? b, string path)
        {
            if (JsonNode.DeepEquals(a, b)) return;
            if (a is JsonObject ao && b is JsonObject bo)
            {
                foreach (var key in ao.Select(x => x.Key).Union(bo.Select(x => x.Key), StringComparer.Ordinal).Order(StringComparer.Ordinal))
                {
                    var aHas = ao.ContainsKey(key); var bHas = bo.ContainsKey(key);
                    if (!aHas || !bHas)
                        changes.Add($"{path}.{key}: {(aHas ? ao[key]?.ToJsonString() ?? "null" : "<missing>")} -> {(bHas ? bo[key]?.ToJsonString() ?? "null" : "<missing>")}");
                    else Walk(ao[key], bo[key], path + "." + key);
                }
            }
            else if (a is JsonArray aa && b is JsonArray ba)
            {
                for (var i = 0; i < Math.Max(aa.Count, ba.Count); i++)
                    if (i >= aa.Count || i >= ba.Count) changes.Add($"{path}[{i}]: {(i < aa.Count ? aa[i]?.ToJsonString() ?? "null" : "<missing>")} -> {(i < ba.Count ? ba[i]?.ToJsonString() ?? "null" : "<missing>")}");
                    else Walk(aa[i], ba[i], $"{path}[{i}]");
            }
            else changes.Add($"{path}: {a?.ToJsonString() ?? "<missing>"} -> {b?.ToJsonString() ?? "<missing>"}");
        }
        Walk(Comparable(before), Comparable(after), "$");
        return changes;
    }

    [TestMethod]
    public void Diff_IgnoresSessionIdentityButShowsCapabilityChanges()
    {
        var a = JsonNode.Parse("""{"recordedAtUtc":"a","initialize":{"caps":{"image":false}},"sessionNew":{"sessionId":"one","configOptions":[{"id":"model"}]}}""");
        var b = JsonNode.Parse("""{"recordedAtUtc":"b","initialize":{"caps":{"image":true}},"sessionNew":{"sessionId":"two","configOptions":[{"id":"model"}]}}""");
        CollectionAssert.AreEqual(new[] { "$.initialize.caps.image: false -> true" }, Diff(a, b));
    }

    [TestMethod]
    public void Diff_DistinguishesMissingFromNullAndArrayChanges()
    {
        var before = JsonNode.Parse("""{"initialize":{"nullable":null,"items":["a"]}}""");
        var after = JsonNode.Parse("""{"initialize":{"items":["a",null]}}""");
        CollectionAssert.AreEqual(new[] { "$.initialize.items[1]: <missing> -> null", "$.initialize.nullable: null -> <missing>" }, Diff(before, after));
    }

    [TestMethod]
    [TestCategory("Live")]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task CaptureInstalledHarnesses_WithoutPrompts()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" || Environment.GetEnvironmentVariable("GORYNYCH_CAPABILITY_PROBE") != "1")
            Assert.Inconclusive("set GORYNYCH_LIVE=1 and GORYNYCH_CAPABILITY_PROBE=1");
        var temp = TestDirs.New(); var work = Path.Combine(temp, "work"); Directory.CreateDirectory(work);
        var dir = Path.Combine(Root(), "docs", "harness-probes"); Directory.CreateDirectory(dir);
        var targets = await TargetsAsync(temp); var failures = new List<string>();
        if (targets.Count == 0) Assert.Inconclusive("no supported harness executable found");
        foreach (var target in targets)
        {
            string? id = null; JsonNode? init = null, created = null; string cleanup = "not-created";
            try
            {
                await using var instance = await target.Adapter.StartAsync(CancellationToken.None).WaitAsync(Limit);
                await using var rpc = new JsonRpcConnection(instance.Input, instance.Output, "harness-capability-probe");
                rpc.RequestHandler = (req, ct) => throw new JsonRpcException(JsonRpcException.MethodNotFound, "probe does not handle client requests");
                rpc.Start();
                try
                {
                    init = await rpc.SendRequestAsync(AcpMethods.Agent.Initialize, new JsonObject { ["protocolVersion"] = 1, ["clientCapabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "gorynych-capability-probe", ["version"] = "1" } }).WaitAsync(Limit);
                    created = await rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = work, ["mcpServers"] = new JsonArray() }).WaitAsync(Limit);
                    id = (string?)created?["sessionId"] ?? throw new InvalidOperationException("session/new returned no session ID");
                    cleanup = target.Delete ? "delete-pending" : "retained-no-native-delete";
                }
                finally
                {
                    if (id is not null)
                    {
                        var closed = false;
                        try { await rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = id }).WaitAsync(TimeSpan.FromSeconds(20)); closed = true; }
                        catch (Exception e) { Console.WriteLine($"{target.Name}: close failed: {e.Message}"); }
                        // Codex drafts are not durable before the first turn; closing this never-prompted
                        // thread frees it. Deleting afterwards necessarily reports no saved thread.
                        if (target.Name == "codex" && closed) cleanup = "closed-not-durable";
                        else if (target.Delete)
                        {
                            try { await rpc.SendRequestAsync(AcpMethods.Agent.SessionDelete, new JsonObject { ["sessionId"] = id }).WaitAsync(TimeSpan.FromSeconds(20)); cleanup = "deleted"; }
                            catch (Exception e) { cleanup = "delete-failed: " + e.Message; failures.Add(target.Name + ": " + cleanup); }
                        }
                    }
                }
                var fileDir = Path.Combine(dir, target.Name); Directory.CreateDirectory(fileDir);
                var previous = Directory.GetFiles(fileDir, "*.json").Order(StringComparer.Ordinal).LastOrDefault();
                var record = new JsonObject { ["harness"] = target.Name, ["version"] = target.Version, ["recordedAtUtc"] = DateTimeOffset.UtcNow.ToString("O"),
                    ["initialize"] = init?.DeepClone(), ["sessionNew"] = created?.DeepClone(), ["cleanup"] = cleanup };
                var path = Path.Combine(fileDir, DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffffZ") + ".json");
                if (previous is null) Console.WriteLine($"{target.Name}: first record");
                else
                {
                    var changes = Diff(JsonNode.Parse(File.ReadAllText(previous)), record);
                    Console.WriteLine($"{target.Name}: diff against {previous}: " + (changes.Count == 0 ? "no changes" : "\n" + string.Join("\n", changes)));
                }
                File.WriteAllText(path, record.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");
                Console.WriteLine($"{target.Name}: {path}; session {id}; cleanup {cleanup}; cwd {work}");
            }
            catch (Exception e)
            {
                var text = $"{target.Name}: probe failed: {e.Message}; session/new may have created an unconfirmed session in {work}";
                Console.WriteLine(text); failures.Add(text);
            }
        }
        Assert.AreEqual(0, failures.Count, string.Join("\n", failures));
    }
}
