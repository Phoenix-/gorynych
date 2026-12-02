namespace Gorynych.Adapters.Omp;

/// <summary>Per-process launch configuration. Never changes the person's omp settings.</summary>
internal static class OmpLaunch
{
    // Shared MCP servers can escape the agent process tree via omp's shared daemon.
    public const string Overlay = "mcp:\n  shared: false\n";

    public const string PeerToolNames =
        "The Gorynych MCP tools are available as bash commands named mcp__gorynych_<tool>, " +
        "for example mcp__gorynych_reply_message. Use these commands for Gorynych peer tools.";

    public static string[] Arguments(string overlayPath, bool fullAccess, string? instructions)
    {
        List<string> args = ["--mode", "acp", "--config", overlayPath];
        if (fullAccess) args.AddRange(["--approval-mode", "yolo"]);
        if (instructions is not null)
            args.AddRange(["--append-system-prompt", instructions + "\n\n" + PeerToolNames]);
        return [.. args];
    }
}
