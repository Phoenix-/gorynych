namespace Gorynych.Service;

/// <summary>Interactive setup. Installation steps are added separately; this entry point is safe while incomplete.</summary>
internal static class SetupCommand
{
    internal sealed record Options(bool Yes, bool NoNpm, bool NoTask, bool NoZed, bool NoZedEntries, IReadOnlyList<string>? Agents);

    internal static Task<int> RunAsync(CommandLine line) => RunCoreAsync(
        new(line.Flag("--yes"), line.Flag("--no-npm"), line.Flag("--no-task"), line.Flag("--no-zed"), line.Flag("--no-zed-entries"),
            line.Value("--agents")?.Split(',', StringSplitOptions.TrimEntries)),
        Console.In, Console.Out, !Console.IsInputRedirected, _ => DoctorCommand.CollectAsync());

    internal static async Task<int> RunCoreAsync(Options options, TextReader input, TextWriter output, bool interactive,
        Func<CancellationToken, Task<IReadOnlyList<DoctorCommand.Check>>> diagnose, CancellationToken ct = default)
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

        // Never report a successful install or carry out writes until the remaining steps exist.
        output.WriteLine("Setup is not complete yet: installation, task, Zed and final checks are not implemented. No changes were made.");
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
