using System.Runtime.InteropServices;

namespace Gorynych.Service;

internal static class SetupTask
{
    internal sealed record Plan(bool Needed, string Executable, IReadOnlyList<string> Arguments);

    [DllImport("shell32.dll", EntryPoint = "CommandLineToArgvW", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CommandLineToArgv(string commandLine, out int count);
    [DllImport("kernel32.dll", EntryPoint = "LocalFree")]
    static extern IntPtr LocalFree(IntPtr memory);

    internal static string[] ParseWindowsArguments(string? arguments)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Logon task is Windows only");
        var argv = CommandLineToArgv("gorynych " + (arguments ?? ""), out var count);
        if (argv == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var result = new string[Math.Max(0, count - 1)];
            for (var i = 1; i < count; i++) result[i - 1] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? "";
            return result;
        }
        finally { LocalFree(argv); }
    }

    internal static Plan Build(DoctorEnvironment.TaskInfo current, string currentExecutable, IReadOnlyList<string> oldArguments,
        IReadOnlyList<string> selected, bool selectionExplicit = true)
    {
        if (current.Found && current.ExecutableExists is null) throw new InvalidOperationException("Cannot verify the existing task executable.");
        if (current.Found && current.ExecutableExists == false) throw new InvalidOperationException("The existing task executable is missing; repair its command before running setup.");
        if (!Path.GetFileName(currentExecutable).Equals("Gorynych.Service.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Setup must run from Gorynych.Service.exe to register a logon task.");
        // Never overwrite an existing task whose options we cannot understand.
        CommandLine.Parse(["serve", .. oldArguments]);
        var args = oldArguments.ToList(); var changed = false;
        var agentsIndex = args.IndexOf("--agents");
        if (agentsIndex >= 0 && selectionExplicit)
        {
            var allowed = args[agentsIndex + 1].Split(',', StringSplitOptions.TrimEntries).ToList();
            foreach (var name in selected)
                if (!allowed.Contains(name, StringComparer.Ordinal)) { allowed.Add(name); changed = true; }
            if (changed) args[agentsIndex + 1] = string.Join(',', allowed);
        }
        if (selected.Contains("codex-acp", StringComparer.Ordinal))
        {
            var index = args.IndexOf("--upstream-acp-v2");
            if (index < 0) { args.Add("--upstream-acp-v2"); args.Add("codex-acp"); changed = true; }
            else if (index + 1 < args.Count && !args[index + 1].StartsWith('-'))
            {
                var existing = args[index + 1].Split(',', StringSplitOptions.TrimEntries);
                if (!existing.Contains("codex-acp", StringComparer.Ordinal)) { args[index + 1] += ",codex-acp"; changed = true; }
            }
        }
        var exe = current.Found && current.ExecutableExists == true && current.Executable is { Length: > 0 } ? current.Executable : currentExecutable;
        return new(!current.Found || current.ExecutableExists == false || changed, exe, args);
    }
}
