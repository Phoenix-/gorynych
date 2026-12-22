using Gorynych.Acp.Hosting;

namespace Gorynych.Adapters.Upstream;

/// <summary>Each service build selects its own immutable Node and npm tree, even while old hosts drain.</summary>
public sealed class AdapterBundle(string directory)
{
#if REQUIRE_ADAPTER_BUNDLE
    // Never let a damaged distribution trigger a global npm install.
    const bool Required = true;
#else
    const bool Required = false;
#endif
    public static AdapterBundle? Current { get; } = Discover(AppContext.BaseDirectory, Required);

    internal static AdapterBundle? Discover(string install, bool required = false)
    {
        var root = Path.Combine(install, "adapters");
        return required || Directory.Exists(root) ? new(Path.Combine(root, CheckedVersions.AdapterBundle)) : null;
    }

    public string Node => Path.Combine(directory, "node.exe");
    public string Entry(string bin) => Path.Combine(directory, "node_modules", "@agentclientprotocol", bin, "dist", "index.js");
    public static string Version(string bin) => bin switch
    {
        "claude-agent-acp" => CheckedVersions.BundledClaudeAcp,
        "codex-acp" => CheckedVersions.BundledCodexAcp,
        "node" => CheckedVersions.BundledNode,
        _ => throw new ArgumentOutOfRangeException(nameof(bin)),
    };
}
