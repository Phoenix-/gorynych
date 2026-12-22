namespace Gorynych.Adapters.Omp;

/// <summary>Per-process launch configuration. Never changes the person's omp settings.</summary>
internal static class OmpLaunch
{
    // Shared MCP servers can escape the agent process tree via omp's shared daemon.
    // The shell visualization trace is resent with every bash tool_call_update in ACP.
    public const string Overlay = "mcp:\n  shared: false\ndisplay:\n  shellVisualization: false\nacp:\n  asyncJobTurns: true\n";

    public const string PeerToolNames =
        "The Gorynych MCP tools are available as bash commands named mcp__gorynych_<tool>, " +
        "for example mcp__gorynych_reply_message. Use these commands for Gorynych peer tools.";

    public static string[] Arguments(string overlayPath, string? instructions)
    {
        List<string> args = ["--mode", "acp", "--config", overlayPath];
        if (instructions is not null)
            args.AddRange(["--append-system-prompt", instructions + "\n\n" + PeerToolNames]);
        return [.. args];
    }
}
