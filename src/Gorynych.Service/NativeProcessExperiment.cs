namespace Gorynych.Service;

// Process tests only. Never bind this selector from settings or the remembered
// service arguments. A stdio bridge can restart its own isolated service with
// the same selector. The adapter host gets only a generation-specific switch.
internal sealed record NativeProcessExperiment(string Adapter, string? Root, bool Continue, bool Keys)
{
    internal NativeDiscovery? Discovery { get; init; }

    internal static NativeProcessExperiment? Read(CommandLine line, ServiceOptions options)
    {
        var mode = line.Value("--native-test-mode");
        var roots = line.Values("--native-test-root").ToArray();
        var writers = line.Values("--native-test-write-root").ToArray();
        var root = roots.FirstOrDefault();
        if (mode is null && root is null && writers.Length == 0) return null;
        if (line.Command is not (null or "acp") || !TestIsolation.Allows(line) ||
            !options.RunHosts || !options.AcpV2 || options.JournalShadow || !options.NoPeers || options.Ahp.Port is not null ||
            options.Agents is not [var adapter] || adapter is not ("claude-acp" or "codex-acp") ||
            !options.UpstreamAcpV2.Contains(adapter) ||
            line.Command == "acp" && line.Value("--agent") != adapter)
            throw new UsageException("Native process tests require isolated --pipe and --data, one hosted upstream ACP v2 adapter, --no-peers, AHP off and journal shadow off.");

        if (mode == "pilot")
        {
            string[] selected = [.. roots, .. writers];
            if (selected.Length > NativeDiscovery.Limit || selected.Any(string.IsNullOrWhiteSpace) ||
                selected.Distinct(StringComparer.Ordinal).Count() != selected.Length)
                throw new UsageException($"Select at most {NativeDiscovery.Limit} distinct pilot roots. Each ID must have one access mode.");
            return new(adapter, null, true, false) { Discovery = new(adapter, roots, writers) };
        }
        if (writers.Length != 0) throw new UsageException("--native-test-write-root requires pilot.");
        if (mode == "read-many")
        {
            if (roots.Length is < 2 or > NativeDiscovery.Limit || roots.Any(string.IsNullOrWhiteSpace) ||
                roots.Distinct(StringComparer.Ordinal).Count() != roots.Length)
                throw new UsageException($"Select 2 to {NativeDiscovery.Limit} distinct roots with repeated --native-test-root.");
            return new(adapter, null, false, false) { Discovery = new(adapter, roots) };
        }
        if (roots.Length > 1) throw new UsageException("Multiple roots require read-many.");
        return mode switch
        {
            "read" or "continue" when !string.IsNullOrWhiteSpace(root) => new(adapter, root, mode == "continue", false),
            "new" or "new-keys" when root is null => new(adapter, null, false, mode == "new-keys"),
            _ => throw new UsageException("Select read or continue with --native-test-root, or new or new-keys without a root."),
        };
    }

    internal void ForwardToService(List<string> args)
    {
        if (Discovery is { } selection)
        {
            args.AddRange(["--native-test-mode", selection.Pilot ? "pilot" : "read-many"]);
            foreach (var root in selection.Viewers) args.AddRange(["--native-test-root", root]);
            foreach (var root in selection.Writers) args.AddRange(["--native-test-write-root", root]);
            return;
        }
        var mode = Keys ? "new-keys" : Root is null ? "new" : Continue ? "continue" : "read";
        args.AddRange(["--native-test-mode", mode]);
        if (Root is not null) args.AddRange(["--native-test-root", Root]);
    }
}
