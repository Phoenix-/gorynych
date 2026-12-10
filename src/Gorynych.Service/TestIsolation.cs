using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

/// <summary>Prevents direct test launches from reaching the installed service or its data.</summary>
internal static class TestIsolation
{
    internal static bool Allows(CommandLine line)
    {
        if (line.Command is not (null or "start" or "stop" or "update" or "restart" or "shutdown" or "status" or "acp" or "host" or "task" or "peer")) return true;
        var options = ServiceSettings.FromCommandLine(line);
        var needsPipe = line.Command != "peer" || line.Action is null;
        var needsData = line.Command is null or "start" or "stop" or "update" or "status" or "acp" or "host" or "peer" ||
            line.Command == "task" && line.Action == "install";
        return (!needsPipe || line.Flag("--pipe") && !string.IsNullOrEmpty(options.Pipe) &&
                !string.Equals(options.Pipe, GorynychProtocol.DefaultPipeName, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) &&
            (!needsData || line.Flag("--data") && !string.IsNullOrEmpty(options.Data) && !DataFolder.IsDefaultPath(options.Data));
    }
}
