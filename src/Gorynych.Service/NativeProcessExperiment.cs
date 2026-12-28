namespace Gorynych.Service;

// Process tests only. Never bind this selector from settings or the remembered
// service arguments. A stdio bridge can restart its own isolated service with
// the same selector. The adapter host gets only a generation-specific switch.
internal sealed record NativeProcessExperiment(string Adapter, string? Root, bool Continue, bool Keys)
{
    internal static NativeProcessExperiment? Read(CommandLine line, ServiceOptions options)
    {
        var mode = line.Value("--native-test-mode");
        var root = line.Value("--native-test-root");
        if (mode is null && root is null) return null;
        if (line.Command is not (null or "acp") || !TestIsolation.Allows(line) ||
            !options.RunHosts || !options.AcpV2 || options.JournalShadow || !options.NoPeers || options.Ahp.Port is not null ||
            options.Agents is not [var adapter] || adapter is not ("claude-acp" or "codex-acp") ||
            !options.UpstreamAcpV2.Contains(adapter) ||
            line.Command == "acp" && line.Value("--agent") != adapter)
            throw new UsageException("Native process tests require isolated --pipe and --data, one hosted upstream ACP v2 adapter, --no-peers, AHP off and journal shadow off.");

        return mode switch
        {
            "read" or "continue" when !string.IsNullOrWhiteSpace(root) => new(adapter, root, mode == "continue", false),
            "new" or "new-keys" when root is null => new(adapter, null, false, mode == "new-keys"),
            _ => throw new UsageException("Select read or continue with --native-test-root, or new or new-keys without a root."),
        };
    }

    internal void ForwardToService(List<string> args)
    {
        var mode = Keys ? "new-keys" : Root is null ? "new" : Continue ? "continue" : "read";
        args.AddRange(["--native-test-mode", mode]);
        if (Root is not null) args.AddRange(["--native-test-root", Root]);
    }
}
