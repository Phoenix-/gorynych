namespace Gorynych.Service;

/// <summary>Interactive setup. Remaining entry and final-check steps are added separately.</summary>
internal static class SetupCommand
{
    internal sealed record Options(bool Yes, bool NoNpm, bool NoTask, bool NoZed, bool NoZedEntries, IReadOnlyList<string>? Agents);

    internal static Task<int> RunAsync(CommandLine line) => RunCoreAsync(
        new(line.Flag("--yes"), line.Flag("--no-npm"), line.Flag("--no-task"), line.Flag("--no-zed"), line.Flag("--no-zed-entries"),
            line.Value("--agents")?.Split(',', StringSplitOptions.TrimEntries)),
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
        if (selected is null && !defaults)
            selected = await ChooseAsync(input, output, suggested, ct);
        var plan = selected is { Count: 0 }
            ? new SetupPlan.Plan(defaultPlan.Agents, [], [])
            : SetupPlan.Build(checks, selected, options.NoNpm);
        output.WriteLine("Selected agents: " + (plan.Selected.Count == 0 ? "none" : string.Join(", ", plan.Selected)));
        foreach (var agent in plan.Agents.Where(a => plan.Selected.Contains(a.Name) && !a.Available))
            output.WriteLine($"warning: {agent.Harness} was not detected for {agent.Name}.");

        var changed = false;
        if (actions is not null)
        {
            foreach (var action in plan.Npm)
            {
                if (!action.Needed) { output.WriteLine($"{action.Agent}: checked adapter version is already installed."); continue; }
                var command = action.Executable + " " + string.Join(' ', action.Arguments);
                if (!action.CanOffer) { output.WriteLine($"{action.Agent}: {action.Reason} Command: {command}"); continue; }
                output.WriteLine($"Install adapter: {command}");
                if (!defaults && !await ConfirmAsync(input, output, "Run this command", true, ct)) { output.WriteLine("Adapter installation skipped."); continue; }
                var error = await actions.InstallNpmAsync(action, ct);
                if (error is not null) { output.WriteLine($"Adapter installation failed: {error}"); return 1; }
                changed = true; output.WriteLine($"{action.Agent}: npm installation completed.");
            }

            if (options.NoTask) output.WriteLine("Logon task skipped (--no-task).");
            else if (!actions.Windows) output.WriteLine("Logon task skipped: Windows only.");
            else if (plan.Selected.Count == 0) output.WriteLine("Logon task skipped: no agents selected.");
            else
            {
                try
                {
                    var current = await actions.ReadTaskAsync(ct);
                    var args = current.Found ? actions.ParseTaskArguments(current.Arguments) : [];
                    var task = SetupTask.Build(current, actions.ServiceExecutable, args, plan.Selected);
                    if (!task.Needed) output.WriteLine("Logon task already has the required options.");
                    else
                    {
                        output.WriteLine("Register logon task: " + string.Join(' ', new[] { task.Executable }.Concat(task.Arguments).Select(Gorynych.Outside.DetachedProcess.Quote)));
                        if (defaults || await ConfirmAsync(input, output, "Register or update this task", true, ct))
                        {
                            var latest = await actions.ReadTaskAsync(ct);
                            if (latest.Found != current.Found || latest.Executable != current.Executable || latest.Arguments != current.Arguments || latest.ExecutableExists != current.ExecutableExists)
                            { output.WriteLine("Logon task changed during confirmation; run setup again."); return 1; }
                            var (code, said) = actions.InstallTask(task.Executable, task.Arguments);
                            if (code != 0) { output.WriteLine("Logon task registration failed: " + said); return 1; }
                            changed = true; output.WriteLine("Logon task registered.");
                        }
                        else output.WriteLine("Logon task skipped.");
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or UsageException)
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
        // Never report a successful setup while entry editing and the final check are absent.
        output.WriteLine("Setup is not complete yet: Zed entries and final checks are not implemented." + (changed ? " Earlier approved steps completed." : " No changes were made."));
        return 1;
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
