// Compiled into both Gorynych.Service (`task install|uninstall`, and the stdio bridge) and
// Gorynych.Outside, which run the task to start the service.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;

namespace Gorynych.Outside;

/// <summary>
/// The Windows logon task that starts the service in the person's own session with a limited
/// token (docs/external-clients.md, "A remote machine"). It is registered with schtasks.exe on
/// the current user, so it needs no password, and the bridge and the outside server run it when
/// the service's pipe is missing.
/// </summary>
internal static partial class LogonTask
{
    static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    /// <summary>The task's name: one per user and pipe, as the service's mutex (the default pipe has the user's name in it).</summary>
    public static string Name(string pipe) => "Gorynych.Service." + pipe;

    /// <summary>Whether the task for this pipe is registered; never on Linux and macOS.</summary>
    public static bool Exists(string pipe) => OperatingSystem.IsWindows() && Schtasks("/Query", "/TN", Name(pipe)).Code == 0;

    /// <summary>Starts the task for this pipe now; null when Task Scheduler took it, else what schtasks said.</summary>
    public static string? Run(string pipe)
    {
        var (code, output) = Schtasks("/Run", "/TN", Name(pipe));
        return code == 0 ? null : output.Length > 0 ? output : $"schtasks exited with {code}";
    }

    /// <summary>
    /// The task: at the user's logon, run <paramref name="exe"/> with <paramref name="args"/> in
    /// their interactive session (<c>InteractiveToken</c>) with the limited token
    /// (<c>LeastPrivilege</c>), so the service never runs elevated or in session 0, even when the
    /// task is installed or run from an elevated ssh login. A second start while it runs is
    /// ignored, it has no time limit and no battery rules, and it runs at normal priority (Task
    /// Scheduler's default, 7, would give it and its agents a low CPU, I/O and memory priority).
    /// </summary>
    /// <param name="userSid">The user's SID, which Task Scheduler takes as the user's ID.</param>
    public static XDocument Xml(string userSid, string exe, IReadOnlyList<string> args)
    {
        var arguments = string.Join(' ', args.Select(DetachedProcess.Quote));
        var exec = new XElement(Ns + "Exec", new XElement(Ns + "Command", exe));
        if (arguments.Length > 0) exec.Add(new XElement(Ns + "Arguments", arguments));
        if (Path.GetDirectoryName(exe) is { Length: > 0 } folder) exec.Add(new XElement(Ns + "WorkingDirectory", folder));
        return new XDocument(new XDeclaration("1.0", "UTF-16", null),
            new XElement(Ns + "Task", new XAttribute("version", "1.2"),
                new XElement(Ns + "RegistrationInfo",
                    new XElement(Ns + "Description",
                        "Starts the Gorynych service at this user's logon, in their session with a limited token. " +
                        "Registered by Gorynych.Service task install; removed by Gorynych.Service task uninstall.")),
                new XElement(Ns + "Triggers",
                    new XElement(Ns + "LogonTrigger",
                        new XElement(Ns + "Enabled", "true"),
                        new XElement(Ns + "UserId", userSid))),
                new XElement(Ns + "Principals",
                    new XElement(Ns + "Principal", new XAttribute("id", "Author"),
                        new XElement(Ns + "UserId", userSid),
                        new XElement(Ns + "LogonType", "InteractiveToken"),
                        new XElement(Ns + "RunLevel", "LeastPrivilege"))),
                new XElement(Ns + "Settings",
                    new XElement(Ns + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(Ns + "DisallowStartIfOnBatteries", "false"),
                    new XElement(Ns + "StopIfGoingOnBatteries", "false"),
                    new XElement(Ns + "AllowStartOnDemand", "true"),
                    new XElement(Ns + "Enabled", "true"),
                    new XElement(Ns + "ExecutionTimeLimit", "PT0S"),
                    new XElement(Ns + "Priority", "4")),
                new XElement(Ns + "Actions", new XAttribute("Context", "Author"), exec)));
    }

    /// <summary>Registers the task for this pipe, or replaces it; 0 on success, else 1 with what schtasks said.</summary>
    public static (int Code, string Output) Install(string pipe, string exe, IReadOnlyList<string> args)
    {
        if (!OperatingSystem.IsWindows()) return (1, NotWindows);
        string sid;
        using (var identity = WindowsIdentity.GetCurrent()) sid = identity.User!.Value;
        return RegisterXml(pipe, Xml(sid, exe, args));
    }

    internal static bool HasRegistrationTrigger(XDocument document) => document.Root?.Element(Ns + "Triggers")?.Element(Ns + "RegistrationTrigger") is not null;

    internal static XDocument UpdateArguments(XDocument document, string expectedExecutable, string? expectedArguments, IReadOnlyList<string> args, string? replacementExecutable = null)
    {
        var actions = document.Root?.Element(Ns + "Actions")?.Elements(Ns + "Exec").Where(e =>
            Path.GetFileName(Environment.ExpandEnvironmentVariables((string?)e.Element(Ns + "Command") ?? "").Trim('"'))
                .Equals("Gorynych.Service.exe", StringComparison.OrdinalIgnoreCase)).ToArray() ?? [];
        if (actions.Length != 1) throw new InvalidOperationException("The task must have exactly one Gorynych.Service.exe action.");
        var action = actions[0];
        if (!string.Equals((string?)action.Element(Ns + "Command"), expectedExecutable, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals((string?)action.Element(Ns + "Arguments") ?? "", expectedArguments ?? "", StringComparison.Ordinal))
            throw new InvalidOperationException("The task action changed during setup; run setup again.");
        if (replacementExecutable is not null) action.Element(Ns + "Command")!.Value = replacementExecutable;
        var arguments = string.Join(' ', args.Select(DetachedProcess.Quote));
        var node = action.Element(Ns + "Arguments");
        if (node is not null) node.Value = arguments;
        else action.Element(Ns + "Command")!.AddAfterSelf(new XElement(Ns + "Arguments", arguments));
        return document;
    }

    public static (int Code, string Output) Update(string pipe, string executable, string? oldArguments, IReadOnlyList<string> arguments, string replacementExecutable, bool registrationTrigger)
    {
        if (!OperatingSystem.IsWindows()) return (1, NotWindows);
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; $ErrorActionPreference='Stop'; Export-ScheduledTask -TaskName $env:GORYNYCH_SETUP_TASK" }) info.ArgumentList.Add(arg);
        info.Environment["GORYNYCH_SETUP_TASK"] = Name(pipe);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not export the logon task.");
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30_000)) { try { process.Kill(true); } catch (InvalidOperationException) { } return (1, "Task export timed out."); }
        if (process.ExitCode != 0) return (1, error.GetAwaiter().GetResult());
        var document = XDocument.Parse(output.GetAwaiter().GetResult(), LoadOptions.PreserveWhitespace);
        if (HasRegistrationTrigger(document) != registrationTrigger)
            return (1, "The task's registration trigger changed during setup; run setup again.");
        return RegisterXml(pipe, UpdateArguments(document, executable, oldArguments, arguments,
            string.Equals(executable, replacementExecutable, StringComparison.OrdinalIgnoreCase) ? null : replacementExecutable));
    }

    static (int Code, string Output) RegisterXml(string pipe, XDocument xml)
    {
        var file = Path.Combine(Path.GetTempPath(), $"gorynych-task-{Guid.NewGuid():N}.xml");
        try
        {
            // UTF-16 with a byte order mark, as Task Scheduler exports a task.
            using (var writer = new StreamWriter(file, false, new UnicodeEncoding(bigEndian: false, byteOrderMark: true)))
                xml.Save(writer, SaveOptions.DisableFormatting);
            var (code, output) = Schtasks("/Create", "/XML", file, "/TN", Name(pipe), "/F");
            return (code == 0 ? 0 : 1, output);
        }
        finally
        {
            try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Removes the task for this pipe; 0 on success, else 1 with what schtasks said.</summary>
    public static (int Code, string Output) Uninstall(string pipe)
    {
        if (!OperatingSystem.IsWindows()) return (1, NotWindows);
        var (code, output) = Schtasks("/Delete", "/TN", Name(pipe), "/F");
        return (code == 0 ? 0 : 1, output);
    }

    const string NotWindows = "the logon task is Windows only; on Linux and macOS a systemd user unit and a launchd agent are planned";

    /// <summary>Runs schtasks.exe from the system folder; its exit code and its output, trimmed.</summary>
    static (int Code, string Output) Schtasks(params string[] args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var process = Process.Start(psi)!;
            process.StandardInput.Close();
            var stdout = ReadAllAsync(process.StandardOutput.BaseStream);
            var stderr = ReadAllAsync(process.StandardError.BaseStream);
            if (!process.WaitForExit(30_000))
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                return (-1, "schtasks did not finish within 30 seconds");
            }
            return (process.ExitCode, (Oem(stdout.Result) + Oem(stderr.Result)).Trim());
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            return (-1, $"cannot run schtasks: {e.Message}");
        }
    }

    static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);
        return bytes.ToArray();
    }

    /// <summary>
    /// schtasks writes in the OEM code page of the console it gets (CREATE_NO_WINDOW gives it one of
    /// its own), whatever this process's console says; under ssh this process has none, and .NET
    /// would read the text as UTF-8.
    /// </summary>
    internal static unsafe string Oem(byte[] bytes)
    {
        const uint oemCodePage = 1; // CP_OEMCP
        if (bytes.Length == 0 || !OperatingSystem.IsWindows()) return Encoding.UTF8.GetString(bytes);
        fixed (byte* source = bytes)
        {
            var length = MultiByteToWideChar(oemCodePage, 0, source, bytes.Length, null, 0);
            if (length <= 0) return Encoding.UTF8.GetString(bytes);
            var text = new char[length];
            fixed (char* target = text)
                length = MultiByteToWideChar(oemCodePage, 0, source, bytes.Length, target, length);
            return new string(text, 0, Math.Max(length, 0));
        }
    }

    [LibraryImport("kernel32.dll")]
    private static unsafe partial int MultiByteToWideChar(uint codePage, uint flags, byte* source, int sourceLength, char* target, int targetLength);
}
