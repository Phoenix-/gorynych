using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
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

    // Start can ignore cancellation; an instance that arrives after the deadline still belongs to us.
    internal static async Task<AgentInstance> StartBoundedAsync(IAgentAdapter adapter, TimeSpan limit)
    {
        using var deadline = new CancellationTokenSource(limit);
        var token = deadline.Token;
        var start = Task.Run(() => adapter.StartAsync(token), CancellationToken.None);
        try { return await start.WaitAsync(deadline.Token); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            _ = DisposeLateAsync(start);
            throw new TimeoutException($"{adapter.Name} did not start within {limit.TotalSeconds:0.###} seconds");
        }
    }

    static async Task DisposeLateAsync(Task<AgentInstance> start)
    {
        try { await (await start).DisposeAsync(); }
        catch (Exception e) { Console.WriteLine($"late adapter start/cleanup: {e.Message}"); }
    }

    internal sealed record CleanupResult(string Close, string Delete, string? CloseError, string? DeleteError, bool Failed);

    internal static async Task<CleanupResult> CleanupAsync(string name, bool canDelete, Func<string, Task> call)
    {
        string? closeError = null, deleteError = null;
        try { await call(AcpMethods.Agent.SessionClose); }
        catch (Exception e) { Console.WriteLine($"{name}: close failed: {e.Message}"); closeError = ErrorCode(e); }
        var closed = closeError is null;
        var delete = "not-supported";
        if (name == "codex" && closed) delete = "closed-not-durable";
        else if (canDelete)
        {
            try { await call(AcpMethods.Agent.SessionDelete); delete = "deleted"; }
            catch (JsonRpcException e) when (name == "codex" && e.Code == JsonRpcException.ResourceNotFound)
            { Console.WriteLine($"{name}: delete confirmed absent: {e.Message}"); delete = "already-absent"; deleteError = ErrorCode(e); }
            catch (Exception e) { Console.WriteLine($"{name}: delete failed: {e.Message}"); delete = "failed"; deleteError = ErrorCode(e); }
        }
        var removed = delete is "deleted" or "already-absent" or "closed-not-durable";
        return new(closed ? "closed" : "failed", delete, closeError, deleteError,
            delete == "failed" || (!closed && !removed));
    }

    static JsonObject CleanupNode(CleanupResult cleanup) => new() { ["close"] = cleanup.Close, ["delete"] = cleanup.Delete,
        ["closeError"] = cleanup.CloseError, ["deleteError"] = cleanup.DeleteError, ["failed"] = cleanup.Failed };

    static string ErrorCode(Exception e) => e is JsonRpcException rpc ? $"json-rpc:{rpc.Code}" : e.GetType().Name;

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

    static string Fingerprint(JsonNode node) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(node.ToJsonString()))).ToLowerInvariant();

    // Keep the ACP option's shape, but not the machine's private configured model catalogue.
    internal static JsonObject Normalize(JsonObject original)
    {
        var root = original.DeepClone().AsObject();
        if (root["cleanup"] is JsonValue legacyCleanup && legacyCleanup.TryGetValue<string>(out var oldCleanup))
            root["cleanup"] = new JsonObject { ["close"] = "not-recorded", ["legacy"] = LegacyStatus(oldCleanup) };
        if (root["cleanup"] is JsonObject cleanup)
        {
            if (cleanup["legacy"] is JsonValue legacyValue && legacyValue.TryGetValue<string>(out var status)) cleanup["legacy"] = LegacyStatus(status);
            foreach (var key in new[] { "closeError", "deleteError" })
                if (cleanup[key] is JsonValue value && value.TryGetValue<string>(out var text) && !Regex.IsMatch(text, @"^(?:[A-Za-z][A-Za-z0-9_.]*Exception|json-rpc:-?[0-9]+|unclassified)$"))
                    cleanup[key] = "unclassified";
        }
        if (root["environment"] is not JsonObject environment) root["environment"] = environment = new JsonObject();
        if (root["modelOptionShapes"] is not JsonObject shapes) root["modelOptionShapes"] = shapes = new JsonObject();
        if (root["sessionNew"]?["configOptions"] is JsonArray options)
        {
            for (var i = 0; i < options.Count; i++)
                if (options[i] is JsonObject option && ((string?)option["category"] == "model" || (string?)option["id"] == "model"))
                {
                    var key = $"modelOption{i}";
                    if (option["options"] is JsonArray shapeOptions && !shapes.ContainsKey(key))
                        shapes[key] = shapeOptions.Count == 0 && environment.ContainsKey(key + "CatalogSha256") ? "unknown" : ModelShape(shapeOptions);
                    if (option["options"] is JsonArray models && (models.Count != 0 || !environment.ContainsKey(key + "CatalogSha256")))
                    {
                        environment[key + "CatalogSha256"] = Fingerprint(models);
                        option["options"] = new JsonArray();
                    }
                    if (option["currentValue"] is JsonValue current && current.TryGetValue<string>(out var model) && model != "<configured-model>")
                    {
                        environment[key + "CurrentSha256"] = Fingerprint(current);
                        option["currentValue"] = "<configured-model>";
                    }
                }
        }
        if (root["sessionNew"]?["models"] is JsonObject legacy)
        {
            if (legacy["availableModels"] is JsonArray available && !shapes.ContainsKey("legacyModels"))
                shapes["legacyModels"] = available.Count == 0 && environment.ContainsKey("legacy-availableModelsSha256") ? "unknown" : ModelShape(available);
            foreach (var key in new[] { "availableModels", "currentModelId" })
                if (legacy[key] is { } value && !(value is JsonValue v && v.TryGetValue<string>(out var text) && text == "<configured-model>") &&
                    !(value is JsonArray arr && arr.Count == 0 && environment.ContainsKey("legacy-" + key + "Sha256")))
                {
                    environment["legacy-" + key + "Sha256"] = Fingerprint(value);
                    legacy[key] = value is JsonArray ? new JsonArray() : JsonValue.Create("<configured-model>");
                }
        }
        if ((string?)root["harness"] == "codex" && root["initialize"]?["agentInfo"] is JsonObject agent &&
            agent["version"] is JsonValue version && version.TryGetValue<string>(out var userAgent))
        {
            var match = Regex.Match(userAgent, @"\([^)]*\)");
            if (match.Success && match.Value != "(<platform>)")
            {
                environment["platformSha256"] = Fingerprint(JsonValue.Create(match.Value)!);
                agent["version"] = userAgent[..match.Index] + "(<platform>)" + userAgent[(match.Index + match.Length)..];
            }
        }
        void Paths(JsonNode? node, string? property = null)
        {
            if (node is JsonObject obj)
                foreach (var key in obj.Select(x => x.Key).ToArray())
                {
                    if (obj[key] is JsonValue v && v.TryGetValue<string>(out var str) && IsLocalPath(str, key)) obj[key] = "<local-path>";
                    else Paths(obj[key], key);
                }
            else if (node is JsonArray array)
                for (var j = 0; j < array.Count; j++)
                    if (array[j] is JsonValue v && v.TryGetValue<string>(out var str) && IsLocalPath(str, property)) array[j] = "<local-path>";
                    else Paths(array[j], property);
        }
        Paths(root);
        return root;
    }

    internal static string ModelShape(JsonArray options)
    {
        if (options.Count == 0) return "empty";
        var grouped = options.OfType<JsonObject>().Count(o => o["options"] is JsonArray);
        var flat = options.OfType<JsonObject>().Count(o => o["value"] is JsonValue);
        if (grouped + flat != options.Count) return "unknown";
        return grouped == options.Count ? "grouped" : flat == options.Count ? "flat" : "mixed";
    }

    static string LegacyStatus(string value) => value switch
    {
        "retained-no-native-delete" => value,
        "closed-not-durable" => value,
        "deleted" => value,
        "not-created" => value,
        _ when value.StartsWith("delete-failed", StringComparison.Ordinal) => "delete-failed",
        _ => "unclassified",
    };

    static bool IsLocalPath(string value, string? property) =>
        Regex.IsMatch(value, @"^[A-Za-z]:[\\/]|^\\\\") ||
        (value.StartsWith('/') && property is "path" or "cwd" or "command" or "executable");

    static bool IsEnvironmentChange(string change) => change.StartsWith("$.environment", StringComparison.Ordinal) ||
        change.StartsWith("$.version:", StringComparison.Ordinal) || change.StartsWith("$.initialize.agentInfo.version:", StringComparison.Ordinal);
    static void PrintGroup(string label, IEnumerable<string> changes)
    {
        var lines = changes.ToArray();
        Console.WriteLine($"  {label}: " + (lines.Length == 0 ? "no changes" : "\n" + string.Join("\n", lines)));
    }

    static JsonNode? Comparable(JsonNode? value)
    {
        var copy = value is JsonObject record ? Normalize(record) : value?.DeepClone();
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

    sealed class LateAdapter(Task<AgentInstance> result, TaskCompletionSource cancelled) : IAgentAdapter
    {
        public string Name => "late";
        public string DisplayName => "Late";
        public async Task<AgentInstance> StartAsync(CancellationToken ct)
        {
            using var registration = ct.Register(() => cancelled.TrySetResult());
            return await result;
        }
    }

    [TestMethod]
    public async Task StartTimeout_CancelsAndDisposesLateInstance()
    {
        var result = new TaskCompletionSource<AgentInstance>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new LateAdapter(result.Task, cancelled);
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => StartBoundedAsync(adapter, TimeSpan.FromMilliseconds(100)));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        result.SetResult(new AgentInstance(Stream.Null, Stream.Null, Task.CompletedTask, () => { disposed.TrySetResult(); return ValueTask.CompletedTask; }));
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task Cleanup_PreservesCloseFailureAndConfirmsDelete()
    {
        Task CloseFailure(string method) => method == AcpMethods.Agent.SessionClose
            ? Task.FromException(new TimeoutException("close timed out")) : Task.CompletedTask;
        var retained = await CleanupAsync("omp", false, CloseFailure);
        Assert.IsTrue(retained.Failed); Assert.AreEqual("failed", retained.Close); Assert.AreEqual("TimeoutException", retained.CloseError);
        var deleted = await CleanupAsync("kimi", true, CloseFailure);
        Assert.IsFalse(deleted.Failed); Assert.AreEqual("deleted", deleted.Delete); Assert.AreEqual("TimeoutException", deleted.CloseError);
        Task CodexAbsent(string method) => method == AcpMethods.Agent.SessionClose
            ? Task.FromException(new TimeoutException("close timed out"))
            : Task.FromException(new JsonRpcException(JsonRpcException.ResourceNotFound, "not found"));
        var absent = await CleanupAsync("codex", true, CodexAbsent);
        Assert.IsFalse(absent.Failed); Assert.AreEqual("already-absent", absent.Delete); Assert.AreEqual("TimeoutException", absent.CloseError); Assert.AreEqual("json-rpc:-32002", absent.DeleteError);
        var failedDelete = await CleanupAsync("kimi", true, method => method == AcpMethods.Agent.SessionDelete
            ? Task.FromException(new JsonRpcException(JsonRpcException.ResourceNotFound, "not found")) : Task.CompletedTask);
        Assert.IsTrue(failedDelete.Failed); Assert.AreEqual("failed", failedDelete.Delete);
    }

    [TestMethod]
    public void Normalization_SeparatesCatalogAndPlatformFromCapabilities()
    {
        var a = JsonNode.Parse("""{"harness":"codex","version":"1","initialize":{"agentInfo":{"version":"gorynych/1 (Windows 10; x64)"},"authMethods":[{"command":"C:\\Users\\one\\agent.exe"}]},"sessionNew":{"configOptions":[{"id":"model","category":"model","type":"select","currentValue":"secret-a","options":[{"value":"secret-a"}]}]}}""")!.AsObject();
        a["cleanup"] = "retained-no-native-delete";
        var b = a.DeepClone().AsObject();
        b["initialize"]!["agentInfo"]!["version"] = "gorynych/1 (Linux 7; arm64)";
        b["sessionNew"]!["configOptions"]![0]!["currentValue"] = "secret-b";
        b["sessionNew"]!["configOptions"]![0]!["options"]![0]!["value"] = "secret-b";
        var normal = Normalize(a); var text = normal.ToJsonString();
        Assert.IsFalse(text.Contains("secret-a", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("Users", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("Windows 10", StringComparison.Ordinal));
        Assert.AreEqual("select", (string?)normal["sessionNew"]?["configOptions"]?[0]?["type"]);
        Assert.AreEqual("not-recorded", (string?)normal["cleanup"]?["close"]);
        Assert.AreEqual("retained-no-native-delete", (string?)normal["cleanup"]?["legacy"]);
        Assert.IsTrue(JsonNode.DeepEquals(normal, Normalize(normal)), "normalization is idempotent");
        var changes = Diff(a, b);
        Assert.IsTrue(changes.Count >= 2); Assert.IsTrue(changes.All(IsEnvironmentChange));
        b["version"] = "2";
        b["initialize"]!["agentInfo"]!["version"] = "gorynych/2 (Linux 7; arm64)";
        Assert.IsTrue(Diff(a, b).All(IsEnvironmentChange));
        b["initialize"]!["extraCapability"] = true;
        Assert.IsTrue(Diff(a, b).Any(c => !IsEnvironmentChange(c)));
    }

    [TestMethod]
    public void ModelSelectorShape_RemainsAnAcpCapabilityAcrossNormalization()
    {
        var flat = JsonNode.Parse("""{"sessionNew":{"configOptions":[{"id":"model","category":"model","options":[{"value":"x"}]}]}}""")!.AsObject();
        var grouped = flat.DeepClone().AsObject();
        grouped["sessionNew"]!["configOptions"]![0]!["options"] = JsonNode.Parse("""[{"group":"provider","options":[{"value":"x"}]}]""");
        var empty = flat.DeepClone().AsObject(); empty["sessionNew"]!["configOptions"]![0]!["options"] = new JsonArray();
        Assert.AreEqual("flat", (string?)Normalize(flat)["modelOptionShapes"]?["modelOption0"]);
        Assert.AreEqual("grouped", (string?)Normalize(grouped)["modelOptionShapes"]?["modelOption0"]);
        Assert.AreEqual("empty", (string?)Normalize(empty)["modelOptionShapes"]?["modelOption0"]);
        Assert.IsTrue(Diff(flat, grouped).Any(c => c.StartsWith("$.modelOptionShapes.modelOption0:", StringComparison.Ordinal) && !IsEnvironmentChange(c)));
        Assert.IsTrue(Diff(grouped, empty).Any(c => c.StartsWith("$.modelOptionShapes.modelOption0:", StringComparison.Ordinal) && !IsEnvironmentChange(c)));
        Assert.IsTrue(JsonNode.DeepEquals(Normalize(grouped), Normalize(Normalize(grouped))));
        var old = Normalize(grouped); old.AsObject().Remove("modelOptionShapes");
        Assert.AreEqual("unknown", (string?)Normalize(old)["modelOptionShapes"]?["modelOption0"]);
    }

    [TestMethod]
    public async Task CleanupErrors_NeverPersistTheExceptionMessage()
    {
        const string secret = @"C:\Users\private\session";
        var cleanup = await CleanupAsync("omp", false, _ => Task.FromException(new IOException("Cannot close session in " + secret)));
        Assert.AreEqual("IOException", cleanup.CloseError);
        Assert.IsFalse(CleanupNode(cleanup).ToJsonString().Contains("private", StringComparison.Ordinal));
        var legacy = Normalize(new JsonObject { ["cleanup"] = new JsonObject { ["legacy"] = "delete-failed: " + secret, ["closeError"] = "Cannot close session in " + secret } });
        Assert.AreEqual("delete-failed", (string?)legacy["cleanup"]?["legacy"]);
        Assert.AreEqual("unclassified", (string?)legacy["cleanup"]?["closeError"]);
        Assert.IsFalse(legacy.ToJsonString().Contains("private", StringComparison.Ordinal));
    }

    [TestMethod]
    public void NormalizeTrackedRecords_WhenExplicitlyRequested()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_PROBE_NORMALIZE") != "1") Assert.Inconclusive("set GORYNYCH_PROBE_NORMALIZE=1");
        var dir = Path.Combine(Root(), "docs", "harness-probes");
        foreach (var file in Directory.EnumerateFiles(dir, "*.json", SearchOption.AllDirectories))
        {
            var record = JsonNode.Parse(File.ReadAllText(file))?.AsObject() ?? throw new InvalidDataException(file);
            File.WriteAllText(file, Normalize(record).ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");
        }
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
            string? id = null; JsonNode? init = null, created = null; CleanupResult? cleanup = null;
            try
            {
                await using var instance = await StartBoundedAsync(target.Adapter, Limit);
                await using var rpc = new JsonRpcConnection(instance.Input, instance.Output, "harness-capability-probe");
                rpc.RequestHandler = (req, ct) => throw new JsonRpcException(JsonRpcException.MethodNotFound, "probe does not handle client requests");
                rpc.Start();
                try
                {
                    init = await rpc.SendRequestAsync(AcpMethods.Agent.Initialize, new JsonObject { ["protocolVersion"] = 1, ["clientCapabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "gorynych-capability-probe", ["version"] = "1" } }).WaitAsync(Limit);
                    created = await rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = work, ["mcpServers"] = new JsonArray() }).WaitAsync(Limit);
                    id = (string?)created?["sessionId"] ?? throw new InvalidOperationException("session/new returned no session ID");

                }
                finally
                {
                    if (id is not null)
                    {
                        cleanup = await CleanupAsync(target.Name, target.Delete,
                            method => rpc.SendRequestAsync(method, new JsonObject { ["sessionId"] = id }).WaitAsync(TimeSpan.FromSeconds(20)));
                        if (cleanup.Failed) failures.Add($"{target.Name}: cleanup failed (close: {cleanup.CloseError}; delete: {cleanup.DeleteError})");
                    }
                }
                var fileDir = Path.Combine(dir, target.Name); Directory.CreateDirectory(fileDir);
                var previous = Directory.GetFiles(fileDir, "*.json").Order(StringComparer.Ordinal).LastOrDefault();
                var record = Normalize(new JsonObject { ["harness"] = target.Name, ["version"] = target.Version, ["recordedAtUtc"] = DateTimeOffset.UtcNow.ToString("O"),
                    ["initialize"] = init?.DeepClone(), ["sessionNew"] = created?.DeepClone(), ["cleanup"] = cleanup is null ? null : CleanupNode(cleanup) });
                var path = Path.Combine(fileDir, DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffffZ") + ".json");
                if (previous is null) Console.WriteLine($"{target.Name}: first record");
                else
                {
                    var changes = Diff(JsonNode.Parse(File.ReadAllText(previous)), record);
                    Console.WriteLine($"{target.Name}: diff against {previous}");
                    PrintGroup("ACP capabilities", changes.Where(c => !IsEnvironmentChange(c)));
                    PrintGroup("Catalog/environment", changes.Where(IsEnvironmentChange));
                }
                File.WriteAllText(path, record.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");
                Console.WriteLine($"{target.Name}: {path}; session {id}; cleanup {cleanup?.Close}/{cleanup?.Delete}; cwd {work}");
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
