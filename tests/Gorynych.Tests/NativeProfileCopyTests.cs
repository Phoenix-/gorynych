using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeProfileCopyTests
{
    const string Codex = "codex-acp", Claude = "claude-acp";
    const string Editor = """
        {
          // A separate remote must never be treated as this machine.
          "ssh_connections": [{"host":"example.invalid","projects":[]}],
          "agent_servers": {
            "Gorynych: Oh My Pi": {
              "type":"custom","command":"legacy.exe","args":["acp","--agent","omp"],"auto_import_sessions":true,
            },
            "another-server":{"type":"custom","command":"somewhere","args":["unchanged"]}
          },
          "feature_flags": {"acp-beta":"on"},
        }
        """;
    const string OldService = """
        {"agents":["claude-acp","codex-acp","omp"],"upstreamAcpV2":true,
         "journalShadow":true,"acpV2":true,"ahp":"on"}
        """;
    static readonly JsonDocumentOptions Jsonc = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    static void CheckEditor(string text, string expectedExecutable)
    {
        // Work strictly on the UTF-8 copy. Do not repair or invoke the command
        // in a user's profile, even when the file is in a temporary directory.
        var plan = SetupZedEntries.Build(text, [Codex, Claude], expectedExecutable, enableAcpBeta: true);
        Assert.IsTrue(text == plan.Text, "The editor profile would change.");
        Assert.IsEmpty(plan.Fixed);
        Assert.IsEmpty(plan.Added);
        Assert.HasCount(2, plan.Existing);
        Assert.IsNull(plan.AcpBetaProblem);
        using var settings = JsonDocument.Parse(text.TrimStart('\uFEFF'), Jsonc);
        var root = settings.RootElement;
        Assert.AreEqual("\"on\"", DoctorClients.ReadAcpBeta(root).Value);
        Assert.IsTrue(root.GetProperty("ssh_connections").GetArrayLength() > 0);
        var entries = DoctorClients.ParseEntries(text);
        foreach (var adapter in new[] { Claude, Codex, "omp" })
        {
            var name = entries.Single(row => row.Agent == adapter).Name;
            var config = root.GetProperty("agent_servers").GetProperty(name);
            Assert.AreEqual("custom", config.GetProperty("type").GetString());
            Assert.IsTrue(config.GetProperty("auto_import_sessions").GetBoolean());
            var command = config.GetProperty("command").GetString()!;
            if (command.StartsWith("~/", StringComparison.Ordinal) || command.StartsWith("~\\", StringComparison.Ordinal))
                command = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), command[2..]);
            Assert.IsTrue(string.Equals(Path.GetFullPath(command), Path.GetFullPath(expectedExecutable),
                StringComparison.OrdinalIgnoreCase),
                "Unexpected editor command.");
            var args = config.GetProperty("args").EnumerateArray().Select(p => p.GetString()).ToArray();
            Assert.IsTrue(args.SequenceEqual(["acp", "--agent", adapter]), "Unexpected editor flags.");
        }
    }

    static void CheckService(string text)
    {
        var line = CommandLine.Parse([]);
        var old = ServiceSettings.ValidateContent(text, line);
        Assert.IsTrue(old.Agents!.Contains("omp"));
        Assert.IsTrue(old.JournalShadow);
        Assert.IsNotNull(old.Ahp.Port);
        Assert.IsFalse(old.NativeSessions);
        var native = new JsonObject
        {
            ["hosts"] = "on", ["agents"] = new JsonArray(Claude, Codex),
            ["nativeSessions"] = true, ["upstreamAcpV2"] = true,
        };
        var settings = ServiceSettings.ValidateContent(native.ToJsonString(), line);
        Assert.IsTrue(settings.NativeSessions && settings.RunHosts && settings.AcpV2 && !settings.NoPeers);
        Assert.IsTrue(settings.Agents!.SequenceEqual([Claude, Codex]));
        Assert.IsTrue(settings.UpstreamAcpV2.SetEquals([Codex, Claude]));
        Assert.IsNull(settings.Ahp.Port);
        Assert.IsFalse(settings.JournalShadow);
        Assert.IsFalse(ServiceSettings.ValidateContent(text, line).NativeSessions);
    }

    [TestMethod]
    public void ReusingProviderNamesLeavesOmpAndRemoteServersUntouched()
    {
        const string exe = "legacy.exe";
        var first = SetupZedEntries.Build("\uFEFF" + Editor, [Claude, Codex], exe, enableAcpBeta: true);
        CheckEditor(first.Text, exe);
        using var source = JsonDocument.Parse(Editor, Jsonc);
        using var result = JsonDocument.Parse(first.Text.TrimStart('\uFEFF'), Jsonc);
        Assert.AreEqual(source.RootElement.GetProperty("ssh_connections").GetRawText(),
            result.RootElement.GetProperty("ssh_connections").GetRawText());
        foreach (var name in new[] { "Gorynych: Oh My Pi", "another-server" })
            Assert.AreEqual(source.RootElement.GetProperty("agent_servers").GetProperty(name).GetRawText(),
                result.RootElement.GetProperty("agent_servers").GetProperty(name).GetRawText());
        CheckService(OldService);
    }

    [TestMethod]
    public void RecordedZedProfileNeedsNoSettingsChanges()
    {
        var zed = Environment.GetEnvironmentVariable("GORYNYCH_RECORDED_ZED_SETTINGS");
        var old = Environment.GetEnvironmentVariable("GORYNYCH_RECORDED_SERVICE_SETTINGS");
        if (string.IsNullOrEmpty(zed) || string.IsNullOrEmpty(old) || !OperatingSystem.IsWindows())
            Assert.Inconclusive("Optional Windows editor settings and closed service backup.");
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Gorynych", "Gorynych.Service.exe");
        var before = File.ReadAllBytes(zed);
        var original = File.ReadAllBytes(old);
        CheckEditor(new UTF8Encoding(false, true).GetString(before), exe);
        CheckService(File.ReadAllText(old));
        Assert.IsTrue(before.AsSpan().SequenceEqual(File.ReadAllBytes(zed)));
        Assert.IsTrue(original.AsSpan().SequenceEqual(File.ReadAllBytes(old)));
    }

    [TestMethod]
    public async Task RecordedNativeFlagsSurviveAnIsolatedCoordinatorAndVisibilityRoundTrip()
    {
        var seed = Environment.GetEnvironmentVariable("GORYNYCH_RECORDED_NATIVE_ARCHIVE");
        if (string.IsNullOrEmpty(seed)) Assert.Inconclusive("Requires output from native_archive.py.");
        var scratch = TestDirs.New();
        Assert.IsFalse(DataFolder.Protect(scratch) is { Failed: true });
        var review = JsonNode.Parse(File.ReadAllText(Path.Combine(seed, "review.json")))!;
        var archive = Copy("native-archive", "archive");
        var holds = Copy("Gorynych-native-coordination", "holds");

        string Copy(string part, string file)
        {
            var folder = Directory.CreateDirectory(Path.Combine(scratch, part)).FullName;
            File.Copy(Path.Combine(seed, part, file + ".json"), Path.Combine(folder, file + ".json"));
            return folder;
        }

        var rows = JsonNode.Parse(File.ReadAllText(Path.Combine(archive, "archive.json")))!["roots"]!.AsArray();
        var stops = JsonNode.Parse(File.ReadAllText(Path.Combine(holds, "holds.json")))!["roots"]!.AsArray();
        Assert.HasCount((int)review["archive"]!, rows);
        Assert.HasCount((int)review["held"]!, stops);
        var overlay = new NativeArchiveOverlay(archive);
        foreach (var row in rows) Assert.IsTrue(overlay.IsArchived((string)row![0]!, (string)row[1]!));
        var lockouts = new NativeRootFlags(holds, "holds");
        foreach (var stop in stops)
            Assert.AreEqual(stop!.AsArray().Count == 3 ? "parent" : "user",
                lockouts.HeldBy(new((string)stop[0]!, (string)stop[1]!)));
        for (int pass = 0; pass < 2; ++pass)
        {
            await using var coordinator = NativeCoordinator.Start(new(Environment.ProcessPath!, holds), overlay);
            Assert.AreEqual(new NativeCoordinatorStatus(0, 0, 0, 0, stops.Count), coordinator.Status());
            foreach (var agent in new[] { Claude, Codex })
            {
                var root = Guid.NewGuid().ToString();
                Assert.IsTrue(overlay.SetArchived(agent, root, true));
                Assert.IsTrue(overlay.SetArchived(agent, root, false));
            }
            overlay = new NativeArchiveOverlay(archive);
            Assert.AreEqual(rows.Count, new NativeRootFlags(archive, "archive").Count);
            foreach (var row in rows) Assert.IsTrue(overlay.IsArchived((string)row![0]!, (string)row[1]!));
        }
    }
}
