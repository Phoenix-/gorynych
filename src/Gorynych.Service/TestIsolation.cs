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
        return (!needsPipe || line.Flag("--pipe") && !string.IsNullOrEmpty(options.Pipe) && !IsDefaultPipe(options.Pipe)) &&
            (!needsData || line.Flag("--data") && !string.IsNullOrEmpty(options.Data) && !DataFolder.IsDefaultPath(options.Data));
    }

    internal static bool IsDefaultPipe(string pipe) => SamePipe(pipe, GorynychProtocol.DefaultPipeName);

    // This is comparison only: never replace the name passed to NamedPipeClientStream.
    internal static string PipePath(string pipe)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipe);
        if (OperatingSystem.IsWindows()) return Path.GetFullPath(@"\\.\pipe\" + pipe);
        return Path.IsPathRooted(pipe) ? pipe : Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + pipe);
    }

    internal static bool SamePipe(string first, string second)
    {
        try
        {
            var left = PipePath(first); var right = PipePath(second);
            if (string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return true;
            if (OperatingSystem.IsWindows()) return false;
            // Unix absolute socket paths are opened unchanged. Following symlinks and '..'
            // lexically would change their meaning; compare existing endpoints by identity.
            var leftId = DirectoryIdentity.Read(left); var rightId = DirectoryIdentity.Read(right);
            return leftId is not null && rightId is not null && leftId == rightId;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException) { return true; }
    }
}
