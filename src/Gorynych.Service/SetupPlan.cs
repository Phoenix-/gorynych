using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

/// <summary>Read-only decisions for setup; producing a plan never starts an installer.</summary>
internal static class SetupPlan
{
    internal sealed record Agent(string Name, string Harness, bool Available, bool DefaultSelected);
    // The executor must resolve the executable and recheck prerequisites before it starts a process.
    internal sealed record NpmAction(string Agent, string Package, string Version, string Executable,
        bool Needed, bool CanOffer, string? Reason)
    {
        internal string[] Arguments => ["install", "-g", Package + "@" + Version];
    }
    internal sealed record Plan(IReadOnlyList<Agent> Agents, IReadOnlyList<string> Selected, IReadOnlyList<NpmAction> Npm);

    static readonly (string Name, string Harness, bool Default)[] Definitions =
    [
        ("claude-acp", "claude", true), ("codex-acp", "codex", true),
        ("kimi", "kimi", false), ("dsh", "dsh", false), ("omp", "omp", false),
    ];

    internal static Plan Build(IReadOnlyList<DoctorCommand.Check> checks, IReadOnlyList<string>? requested = null,
        bool noNpm = false, bool? windows = null, bool bundled = false)
    {
        bool Found(string name) => checks.Any(c => c.Name == name && c.Path is not null && c.Status != "missing");
        var choices = Definitions.Select(d => new Agent(d.Name, d.Harness, Found(d.Harness), d.Default && Found(d.Harness))).ToArray();
        string[] selected;
        if (requested is null) selected = choices.Where(a => a.DefaultSelected).Select(a => a.Name).ToArray();
        else
        {
            if (requested.Count == 0 || requested.Any(name => !Definitions.Any(d => d.Name == name)))
                throw new ArgumentException("Unknown or empty setup agent selection", nameof(requested));
            if (requested.Distinct(StringComparer.Ordinal).Count() != requested.Count)
                throw new ArgumentException("Duplicate setup agent selection", nameof(requested));
            selected = requested.ToArray();
        }

        if (bundled) return new(choices, selected, []);
        var actions = new List<NpmAction>();
        foreach (var name in selected)
        {
            var adapter = name switch
            {
                "claude-acp" => (Binary: "claude-agent-acp", Package: "@agentclientprotocol/claude-agent-acp", Version: CheckedVersions.ClaudeAcp),
                "codex-acp" => (Binary: "codex-acp", Package: "@agentclientprotocol/codex-acp", Version: CheckedVersions.CodexAcp),
                _ => default,
            };
            if (adapter.Binary is null) continue;
            var installed = checks.FirstOrDefault(c => c.Name == adapter.Binary);
            var needed = installed?.Path is null || installed.Version != adapter.Version;
            var executable = (windows ?? OperatingSystem.IsWindows()) ? "npm.cmd" : "npm";
            string? reason = !needed ? null : noNpm ? "npm installation was disabled." : !Found("node") ? "Node.js is missing; install Node.js first." :
                !Found("npm") ? "npm was not found on PATH." : null;
            actions.Add(new(name, adapter.Package, adapter.Version, executable, needed, needed && reason is null, reason));
        }
        return new(choices, selected, actions);
    }
}
