namespace Gorynych.Service;

/// <summary>Interactive, opt-in machine setup.</summary>
internal static class SetupCommand
{
    internal sealed record Options(bool Yes, bool NoNpm, bool NoTask, bool NoZed, bool NoZedEntries, IReadOnlyList<string>? Agents, bool NoCleanup = false);

    internal static Task<int> RunAsync(CommandLine line) => RunCoreAsync(
        new(line.Flag("--yes"), line.Flag("--no-npm"), line.Flag("--no-task"), line.Flag("--no-zed"), line.Flag("--no-zed-entries"),
            line.Value("--agents")?.Split(',', StringSplitOptions.TrimEntries), line.Flag("--no-cleanup")),
        Console.In, Console.Out, !Console.IsInputRedirected, _ => DoctorCommand.CollectAsync(), actions: new SystemSetupActions());

    internal static async Task<int> RunCoreAsync(Options options, TextReader input, TextWriter output, bool interactive,
        Func<CancellationToken, Task<IReadOnlyList<DoctorCommand.Check>>> diagnose, CancellationToken ct = default, ISetupActions? actions = null)
    {
        var defaults = options.Yes || !interactive;
        if (!interactive) output.WriteLine("No interactive console; using defaults.");
        else if (options.Yes) output.WriteLine("Using defaults (--yes).");

        var runDoctor = defaults || await ConfirmAsync(input, output, "Run doctor", true, ct);
        IReadOnlyList<DoctorCommand.Check> checks = [];
        if (runDoctor)
        {
            output.WriteLine("Diagnosis:");
            checks = await diagnose(ct);
            foreach (var check in checks) output.WriteLine(DoctorCommand.FormatLine(check));
        }
        else output.WriteLine("Diagnosis skipped.");

        var defaultPlan = SetupPlan.Build(checks, noNpm: options.NoNpm);
        var available = defaultPlan.Agents.Where(a => a.Available).Select(a => a.Name).ToArray();
        var suggested = defaultPlan.Selected.ToArray();
        output.WriteLine("Available agents: " + (available.Length == 0 ? "none detected" : string.Join(", ", available)));
        IReadOnlyList<string>? selected = options.Agents;
        var selectionExplicit = selected is not null || !defaults;
        if (selected is null && !defaults)
            selected = await ChooseAsync(input, output, suggested, ct);
        var plan = selected is { Count: 0 }
            ? new SetupPlan.Plan(defaultPlan.Agents, [], [])
            : SetupPlan.Build(checks, selected, options.NoNpm);
        output.WriteLine("Selected agents: " + (plan.Selected.Count == 0 ? "none" : string.Join(", ", plan.Selected)));
        foreach (var agent in plan.Agents.Where(a => plan.Selected.Contains(a.Name) && !a.Available))
            output.WriteLine($"warning: {agent.Harness} was not detected for {agent.Name}.");

        var changed = false;
        var startedByRegistration = false;
        IReadOnlyList<DoctorCommand.Check>? finalChecks = null;
        if (actions is not null)
        {
            foreach (var action in plan.Npm)
            {
                if (!action.Needed) { output.WriteLine($"{action.Agent}: checked adapter version is already installed."); continue; }
                var command = action.Executable + " " + string.Join(' ', action.Arguments);
                var siblingNode = !options.NoNpm && action.Reason == "Node.js is missing; install Node.js first." && actions.HasNpmNode();
                if (!action.CanOffer && !siblingNode) { output.WriteLine($"{action.Agent}: {action.Reason} Command: {command}"); continue; }
                output.WriteLine($"Install adapter: {command}");
                if (!defaults && !await ConfirmAsync(input, output, "Run this command", true, ct)) { output.WriteLine("Adapter installation skipped."); continue; }
                var error = await actions.InstallNpmAsync(action, ct);
                if (error is not null) { output.WriteLine($"Adapter installation failed: {error}"); return 1; }
                changed = true; output.WriteLine($"{action.Agent}: npm installation completed.");
            }

            if (options.NoTask) output.WriteLine("Logon task skipped (--no-task).");
            else if (!actions.Windows) output.WriteLine("Logon task skipped: Windows only.");
            else
            {
                try
                {
                    var current = await actions.ReadTaskAsync(ct);
                    if (!current.Found && plan.Selected.Count == 0)
                    {
                        output.WriteLine("Logon task skipped: no agents selected.");
                    }
                    else
                    {
                        var args = current.Found ? actions.ParseTaskArguments(current.Arguments) : [];
                        var task = SetupTask.Build(current, actions.ServiceExecutable, args, plan.Selected, selectionExplicit);
                        if (!selectionExplicit && args.Contains("--agents"))
                            output.WriteLine("Existing --agents allowlist is unchanged; choose agents explicitly to add them.");
                        if (!task.Needed) output.WriteLine("Logon task already has the required options.");
                        else
                        {
                            if (current.Found && current.ExecutableExists == false)
                                output.WriteLine($"The task executable {current.Executable} is missing; update its command to {task.Executable}.");
                            output.WriteLine("Register logon task: " + string.Join(' ', new[] { task.Executable }.Concat(task.Arguments).Select(Gorynych.Outside.DetachedProcess.Quote)));
                            if (current.RegistrationTrigger) output.WriteLine("This task has a RegistrationTrigger: saving will start it.");
                            var question = current.RegistrationTrigger ? "Register or update this task (saving will start it)" : "Register or update this task";
                            if (defaults || await ConfirmAsync(input, output, question, true, ct))
                            {
                                var latest = await actions.ReadTaskAsync(ct);
                                if (latest.Found != current.Found || latest.Executable != current.Executable || latest.Arguments != current.Arguments || latest.ExecutableExists != current.ExecutableExists || latest.RegistrationTrigger != current.RegistrationTrigger)
                                { output.WriteLine("Logon task changed during confirmation; run setup again."); return 1; }
                                var (code, said) = actions.InstallTask(task.Executable, task.Arguments, current);
                                if (code != 0) { output.WriteLine("Logon task registration failed: " + said); return 1; }
                                changed = true; startedByRegistration = current.Found && current.RegistrationTrigger;
                                output.WriteLine(startedByRegistration ? "Logon task registered; its registration trigger starts it." : "Logon task registered.");
                            }
                            else output.WriteLine("Logon task skipped.");
                        }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or UsageException or System.Xml.XmlException)
                { output.WriteLine("Cannot safely update logon task: " + e.Message); return 1; }
            }

            if (options.NoZed) output.WriteLine("Zed fork skipped (--no-zed).");
            else if (!actions.Windows) output.WriteLine("Zed fork download skipped: Windows only.");
            else
            {
                try
                {
                    var existing = await actions.FindZedAsync(ct);
                    if (existing is not null) output.WriteLine("Zed fork already found: " + existing);
                    else
                    {
                        output.WriteLine("Download the Zed fork nightly and install to " + actions.ZedDestination);
                        if (defaults || await ConfirmAsync(input, output, "Download and install the Zed fork", true, ct))
                        {
                            var error = await actions.InstallZedAsync(ct);
                            if (error is not null) { output.WriteLine(error); return 1; }
                            changed = true; output.WriteLine("Zed fork installed.");
                        }
                        else output.WriteLine("Zed fork skipped.");
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
                { output.WriteLine("Cannot determine Zed fork state: " + e.Message); return 1; }
            }
        }
        if (actions is not null)
        {
            if (options.NoZedEntries) output.WriteLine("Zed entries skipped (--no-zed-entries).");
            else if (plan.Selected.Count == 0) output.WriteLine("Zed entries skipped: no agents selected.");
            else
            {
                try
                {
                    var original = actions.ReadSettings();
                    var entries = SetupZedEntries.Build(original ?? "{}", plan.Selected, actions.ServiceExecutable);
                    foreach (var name in entries.Existing) output.WriteLine($"{name}: existing entry left unchanged.");
                    if (entries.Added.Count == 0 && entries.Fixed.Count == 0) output.WriteLine("Zed entries already exist.");
                    else
                    {
                        if (entries.Added.Count > 0) output.WriteLine("Add to " + actions.SettingsPath + ": " + string.Join(", ", entries.Added));
                        if (entries.Fixed.Count > 0) output.WriteLine("Set type to custom in " + actions.SettingsPath + ": " + string.Join(", ", entries.Fixed));
                        if (defaults || await ConfirmAsync(input, output, "Apply these Zed entry changes", true, ct))
                        {
                            var backup = actions.WriteSettings(original, entries.Text);
                            changed = true;
                            output.WriteLine(backup is null ? "Zed entries added." : "Zed entries added; backup: " + backup);
                        }
                        else output.WriteLine("Zed entries skipped.");
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
                { output.WriteLine("Cannot safely edit Zed settings: " + e.Message); return 1; }
            }

            if (options.NoTask || !actions.Windows) output.WriteLine("Start through logon task skipped.");
            else if (startedByRegistration)
            {
                output.WriteLine("Service start was already requested by the registration trigger.");
                if (!await actions.WaitForServiceAsync(ct))
                { output.WriteLine("Service did not become reachable after task registration; run doctor for details."); return 1; }
            }
            else if (checks.Any(c => c.Name == "pipe" && (bool?)c.Details?["reachable"] == true)) output.WriteLine("Service is already reachable; no task start needed.");
            else
            {
                try
                {
                    var task = await actions.ReadTaskAsync(ct);
                    if (!task.Found) output.WriteLine("Start through logon task skipped: no task registered.");
                    else if (defaults || await ConfirmAsync(input, output, "Start service through the logon task", true, ct))
                    {
                        var error = actions.StartTask();
                        if (error is not null) { output.WriteLine("Cannot start the logon task: " + error); return 1; }
                        output.WriteLine("Logon task start requested.");
                        if (!await actions.WaitForServiceAsync(ct))
                        { output.WriteLine("Service did not become reachable after task start; run doctor for details."); return 1; }
                    }
                    else output.WriteLine("Task start skipped.");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
                { output.WriteLine("Cannot start the logon task: " + e.Message); return 1; }
            }
            if (defaults || await ConfirmAsync(input, output, "Run doctor again", true, ct))
            {
                output.WriteLine("Final diagnosis:");
                finalChecks = await diagnose(ct);
                foreach (var check in finalChecks) output.WriteLine(DoctorCommand.FormatLine(check));
                if (finalChecks.Any(c => c.Status == "fail")) return 1;
            }
            else output.WriteLine("Final diagnosis skipped.");

            if (options.NoCleanup) output.WriteLine("Rollback cleanup skipped (--no-cleanup).");
            else if (!TryCleanupTarget(finalChecks, actions.ServiceExecutable, out var install, out var build))
                output.WriteLine("Rollback cleanup skipped: the running service and installed build could not be confirmed equal.");
            else
            {
                try
                {
                    var cleanup = actions.PrepareCleanup(install!);
                    var candidates = cleanup.Files.Count + cleanup.Directories.Count;
                    if (candidates == 0) output.WriteLine($"Rollback cleanup: 0 deleted, 0 skipped; {cleanup.Kept} retained." +
                        (cleanup.NewestStamp is null && cleanup.Kept > 0 ? " No rollback stamp could be recognized." : ""));
                    else
                    {
                        output.WriteLine($"Clean {candidates} old rollback files and update folders in {install}; keep the newest set ({cleanup.NewestStamp}).");
                        if (defaults || await ConfirmAsync(input, output, "Remove these old rollback artifacts", true, ct))
                        {
                            var latest = await diagnose(ct);
                            if (!TryCleanupTarget(latest, actions.ServiceExecutable, out var latestInstall, out var latestBuild) || latestInstall != install || latestBuild != build)
                                output.WriteLine("Rollback cleanup skipped: the running service or installed build changed.");
                            else
                            {
                                var result = actions.ApplyCleanup(cleanup);
                                changed |= result.Deleted != 0;
                                output.WriteLine($"Rollback cleanup: {result.Deleted} deleted, {result.Skipped} skipped; {cleanup.Kept} retained.");
                            }
                        }
                        else output.WriteLine("Rollback cleanup skipped.");
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Security.SecurityException)
                { output.WriteLine("Rollback cleanup skipped: " + e.Message); }
            }
        }
        output.WriteLine(changed ? "Setup steps completed." : "No changes were made.");
        return 0;
    }

    static bool TryCleanupTarget(IReadOnlyList<DoctorCommand.Check>? checks, string serviceExecutable, out string? install, out string? build)
    {
        install = null; build = null;
        var executableName = Path.GetFileName(serviceExecutable);
        if (!executableName.Equals("Gorynych.Service.exe", StringComparison.OrdinalIgnoreCase) &&
            !executableName.Equals("Gorynych.Service", StringComparison.Ordinal)) return false;
        if (checks is null || !checks.Any(c => c.Name == "pipe" && c.Status == "ok" && (bool?)c.Details?["reachable"] == true)) return false;
        var current = checks.FirstOrDefault(c => c.Name == "build" && c.Status == "ok");
        if (current?.Path is null || (string?)current.Details?["runningBuild"] is not { Length: > 0 } running ||
            (string?)current.Details?["diskBuild"] != running || (string?)current.Details?["processPath"] is not { Length: > 0 } process) return false;
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(Path.GetFullPath(process), Path.GetFullPath(serviceExecutable), comparison) ||
                !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(current.Path)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetDirectoryName(serviceExecutable)!)), comparison)) return false;
            install = Path.GetFullPath(current.Path); build = running; return true;
        }
        catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException) { return false; }
    }

    static async Task<bool> ConfirmAsync(TextReader input, TextWriter output, string text, bool defaultYes, CancellationToken ct)
    {
        while (true)
        {
            output.Write($"{text}? [{(defaultYes ? "Y/n" : "y/N")}] ");
            var answer = await input.ReadLineAsync(ct);
            if (answer is null) { output.WriteLine(); return false; }
            var value = answer.Trim();
            if (value.Length == 0) return defaultYes;
            if (value.Equals("y", StringComparison.OrdinalIgnoreCase) || value.Equals("yes", StringComparison.OrdinalIgnoreCase)) return true;
            if (value.Equals("n", StringComparison.OrdinalIgnoreCase) || value.Equals("no", StringComparison.OrdinalIgnoreCase)) return false;
            output.WriteLine("Please enter yes or no.");
        }
    }

    static async Task<IReadOnlyList<string>> ChooseAsync(TextReader input, TextWriter output, string[] suggested, CancellationToken ct)
    {
        while (true)
        {
            output.Write($"Choose agents (comma-separated, or none) [{(suggested.Length == 0 ? "none" : string.Join(",", suggested))}]: ");
            var answer = await input.ReadLineAsync(ct);
            if (answer is null) { output.WriteLine(); return []; }
            var value = answer.Trim();
            if (value.Length == 0) return suggested;
            if (value.Equals("none", StringComparison.OrdinalIgnoreCase)) return [];
            var names = value.Split(',', StringSplitOptions.TrimEntries);
            try { return SetupPlan.Build([], names).Selected; }
            catch (ArgumentException) { output.WriteLine("Choose distinct names from claude-acp, codex-acp, kimi, dsh, omp."); }
        }
    }
}
