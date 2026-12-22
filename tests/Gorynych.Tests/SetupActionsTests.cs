using Gorynych.Acp.Hosting;
using Gorynych.Service;
using System.Text.Json.Nodes;

namespace Gorynych.Tests;

[TestClass]
public sealed class SetupActionsTests
{
    [TestMethod]
    public async Task SettingsMergeTaskAgentsAndBothDefaultsBeforeRemovingTaskFlag()
    {
        var fake = new Fake { ServiceSettings = "{\"defaultAgent\":\"kimi\",\"ahp\":\"off\"}",
            Task = new(true, Path.Combine(Path.GetTempPath(), "Gorynych.Service.exe"), "--agents claude --default-agent claude", "today", 0, true),
            Parsed = ["--agents", "claude", "--default-agent", "claude"] };
        var output = new StringWriter();
        var code = await SetupCommand.RunCoreAsync(new(true, true, false, true, true, ["codex-acp"]), new StringReader(""), output, false, EmptyDiagnosis, actions: fake);
        Assert.AreEqual(0, code);
        var settings = System.Text.Json.Nodes.JsonNode.Parse(fake.ServiceSettings!)!;
        CollectionAssert.AreEqual(new[] { "claude", "kimi", "codex-acp" }, settings["agents"]!.AsArray().Select(n => (string)n!).ToArray());
        Assert.AreEqual("kimi", (string?)settings["defaultAgent"]);
        Assert.IsTrue(fake.Calls.Contains("task:--default-agent claude"));
        StringAssert.Contains(output.ToString(), "will be removed");
    }

    [TestMethod]
    public async Task TaskDefaultWithoutAllowlistIsRetained()
    {
        var fake = new Fake { Task = new(true, Path.Combine(Path.GetTempPath(), "Gorynych.Service.exe"), "--default-agent kimi", "today", 0, true),
            Parsed = ["--default-agent", "kimi"] };
        var code = await SetupCommand.RunCoreAsync(new(true, true, false, true, true, ["codex-acp"]), new StringReader(""), new StringWriter(), false, EmptyDiagnosis, actions: fake);
        Assert.AreEqual(0, code);
        var agents = System.Text.Json.Nodes.JsonNode.Parse(fake.ServiceSettings!)!["agents"]!.AsArray().Select(n => (string)n!).ToArray();
        CollectionAssert.AreEqual(new[] { "kimi", "codex-acp" }, agents);
        Assert.IsFalse(fake.Calls.Any(c => c.StartsWith("task:", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow(".gorynych-data")]
    [DataRow("service.json")]
    public async Task TaskDataDirectorySelectsSettingsForMigration(string marker)
    {
        var data = TestDirs.New();
        File.WriteAllText(Path.Combine(data, marker), "fixture");
        var fake = new Fake { Task = new(true, Path.Combine(Path.GetTempPath(), "Gorynych.Service.exe"), "--data custom --agents kimi", "today", 0, true),
            Parsed = ["--data", data, "--agents", "kimi"] };
        var code = await SetupCommand.RunCoreAsync(new(true, true, false, true, true, ["codex-acp"]), new StringReader(""), new StringWriter(), false, EmptyDiagnosis, actions: fake);
        Assert.AreEqual(0, code);
        Assert.AreEqual(Path.Combine(data, "settings.json"), fake.SettingsAccessPath);
        Assert.IsTrue(fake.Calls.Contains("task:--data " + data));
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("empty")]
    [DataRow("other")]
    public async Task UnrecognizedTaskDataIsNotModified(string state)
    {
        var data = Path.Combine(TestDirs.New(), "data");
        if (state != "missing") Directory.CreateDirectory(data);
        if (state == "other") File.WriteAllText(Path.Combine(data, "other.txt"), "keep");
        var taskArgs = "--data custom --agents kimi";
        var fake = new Fake { Task = new(true, Path.Combine(Path.GetTempPath(), "Gorynych.Service.exe"), taskArgs, "today", 0, true),
            Parsed = ["--data", data, "--agents", "kimi"] };
        var output = new StringWriter();
        var code = await SetupCommand.RunCoreAsync(new(true, true, false, true, true, ["codex-acp"]), new StringReader(""), output, false, EmptyDiagnosis, actions: fake);
        Assert.AreEqual(0, code);
        Assert.IsNull(fake.ServiceSettings);
        Assert.IsNull(fake.SettingsAccessPath);
        Assert.IsFalse(File.Exists(Path.Combine(data, "settings.json")));
        Assert.AreEqual(state != "missing", Directory.Exists(data));
        Assert.AreEqual(taskArgs, fake.Task.Arguments);
        Assert.IsFalse(fake.Calls.Any(c => c.StartsWith("task:", StringComparison.Ordinal)));
        StringAssert.Contains(output.ToString(), "not yet a Gorynych data folder");
        StringAssert.Contains(output.ToString(), "--agents will remain unchanged");
    }

    [TestMethod]
    public async Task RelativeTaskDataDoesNotWriteOrMigrate()
    {
        var fake = new Fake { Task = new(true, Path.Combine(Path.GetTempPath(), "Gorynych.Service.exe"), "--data relative --agents kimi", "today", 0, true),
            Parsed = ["--data", "relative", "--agents", "kimi"] };
        var output = new StringWriter();
        var code = await SetupCommand.RunCoreAsync(new(true, true, false, true, true, ["codex-acp"]), new StringReader(""), output, false, EmptyDiagnosis, actions: fake);
        Assert.AreEqual(1, code); Assert.IsNull(fake.ServiceSettings);
        Assert.IsFalse(fake.Calls.Any(c => c.StartsWith("task:", StringComparison.Ordinal)));
        StringAssert.Contains(output.ToString(), "relative --data");
    }

    [TestMethod]
    public async Task DeclinedSettingsPreserveTaskAgentOverride()
    {
        var fake = new Fake { Task = new(true, Path.Combine(Path.GetTempPath(), "Gorynych.Service.exe"), "--agents kimi --acp-v2", "today", 0, true),
            Parsed = ["--agents", "kimi", "--acp-v2"] };
        var output = new StringWriter();
        var code = await SetupCommand.RunCoreAsync(new(false, true, false, true, true, ["codex-acp"]), new StringReader("n\nn\ny\nn\n"), output, true, EmptyDiagnosis, actions: fake);
        Assert.AreEqual(0, code); Assert.IsNull(fake.ServiceSettings);
        Assert.IsTrue(fake.Calls.Contains("task:--agents kimi"));
        StringAssert.Contains(output.ToString(), "allowlist is unchanged");
    }

    [TestMethod]
    public async Task ChangedTaskStopsBeforeSettingsWrite()
    {
        var fake = new Fake { Race = true, ServiceSettings = "{\"ahp\":\"off\"}" };
        var output = new StringWriter();
        var code = await SetupCommand.RunCoreAsync(new(true, true, false, true, true, ["kimi"]), new StringReader(""), output, false, EmptyDiagnosis, actions: fake);
        Assert.AreEqual(1, code); Assert.AreEqual("{\"ahp\":\"off\"}", fake.ServiceSettings);
        Assert.IsFalse(fake.Calls.Any(c => c.StartsWith("task:", StringComparison.Ordinal)));
        StringAssert.Contains(output.ToString(), "changed during confirmation");
    }

    [TestMethod]
    public async Task ChangedSettingsStopTaskMigration()
    {
        var fake = new Fake { ChangeServiceSettingsAfterWrite = true,
            Task = new(true, Path.Combine(Path.GetTempPath(), "Gorynych.Service.exe"), "--agents kimi", "today", 0, true),
            Parsed = ["--agents", "kimi"] };
        var output = new StringWriter();
        var code = await SetupCommand.RunCoreAsync(new(true, true, false, true, true, ["codex-acp"]), new StringReader(""), output, false, EmptyDiagnosis, actions: fake);
        Assert.AreEqual(1, code);
        Assert.AreEqual("{\"ahp\":\"off\"}", fake.ServiceSettings);
        Assert.IsFalse(fake.Calls.Any(c => c.StartsWith("task:", StringComparison.Ordinal)));
        StringAssert.Contains(output.ToString(), "settings changed before task migration");
    }

    [TestMethod]
    public async Task SettingsWithInvalidValuesRemainUnchanged()
    {
        foreach (var original in new[] { "{\"defaultAgent\":\"unknown\"}", "{\"agents\":[\"invalid\"]}", "{\"ahp\":\"invalid\"}", "{\"agents\":[\"kimi\"],\"agents\":[\"dsh\"]}" })
        {
            var fake = new Fake { ServiceSettings = original };
            var output = new StringWriter();
            var code = await SetupCommand.RunCoreAsync(new(true, true, true, true, true, ["codex-acp"]), new StringReader(""), output, false, EmptyDiagnosis, actions: fake);
            Assert.AreEqual(1, code); Assert.AreEqual(original, fake.ServiceSettings);
            StringAssert.Contains(output.ToString(), "Cannot safely update service settings");
        }
    }

    [TestMethod]
    public void ServiceSettingsWriterReadsBomAndDetectsConcurrentChanges()
    {
        var path = Path.Combine(TestDirs.New(), "settings.json");
        File.WriteAllText(path, "{\"defaultAgent\":\"kimi\"}", new System.Text.UTF8Encoding(true));
        var original = SystemSetupActions.ReadServiceSettingsFile(path);
        Assert.AreEqual("{\"defaultAgent\":\"kimi\"}", original);
        var updated = SetupCommand.MergeAgents(original, ["codex-acp"]);
        CollectionAssert.AreEqual(new[] { "kimi", "codex-acp" }, updated.Agents);
        SystemSetupActions.WriteServiceSettingsFile(path, original, updated.Json);
        Assert.AreEqual(updated.Json, File.ReadAllText(path));
        Assert.ThrowsExactly<IOException>(() => SystemSetupActions.WriteServiceSettingsFile(path, original, "{}"));
        Assert.AreEqual(updated.Json, File.ReadAllText(path));
    }

    [TestMethod]
    public void ServiceSettingsReplacementKeepsOldOpenFileAndModeOnUnix()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(TestDirs.New(), "settings.json");
        File.WriteAllText(path, "{\"ahp\":\"off\"}");
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(path, mode);
        using var before = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var original = SystemSetupActions.ReadServiceSettingsFile(path)!;
        var updated = SetupCommand.MergeAgents(original, ["kimi"]).Json;
        SystemSetupActions.WriteServiceSettingsFile(path, original, updated);
        using var reader = new StreamReader(before);
        Assert.AreEqual(original, reader.ReadToEnd());
        Assert.AreEqual(updated, File.ReadAllText(path));
        Assert.AreEqual(mode, File.GetUnixFileMode(path));
    }
    [TestMethod]
    public async Task ServiceSettingsAreMergedAndEmptySelectionDoesNotWrite()
    {
        var fake = new Fake { ServiceSettings = "{\"unloadAfter\":10,\"agents\":[\"codex\"]}" };
        await SetupCommand.RunCoreAsync(new(true, true, true, true, true, ["kimi"]), new StringReader(""), new StringWriter(), false, EmptyDiagnosis, actions: fake);
        var result = System.Text.Json.Nodes.JsonNode.Parse(fake.ServiceSettings!)!;
        Assert.AreEqual(10, (int)result["unloadAfter"]!);
        CollectionAssert.AreEqual(new[] { "codex", "kimi" }, result["agents"]!.AsArray().Select(n => (string)n!).ToArray());
        var unchanged = fake.ServiceSettings;
        await SetupCommand.RunCoreAsync(new(true, true, true, true, true, []), new StringReader(""), new StringWriter(), false, EmptyDiagnosis, actions: fake);
        Assert.AreEqual(unchanged, fake.ServiceSettings);
        fake.ServiceSettings = null;
        await SetupCommand.RunCoreAsync(new(true, true, true, true, true, ["kimi"]), new StringReader(""), new StringWriter(), false, EmptyDiagnosis, actions: fake);
        Assert.AreEqual("kimi", (string?)System.Text.Json.Nodes.JsonNode.Parse(fake.ServiceSettings!)!["agents"]![0]);
    }
    [TestMethod]
    public void WindowsNpmUsesNodeWithoutShellExpansion()
    {
        var npm = Path.Combine("C:", "100%tools", "npm.cmd");
        var node = Path.Combine("C:", "100%tools", "node.exe");
        var info = SystemSetupActions.NpmStartInfo(true, node, npm, ["install", "-g", "pkg@1.2.3"], _ => true)!;
        Assert.AreEqual(node, info.FileName); Assert.IsFalse(info.UseShellExecute);
        Assert.AreEqual(Path.Combine(Path.GetDirectoryName(npm)!, "node_modules", "npm", "bin", "npm-cli.js"), info.ArgumentList[0]);
        Assert.IsNull(SystemSetupActions.NpmStartInfo(true, node, npm, [], _ => false));
        var pathLookups = 0;
        Assert.AreEqual(node, SystemSetupActions.FindNpmNode(true, npm, () => { pathLookups++; return "other-node"; }, p => p == node));
        Assert.AreEqual(0, pathLookups);
        Assert.AreEqual("other-node", SystemSetupActions.FindNpmNode(true, npm, () => "other-node", _ => false));
    }

    static Task<IReadOnlyList<DoctorCommand.Check>> EmptyDiagnosis(CancellationToken _) =>
        System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>([]);

    static Fake VerifiedFake()
    {
        var fake = new Fake();
        fake.CleanupTarget = () => SetupCleanup.VerifyTarget(fake.ServiceExecutable, fake.ServiceExecutable, "build-1", _ => "build-1");
        return fake;
    }

    [TestMethod]
    public async Task CleanupRequiresVerifiedCurrentBuildAndHonorsSkipFlag()
    {
        var fake = VerifiedFake(); var root = Path.GetDirectoryName(fake.ServiceExecutable)!;
        fake.Cleanup = new(root, "20261210000000", ["older.old"], ["older-dir"], 2);
        var output = new StringWriter(); var calls = 0;
        var code = await SetupCommand.RunCoreAsync(new(true, true, true, true, true, ["kimi"]), new StringReader(""), output, false,
            _ =>
            {
                calls++;
                var count = fake.CleanupCalls == 0 ? "4" : "2";
                return System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>([new("old-copies", "ok", null, count, null)]);
            }, actions: fake);
        Assert.AreEqual(0, code); Assert.AreEqual(1, fake.CleanupCalls); Assert.AreEqual(2, calls);
        StringAssert.Contains(output.ToString(), "2 deleted, 1 skipped; 2 retained");
        StringAssert.Contains(output.ToString(), "Final diagnosis:" + Environment.NewLine + "ok old-copies: 2");
        Assert.AreEqual(2, fake.CleanupChecks);
        fake.CleanupCalls = 0;
        await SetupCommand.RunCoreAsync(new(true, true, true, true, true, ["kimi"], true), new StringReader(""), output, false,
            EmptyDiagnosis, actions: fake);
        Assert.AreEqual(0, fake.CleanupCalls); StringAssert.Contains(output.ToString(), "--no-cleanup");
        Assert.AreEqual(2, fake.CleanupChecks);
        fake.CleanupTarget = () => new(root, fake.CleanupChecks == 3 ? "build-1" : "build-2");
        await SetupCommand.RunCoreAsync(new(true, true, true, true, true, ["kimi"]), new StringReader(""), output, false,
            EmptyDiagnosis, actions: fake);
        Assert.AreEqual(0, fake.CleanupCalls); StringAssert.Contains(output.ToString(), "build changed");
        fake.CleanupTarget = () => SetupCleanup.VerifyTarget(fake.ServiceExecutable, Path.Combine(root, "Gorynych.Service.other.old.exe"), "build-1", _ => "build-1");
        await SetupCommand.RunCoreAsync(new(true, true, true, true, true, ["kimi"]), new StringReader(""), output, false,
            EmptyDiagnosis, actions: fake);
        Assert.AreEqual(0, fake.CleanupCalls);
    }

    [TestMethod]
    public async Task CleanupIsNeverAppliedWithoutBuildVerificationOrWhenDeclined()
    {
        var fake = new Fake(); fake.Cleanup = new(Path.GetDirectoryName(fake.ServiceExecutable)!, "20261210000000", ["old.old"], [], 1);
        var output = new StringWriter();
        await SetupCommand.RunCoreAsync(new(false, true, true, true, true, ["kimi"]), new StringReader("n\nn\n"), output, true,
            EmptyDiagnosis, actions: fake);
        Assert.AreEqual(0, fake.CleanupCalls); StringAssert.Contains(output.ToString(), "could not be confirmed");
        output = new StringWriter();
        fake.CleanupTarget = () => new(Path.GetDirectoryName(fake.ServiceExecutable)!, "build-1");
        await SetupCommand.RunCoreAsync(new(false, true, true, true, true, ["kimi"]), new StringReader("\n\nn\n\n"), output, true,
            EmptyDiagnosis, actions: fake);
        Assert.AreEqual(0, fake.CleanupCalls); StringAssert.Contains(output.ToString(), "Remove these old rollback artifacts? [Y/n]");
    }

    [TestMethod]
    public async Task EmptyCleanupReportsZeroCounts()
    {
        var fake = VerifiedFake(); var output = new StringWriter();
        await SetupCommand.RunCoreAsync(new(true, true, true, true, true, ["kimi"]), new StringReader(""), output, false,
            EmptyDiagnosis, actions: fake);
        StringAssert.Contains(output.ToString(), "0 deleted, 0 skipped; 0 retained"); Assert.AreEqual(0, fake.CleanupCalls);
    }

    [TestMethod]
    public async Task CleanupDoesNotUseDotnetRuntimeDirectoryAsInstall()
    {
        var fake = VerifiedFake();
        fake.ServiceExecutable = Path.Combine(Path.GetTempPath(), "dotnet.exe");
        fake.Cleanup = new(Path.GetDirectoryName(fake.ServiceExecutable)!, "20261210000000", ["old.old"], [], 1);
        var output = new StringWriter();
        await SetupCommand.RunCoreAsync(new(true, true, true, true, true, ["kimi"]), new StringReader(""), output, false,
            EmptyDiagnosis, actions: fake);
        Assert.AreEqual(0, fake.CleanupCalls); StringAssert.Contains(output.ToString(), "could not be confirmed");
    }
    static DoctorCommand.Check Found(string name, string? version = null) => new(name, "ok", "/fake/" + name, version, null);
    static DoctorCommand.Check[] Checks(bool installed = false) =>
        [Found("claude"), Found("codex"), Found("node"), Found("npm"),
         new("claude-agent-acp", installed ? "ok" : "missing", installed ? "/fake/claude-acp" : null, installed ? CheckedVersions.ClaudeAcp : null, null),
         new("codex-acp", installed ? "ok" : "missing", installed ? "/fake/codex-acp" : null, installed ? CheckedVersions.CodexAcp : null, null)];

    sealed class Fake : ISetupActions
    {
        public bool Windows { get; set; } = true;
        public string ServiceExecutable { get; set; } = Path.Combine(Path.GetTempPath(), "Gorynych.Service.exe");
        public string ZedDestination => "/fake/Zed Gorynych";
        public string SettingsPath => "/fake/settings.json";
        public string ServiceSettingsPath => "/fake/service-settings.json";
        public string ServiceSettingsPathFor(string? data) => data is null ? ServiceSettingsPath : Path.Combine(data, "settings.json");
        public string? ServiceSettings;
        public bool ChangeServiceSettingsAfterWrite;
        public string? SettingsAccessPath;
        public string? ReadServiceSettings(string path) { SettingsAccessPath = path; return ServiceSettings; }
        public void WriteServiceSettings(string path, string? original, string updated) { SettingsAccessPath = path; ServiceSettings = ChangeServiceSettingsAfterWrite ? "{\"ahp\":\"off\"}" : updated; }
        public string? Settings;
        public string? ReadSettings() => Settings;
        public string? WriteSettings(string? original, string updated) { Calls.Add("entries"); Settings = updated; return original is null ? null : "/fake/backup"; }
        public string? StartTask() { Calls.Add("start"); return null; }
        public bool ServiceReady = true;
        public int WaitCalls;
        public SetupCleanup.Plan? Cleanup;
        public int CleanupCalls;
        public int CleanupChecks;
        public Func<SetupCleanup.Target?>? CleanupTarget;
        public Task<SetupCleanup.Target?> CheckCleanupTargetAsync(CancellationToken ct)
        {
            CleanupChecks++;
            return System.Threading.Tasks.Task.FromResult(CleanupTarget?.Invoke());
        }
        public SetupCleanup.Plan PrepareCleanup(string install) => Cleanup ?? new(install, null, [], [], 0);
        public SetupCleanup.Result ApplyCleanup(SetupCleanup.Plan plan) { CleanupCalls++; return new(2, 1); }
        public System.Threading.Tasks.Task<bool> WaitForServiceAsync(CancellationToken ct) { WaitCalls++; return System.Threading.Tasks.Task.FromResult(ServiceReady); }
        public List<string> Calls = [];
        public string? Zed;
        public bool ZedIsInstalled = true;
        public bool MigrateInPlace;
        public DoctorCommand.Check[]? ZedChecks;
        public string? NpmError;
        public bool HasNpmNode() => true;
        public DoctorEnvironment.TaskInfo Task = new(false, null, null, null, null);
        public string[] Parsed = [];
        public bool Race;
        public string? InstalledExecutable;
        int reads;
        public System.Threading.Tasks.Task<string?> InstallNpmAsync(SetupPlan.NpmAction action, CancellationToken ct)
        { Calls.Add("npm:" + action.Agent); return System.Threading.Tasks.Task.FromResult(NpmError); }
        public System.Threading.Tasks.Task<DoctorEnvironment.TaskInfo> ReadTaskAsync(CancellationToken ct)
        { reads++; return System.Threading.Tasks.Task.FromResult(Race && reads > 1 ? Task with { Arguments = "changed" } : Task); }
        public string[] ParseTaskArguments(string? arguments) => Parsed;
        public (int Code, string Output) InstallTask(string executable, IReadOnlyList<string> arguments, DoctorEnvironment.TaskInfo current)
        { Calls.Add("task:" + string.Join(' ', arguments)); InstalledExecutable = executable; Task = new(true, executable, string.Join(' ', arguments), null, 0, true); return (0, ""); }
        public System.Threading.Tasks.Task<IReadOnlyList<DoctorCommand.Check>> FindZedAsync(CancellationToken ct) => System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>(ZedChecks ?? (Zed is null ? [] : [new("zed-gorynych", "ok", Zed, "version", null, new JsonObject { ["kind"] = ZedIsInstalled ? "installed" : "portable" })]));
        public System.Threading.Tasks.Task<ZedDownload.Result> InstallZedAsync(bool migrate, TextWriter output, CancellationToken ct)
        { Calls.Add("zed"); MigrateInPlace = migrate; return System.Threading.Tasks.Task.FromResult(new ZedDownload.Result(0, null)); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RegistrationTriggerIsExplainedAndNotStartedTwice(bool yes)
    {
        var fake = new Fake { Task = new(true, Path.Combine(Path.GetTempPath(), "Gorynych.Service.exe"), "--acp-v2", null, 0, true, true), Parsed = ["--acp-v2"] };
        var output = new StringWriter();
        var code = await SetupCommand.RunCoreAsync(new(yes, true, false, true, true, ["codex-acp"]), new StringReader("n\n\ny\nn\n"), output, true,
            _ => System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>(Checks(true)), actions: fake);
        Assert.AreEqual(0, code); Assert.AreEqual(1, fake.WaitCalls);
        Assert.IsTrue(fake.Calls.Any(c => c.StartsWith("task:", StringComparison.Ordinal)));
        Assert.IsFalse(fake.Calls.Contains("start"));
        StringAssert.Contains(output.ToString(), "saving will start it");
        if (!yes) StringAssert.Contains(output.ToString(), "Register or update this task (saving will start it)? [Y/n]");
        Assert.IsFalse(output.ToString().Contains("Start service through the logon task?", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task MissingTaskExecutableIsRepairedWithConsent()
    {
        var old = Path.Combine(Path.GetTempPath(), "old", "Gorynych.Service.exe");
        var fake = new Fake { Task = new(true, old, "--agents claude", null, 0, false), Parsed = ["--agents", "claude"] };
        var output = new StringWriter();
        var code = await SetupCommand.RunCoreAsync(new(true, true, false, true, true, ["kimi"]), new StringReader(""), output, true,
            _ => System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>(Checks(true)), actions: fake);
        Assert.AreEqual(0, code); Assert.AreEqual(fake.ServiceExecutable, fake.InstalledExecutable);
        StringAssert.Contains(output.ToString(), fake.ServiceExecutable);
        Assert.IsTrue(fake.Calls.Contains("task:"));
    }

    [TestMethod]
    public async Task MissingTaskExecutableIsNotRepairedWhenDeclined()
    {
        var old = Path.Combine(Path.GetTempPath(), "old", "Gorynych.Service.exe");
        var fake = new Fake { Task = new(true, old, "--agents claude", null, 0, false), Parsed = ["--agents", "claude"] };
        var output = new StringWriter();
        await SetupCommand.RunCoreAsync(new(false, true, false, true, true, ["kimi"]), new StringReader("n\nn\nn\nn\n"), output, true,
            _ => System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>(Checks(true)), actions: fake);
        Assert.IsNull(fake.InstalledExecutable); Assert.IsFalse(fake.Calls.Contains("start"));
        StringAssert.Contains(output.ToString(), fake.ServiceExecutable);
    }

    [TestMethod]
    public async Task AdjacentNodeAllowsNpmWithoutNodeOnPath()
    {
        var fake = new Fake(); var checks = Checks().Where(c => c.Name != "node").ToArray();
        await SetupCommand.RunCoreAsync(new(true, false, true, true, true, ["codex-acp"]), new StringReader(""), new StringWriter(), false,
            _ => System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>(checks), actions: fake);
        CollectionAssert.AreEqual(new[] { "npm:codex-acp" }, fake.Calls);
    }

    [TestMethod]
    public async Task FailedServiceStartReturnsFailure()
    {
        var fake = new Fake { ServiceReady = false }; var output = new StringWriter();
        var code = await SetupCommand.RunCoreAsync(new(true, true, false, true, true, ["codex-acp"]), new StringReader(""), output, false,
            _ => System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>(Checks()), actions: fake);
        Assert.AreEqual(1, code); StringAssert.Contains(output.ToString(), "run doctor");
    }

    [TestMethod]
    public async Task DefaultSelectionMigratesTaskAllowlist()
    {
        var fake = new Fake { Zed = "/fake/zed", Task = new(true, Path.Combine(Path.GetTempPath(), "Gorynych.Service.exe"),
            "--agents kimi", "today", 0, true), Parsed = ["--agents", "kimi"] };
        var output = new StringWriter();
        await SetupCommand.RunCoreAsync(new(true, true, false, true, true, null), new StringReader(""), output, false,
            _ => System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>(Checks(true)), actions: fake);
        Assert.IsTrue(fake.Calls.Contains("task:"));
        var agents = System.Text.Json.Nodes.JsonNode.Parse(fake.ServiceSettings!)!["agents"]!.AsArray().Select(n => (string)n!).ToArray();
        CollectionAssert.AreEqual(new[] { "kimi", "claude-acp", "codex-acp" }, agents);
        StringAssert.Contains(output.ToString(), "will be removed");
    }

    [TestMethod]
    public async Task DecliningRepairLeavesExistingEntryUntouched()
    {
        var original = "{\"agent_servers\":{\"Gorynych: Kimi\":{\"command\":\"mine\"}}}";
        var fake = new Fake { Settings = original }; var output = new StringWriter();
        await SetupCommand.RunCoreAsync(new(false, true, true, true, false, ["kimi"]), new StringReader("n\nn\nn\n"), output, true,
            _ => System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>([]), actions: fake);
        Assert.AreEqual(original, fake.Settings); Assert.IsFalse(fake.Calls.Contains("entries"));
        StringAssert.Contains(output.ToString(), "Set type to custom");
    }

    [TestMethod]
    public async Task YesRunsOnlyInjectedApprovedSteps()
    {
        var fake = new Fake(); var output = new StringWriter(); var diagnoses = 0;
        var code = await SetupCommand.RunCoreAsync(new(true, false, false, false, false, null), new StringReader(""), output, true,
            _ => { diagnoses++; return System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>(Checks()); }, actions: fake);
        Assert.AreEqual(0, code);
        Assert.AreEqual(2, diagnoses);
        CollectionAssert.AreEqual(new[] { "npm:claude-acp", "npm:codex-acp", "task:", "zed", "entries", "start" }, fake.Calls);
        StringAssert.Contains(output.ToString(), "Setup steps completed");
        var serviceAgents = System.Text.Json.Nodes.JsonNode.Parse(fake.ServiceSettings!)!["agents"]!.AsArray().Select(n => (string)n!).ToArray();
        CollectionAssert.AreEqual(new[] { "claude-acp", "codex-acp" }, serviceAgents);
        StringAssert.Contains(fake.Settings!, "\"acp-beta\": \"on\"");
        StringAssert.Contains(fake.Settings!, "\"Gorynych: Codex ACP\"");
        StringAssert.Contains(output.ToString(), "all ACP agents");
    }

    [TestMethod]
    public async Task DecliningEachStepMakesNoChanges()
    {
        var fake = new Fake(); var output = new StringWriter();
        var code = await SetupCommand.RunCoreAsync(new(false, false, false, false, false, null), new StringReader("\n\nn\nn\nn\nn\nn\nn\nn\n"), output, true,
            _ => System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>(Checks()), actions: fake);
        Assert.AreEqual(0, code); Assert.AreEqual(0, fake.Calls.Count);
        Assert.IsNull(fake.ServiceSettings);
        StringAssert.Contains(output.ToString(), "Update service settings? [Y/n]");
        StringAssert.Contains(output.ToString(), "Run this command? [Y/n]");
        StringAssert.Contains(output.ToString(), "Register or update this task? [Y/n]");
        StringAssert.Contains(output.ToString(), "Download and install the Zed fork? [Y/n]");
    }

    [TestMethod]
    public async Task PortableMigrationFromAnyFolder()
    {
        foreach (var standard in new[] { true, false })
        {
            var fake = new Fake { ZedIsInstalled = false };
            fake.Zed = Path.Combine(standard ? fake.ZedDestination : Path.Combine(Path.GetTempPath(), "other-zed"), "zed.exe");
            var output = new StringWriter();
            var code = await SetupCommand.RunCoreAsync(new(true, true, true, false, true, []), new StringReader(""), output, false,
                _ => System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>([]), actions: fake);
            Assert.AreEqual(0, code);
            Assert.IsTrue(fake.Calls.Contains("zed"));
            Assert.AreEqual(standard, fake.MigrateInPlace);
            if (!standard) StringAssert.Contains(output.ToString(), fake.Zed);
        }
    }

    [TestMethod]
    public async Task InstalledForkSkipsInstallerAndReportsPortableCopies()
    {
        var fake = new Fake { ZedChecks = [new("zed-gorynych", "ok", "/portable/zed.exe", "misleading (installed)", null, new JsonObject { ["kind"] = "portable" }),
            new("zed-gorynych", "ok", "/installed/zed.exe", "misleading (portable)", null, new JsonObject { ["kind"] = "installed" })] };
        var output = new StringWriter();
        var code = await SetupCommand.RunCoreAsync(new(true, true, true, false, true, []), new StringReader(""), output, false,
            _ => System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>([]), actions: fake);
        Assert.AreEqual(0, code);
        Assert.IsFalse(fake.Calls.Contains("zed"));
        StringAssert.Contains(output.ToString(), "already installed");
        StringAssert.Contains(output.ToString(), "/portable/zed.exe");
        StringAssert.Contains(output.ToString(), "can be deleted");
    }

    [TestMethod]
    public async Task PortableMigrationCanBeDeclined()
    {
        var fake = new Fake { ZedIsInstalled = false };
        fake.Zed = Path.Combine(fake.ZedDestination, "zed.exe");
        var output = new StringWriter();
        var code = await SetupCommand.RunCoreAsync(new(false, true, true, false, true, []), new StringReader("n\nn\nn\n"), output, true,
            _ => System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>([]), actions: fake);
        Assert.AreEqual(0, code);
        Assert.IsFalse(fake.Calls.Contains("zed"));
        StringAssert.Contains(output.ToString(), "Migrate to the installed Zed fork");
    }

    [TestMethod]
    public async Task CurrentStateIsNotChangedAgain()
    {
        var fake = new Fake { Zed = "/fake/zed.exe", Settings = "{\"feature_flags\":{\"acp-beta\":\"on\"},\"agent_servers\":{\"Gorynych: Claude ACP\":{\"type\":\"custom\"},\"Gorynych: Codex ACP\":{\"type\":\"custom\"}}}", Task = new(true, Path.Combine(Path.GetTempPath(), "Gorynych.Service.exe"),
            "", "today", 0, true), Parsed = [] };
        var output = new StringWriter();
        await SetupCommand.RunCoreAsync(new(true, false, false, false, false, null), new StringReader(""), output, true,
            _ => System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>(Checks(installed: true)), actions: fake);
        CollectionAssert.AreEqual(new[] { "start" }, fake.Calls);
        StringAssert.Contains(output.ToString(), "already installed"); StringAssert.Contains(output.ToString(), "already has the required options");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task FlagOnlyChangeUsesSettingsConsent(bool accept)
    {
        var fake = new Fake { Zed = "/fake/zed.exe", Settings = "{}" };
        var output = new StringWriter();
        var input = new StringReader(accept ? "n\ny\n" : "n\nn\n");
        var code = await SetupCommand.RunCoreAsync(new(false, true, true, false, false, [], true), input, output, true,
            EmptyDiagnosis, actions: fake);
        Assert.AreEqual(0, code);
        StringAssert.Contains(output.ToString(), "all ACP agents");
        StringAssert.Contains(output.ToString(), "Apply these Zed settings changes? [Y/n]");
        CollectionAssert.AreEqual(accept ? new[] { "entries" } : Array.Empty<string>(), fake.Calls);
        if (accept) StringAssert.Contains(fake.Settings!, "\"acp-beta\": \"on\"");
        else Assert.AreEqual("{}", fake.Settings);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task ZedSkipOptionsDoNotSetAcpBeta(bool noZed, bool noZedEntries)
    {
        var fake = new Fake { Zed = "/fake/zed.exe", Settings = "{}" };
        var code = await SetupCommand.RunCoreAsync(new(true, true, true, noZed, noZedEntries, ["kimi"], true),
            new StringReader(""), new StringWriter(), false, EmptyDiagnosis, actions: fake);
        Assert.AreEqual(0, code);
        CollectionAssert.AreEqual(noZedEntries ? Array.Empty<string>() : new[] { "entries" }, fake.Calls);
        Assert.IsFalse(fake.Settings!.Contains("acp-beta", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task DecliningForkInstallStillAllowsEntriesWithoutAcpBeta()
    {
        var fake = new Fake { Settings = "{}" };
        var output = new StringWriter();
        var code = await SetupCommand.RunCoreAsync(new(false, true, true, false, false, ["kimi"], true),
            new StringReader("n\nn\nn\ny\nn\n"), output, true, EmptyDiagnosis, actions: fake);
        Assert.AreEqual(0, code);
        CollectionAssert.AreEqual(new[] { "entries" }, fake.Calls);
        Assert.IsNull(fake.ServiceSettings);
        StringAssert.Contains(output.ToString(), "Update service settings? [Y/n]");
        StringAssert.Contains(output.ToString(), "Zed fork skipped.");
        StringAssert.Contains(output.ToString(), "Apply these Zed settings changes? [Y/n]");
        StringAssert.Contains(fake.Settings!, "Gorynych: Kimi");
        Assert.IsFalse(fake.Settings!.Contains("acp-beta", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task ServiceAndZedSettingsHaveIndependentConsent(bool acceptService, bool acceptZed)
    {
        var fake = new Fake { Zed = "/fake/zed.exe", Settings = "{}" };
        var input = new StringReader($"n\n{(acceptService ? "y" : "n")}\n{(acceptZed ? "y" : "n")}\nn\n");
        var output = new StringWriter();
        var code = await SetupCommand.RunCoreAsync(new(false, true, true, false, false, ["kimi"], true),
            input, output, true, EmptyDiagnosis, actions: fake);
        Assert.AreEqual(0, code);
        Assert.AreEqual(acceptService, fake.ServiceSettings is not null);
        Assert.AreEqual(acceptZed, fake.Calls.Contains("entries"));
        if (acceptZed)
        {
            StringAssert.Contains(fake.Settings!, "Gorynych: Kimi");
            StringAssert.Contains(fake.Settings!, "\"acp-beta\": \"on\"");
        }
        else Assert.AreEqual("{}", fake.Settings);
        StringAssert.Contains(output.ToString(), "Update service settings? [Y/n]");
        StringAssert.Contains(output.ToString(), "Apply these Zed settings changes? [Y/n]");
    }

    [TestMethod]
    public async Task DisabledStepsAndConcurrentTaskChangeCannotMutate()
    {
        var fake = new Fake(); var output = new StringWriter();
        await SetupCommand.RunCoreAsync(new(true, true, true, true, true, ["codex-acp"]), new StringReader(""), output, false,
            _ => System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>(Checks()), actions: fake);
        Assert.AreEqual(0, fake.Calls.Count);
        fake = new Fake { Race = true };
        await SetupCommand.RunCoreAsync(new(true, true, false, true, true, ["codex-acp"]), new StringReader(""), output, true,
            _ => System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>(Checks()), actions: fake);
        Assert.AreEqual(0, fake.Calls.Count); StringAssert.Contains(output.ToString(), "changed during confirmation");
    }

    [TestMethod]
    public async Task FailedNpmStopsSubsequentChanges()
    {
        var fake = new Fake { NpmError = "failed" };
        await SetupCommand.RunCoreAsync(new(true, false, false, false, false, null), new StringReader(""), new StringWriter(), true,
            _ => System.Threading.Tasks.Task.FromResult<IReadOnlyList<DoctorCommand.Check>>(Checks()), actions: fake);
        CollectionAssert.AreEqual(new[] { "npm:claude-acp" }, fake.Calls);
    }
}
