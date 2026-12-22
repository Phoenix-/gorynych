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
        if (selected is null && !defaults)
            selected = await ChooseAsync(input, output, suggested, ct);
        var plan = selected is { Count: 0 }
            ? new SetupPlan.Plan(defaultPlan.Agents, [], [])
            : SetupPlan.Build(checks, selected, options.NoNpm);
        output.WriteLine("Selected agents: " + (plan.Selected.Count == 0 ? "none" : string.Join(", ", plan.Selected)));
        foreach (var agent in plan.Agents.Where(a => plan.Selected.Contains(a.Name) && !a.Available))
            output.WriteLine($"warning: {agent.Harness} was not detected for {agent.Name}.");

        var changed = false;
        var forkFound = false;
        var startedByRegistration = false;
        if (actions is not null)
        {
            DoctorEnvironment.TaskInfo? settingsTask = null;
            string[] settingsTaskArgs = [];
            var settingsWritten = false;
            string? writtenSettings = null;
            var settingsPath = actions.ServiceSettingsPath;
            if (plan.Selected.Count == 0) output.WriteLine("Service settings skipped: no agents selected.");
            else
            {
                try
                {
                    if (actions.Windows)
                    {
                        settingsTask = await actions.ReadTaskAsync(ct);
                        settingsTaskArgs = settingsTask.Found ? actions.ParseTaskArguments(settingsTask.Arguments) : [];
                    }
                    var taskOptions = ServiceSettings.FromCommandLine(CommandLine.Parse(["serve", .. settingsTaskArgs]));
                    if (taskOptions.Data is { } data && !Path.IsPathFullyQualified(data))
                        throw new InvalidOperationException("The logon task has a relative --data path; use an absolute path before updating service settings.");
                    settingsPath = actions.ServiceSettingsPathFor(taskOptions.Data);
                    if (taskOptions.Data is { } customData && !DataFolder.Recognized(customData))
                        output.WriteLine($"Service settings skipped: {customData} is not yet a Gorynych data folder. Start the service there first, then run setup again; the task --agents will remain unchanged.");
                    else
                    {
                        var original = actions.ReadServiceSettings(settingsPath);
                        var updated = MergeAgents(original, plan.Selected, taskOptions.Agents, taskOptions.DefaultAgent);
                        output.WriteLine($"Update {settingsPath}: agents = {string.Join(", ", updated.Agents)}.");
                        if (defaults || await ConfirmAsync(input, output, "Update service settings", true, ct))
                        {
                            if (settingsTask is not null && !SameTask(settingsTask, await actions.ReadTaskAsync(ct)))
                            { output.WriteLine("Logon task changed during confirmation; run setup again."); return 1; }
                            if (taskOptions.Data is { } confirmedData && !DataFolder.Recognized(confirmedData))
                            { output.WriteLine("Service settings skipped: the data folder is no longer recognized; run setup again after the service starts."); return 1; }
                            actions.WriteServiceSettings(settingsPath, original, updated.Json);
                            changed = true; settingsWritten = true; writtenSettings = updated.Json;
                            output.WriteLine("Service settings updated; restart the service to apply them.");
                            if (options.NoTask && taskOptions.Agents is not null)
                                output.WriteLine("The logon task still overrides agents because --no-task was specified; run setup without --no-task to migrate it.");
                        }
                        else output.WriteLine("Service settings skipped.");
                    }
                }
                catch (Exception e) when (e is System.Text.Json.JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or FormatException or UsageException or System.ComponentModel.Win32Exception or System.Xml.XmlException)
                { output.WriteLine("Cannot safely update service settings: " + e.Message); return 1; }
            }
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
                    if (settingsTask is not null && !SameTask(settingsTask, current))
                    { output.WriteLine("Logon task changed after reading service settings; run setup again."); return 1; }
                    if (!current.Found && plan.Selected.Count == 0)
                    {
                        output.WriteLine("Logon task skipped: no agents selected.");
                    }
                    else
                    {
                        var args = current.Found ? actions.ParseTaskArguments(current.Arguments) : [];
                        if (settingsWritten && args.Contains("--agents") && actions.ReadServiceSettings(settingsPath) != writtenSettings)
                        { output.WriteLine("Service settings changed before task migration; run setup again."); return 1; }
                        var task = SetupTask.Build(current, actions.ServiceExecutable, args, migrateAgents: settingsWritten);
                        if (args.Contains("--agents") && !settingsWritten)
                            output.WriteLine("Existing --agents allowlist is unchanged because service settings were not updated.");
                        else if (args.Contains("--agents"))
                            output.WriteLine("The task's --agents will be removed; its agents were added to service settings.");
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
                                if (!SameTask(current, latest))
                                { output.WriteLine("Logon task changed during confirmation; run setup again."); return 1; }
                                if (settingsWritten && args.Contains("--agents") && actions.ReadServiceSettings(settingsPath) != writtenSettings)
                                { output.WriteLine("Service settings changed during task confirmation; run setup again."); return 1; }
                                var (code, said) = actions.InstallTask(task.Executable, task.Arguments, current);
                                if (code != 0) { output.WriteLine("Logon task registration failed: " + said); return 1; }
                                changed = true; startedByRegistration = current.Found && current.RegistrationTrigger;
                                output.WriteLine(startedByRegistration ? "Logon task registered; its registration trigger starts it." : "Logon task registered.");
                            }
                            else
                            {
                                output.WriteLine("Logon task skipped.");
                                if (args.Contains("--agents") && settingsWritten)
                                    output.WriteLine("The existing task --agents still overrides service settings; run setup again to migrate it.");
                            }
                        }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or UsageException or System.Xml.XmlException)
                { output.WriteLine("Cannot safely update logon task: " + e.Message); return 1; }
            }

            if (options.NoZed) output.WriteLine("Zed fork skipped (--no-zed).");
            else if (!actions.Windows) output.WriteLine("Zed fork download skipped: Windows only.");
            if (!options.NoZed && (actions.Windows || !options.NoZedEntries))
            {
                try
                {
                    var found = (await actions.FindZedAsync(ct)).Where(c => c.Path is not null).ToArray();
                    forkFound = found.Length > 0;
                    var installed = found.FirstOrDefault(c => c.Version == "installed" || c.Version?.EndsWith(" (installed)", StringComparison.Ordinal) == true);
                    var portable = found.Where(c => c.Version == "portable" || c.Version?.EndsWith(" (portable)", StringComparison.Ordinal) == true).Select(c => c.Path!).ToArray();
                    if (actions.Windows && installed is not null) output.WriteLine("Zed fork already installed: " + installed.Path);
                    if (actions.Windows && installed is null)
                    {
                        var migrateInPlace = portable.Any(p => string.Equals(Path.GetFullPath(Path.GetDirectoryName(p)!), Path.GetFullPath(actions.ZedDestination), StringComparison.OrdinalIgnoreCase));
                        if (portable.Length > 0) output.WriteLine("Migrate to the installed Zed fork.");
                        output.WriteLine("Download the Zed fork nightly and install to " + actions.ZedDestination);
                        if (defaults || await ConfirmAsync(input, output, portable.Length > 0 ? "Migrate to the installed Zed fork" : "Download and install the Zed fork", true, ct))
                        {
                            var result = await actions.InstallZedAsync(migrateInPlace, output, ct);
                            if (result.Error is not null) { output.WriteLine(result.Error); return result.Code; }
                            changed = true; output.WriteLine("Zed fork installed."); forkFound = true;
                            portable = portable.Where(p => !string.Equals(Path.GetFullPath(Path.GetDirectoryName(p)!), Path.GetFullPath(actions.ZedDestination), StringComparison.OrdinalIgnoreCase)).ToArray();
                        }
                        else { output.WriteLine("Zed fork skipped."); portable = []; }
                    }
                    if (actions.Windows && (installed is not null || forkFound))
                        foreach (var copy in portable) output.WriteLine("Portable Zed fork can be deleted: " + copy);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    output.WriteLine("Cannot determine Zed fork state: " + e.Message);
                    if (actions.Windows) return 1;
                }
            }
        }
        if (actions is not null)
        {
            if (options.NoZedEntries) output.WriteLine("Zed entries skipped (--no-zed-entries).");
            else if (plan.Selected.Count == 0 && !forkFound) output.WriteLine("Zed entries skipped: no agents selected.");
            else
            {
                try
                {
                    var original = actions.ReadSettings();
                    var entries = SetupZedEntries.Build(original ?? "{}", plan.Selected, actions.ServiceExecutable, enableAcpBeta: forkFound);
                    foreach (var name in entries.Existing) output.WriteLine($"{name}: existing entry left unchanged.");
                    if (entries.AcpBetaProblem is not null)
                        output.WriteLine("Cannot enable ACP v2 in the Zed fork: " + entries.AcpBetaProblem);
                    if (entries.Added.Count == 0 && entries.Fixed.Count == 0 && !entries.AcpBetaAdded)
                    {
                        if (plan.Selected.Count == 0) output.WriteLine("Zed entries skipped: no agents selected.");
                        else output.WriteLine("Zed entries already exist.");
                    }
                    else
                    {
                        if (entries.Added.Count > 0) output.WriteLine("Add to " + actions.SettingsPath + ": " + string.Join(", ", entries.Added));
                        if (entries.Fixed.Count > 0) output.WriteLine("Set type to custom in " + actions.SettingsPath + ": " + string.Join(", ", entries.Fixed));
                        if (entries.AcpBetaAdded)
                            output.WriteLine($"Set feature_flags.acp-beta to on in {actions.SettingsPath}. This enables ACP v2 negotiation for all ACP agents in the Zed fork.");
                        if (defaults || await ConfirmAsync(input, output, "Apply these Zed settings changes", true, ct))
                        {
                            var backup = actions.WriteSettings(original, entries.Text);
                            changed = true;
                            output.WriteLine(backup is null ? "Zed settings updated." : "Zed settings updated; backup: " + backup);
                        }
                        else output.WriteLine("Zed settings changes skipped.");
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
            if (options.NoCleanup) output.WriteLine("Rollback cleanup skipped (--no-cleanup).");
            else changed |= await CleanRollbackAsync(actions, input, output, defaults, ct);

            if (defaults || await ConfirmAsync(input, output, "Run doctor again", true, ct))
            {
                output.WriteLine("Final diagnosis:");
                var finalChecks = await diagnose(ct);
                foreach (var check in finalChecks) output.WriteLine(DoctorCommand.FormatLine(check));
                if (finalChecks.Any(c => c.Status == "fail")) return 1;
            }
            else output.WriteLine("Final diagnosis skipped.");
        }
        output.WriteLine(changed ? "Setup steps completed." : "No changes were made.");
        return 0;
    }

    static bool SameTask(DoctorEnvironment.TaskInfo a, DoctorEnvironment.TaskInfo b) =>
        a.Found == b.Found && a.Executable == b.Executable && a.Arguments == b.Arguments &&
        a.ExecutableExists == b.ExecutableExists && a.RegistrationTrigger == b.RegistrationTrigger;

    internal static (string Json, string[] Agents) MergeAgents(string? original, IReadOnlyList<string> selected,
        IReadOnlyList<string>? taskAgents = null, string? taskDefault = null)
    {
        if (original is not null)
        {
            using var document = System.Text.Json.JsonDocument.Parse(original);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) throw new FormatException("expected a JSON object");
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
                if (!keys.Add(property.Name)) throw new FormatException($"duplicate key: {property.Name}");
        }
        var root = original is null ? new System.Text.Json.Nodes.JsonObject() : System.Text.Json.Nodes.JsonNode.Parse(original)?.AsObject() ?? throw new System.Text.Json.JsonException("Expected an object.");
        var names = new List<string>();
        if (root.TryGetPropertyValue("agents", out var existing))
        {
            if (existing is not System.Text.Json.Nodes.JsonArray array) throw new System.Text.Json.JsonException("agents must be an array.");
            foreach (var item in array)
            {
                if (item is not System.Text.Json.Nodes.JsonValue value || !value.TryGetValue<string>(out var name) || name is null) throw new System.Text.Json.JsonException("agents must contain strings.");
                names.Add(name);
            }
        }
        void Add(string? name) { if (name is not null && !names.Contains(name, StringComparer.Ordinal)) names.Add(name); }
        foreach (var name in taskAgents ?? []) Add(name);
        if (root.TryGetPropertyValue("defaultAgent", out var fileDefault))
        {
            if (fileDefault is not System.Text.Json.Nodes.JsonValue value || !value.TryGetValue<string>(out var name) || name is null)
                throw new FormatException("defaultAgent must be a string");
            Add(name);
        }
        Add(taskDefault);
        foreach (var name in selected) Add(name);
        root["agents"] = new System.Text.Json.Nodes.JsonArray(names.Select(n => (System.Text.Json.Nodes.JsonNode?)System.Text.Json.Nodes.JsonValue.Create(n)).ToArray());
        var json = root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, TypeInfoResolver = Gorynych.Acp.AcpJson.TextOptions.TypeInfoResolver }) + Environment.NewLine;
        var parsed = ServiceSettings.ValidateContent(json, CommandLine.Parse(["serve"]));
        ServiceOptions.ValidateOfferedAgent(taskDefault, parsed.Agents);
        return (json, names.ToArray());
    }

    static async Task<bool> CleanRollbackAsync(ISetupActions actions, TextReader input, TextWriter output, bool defaults, CancellationToken ct)
    {
        try
        {
            var target = await actions.CheckCleanupTargetAsync(ct);
            if (target is null)
            {
                output.WriteLine("Rollback cleanup skipped: the running service and installed build could not be confirmed equal.");
                return false;
            }

            var cleanup = actions.PrepareCleanup(target.Install);
            var candidates = cleanup.Files.Count + cleanup.Directories.Count;
            if (candidates == 0)
            {
                output.WriteLine($"Rollback cleanup: 0 deleted, 0 skipped; {cleanup.Kept} retained." +
                    (cleanup.NewestStamp is null && cleanup.Kept > 0 ? " No rollback stamp could be recognized." : ""));
                return false;
            }

            output.WriteLine($"Clean {candidates} old rollback files and update folders in {target.Install}; keep the newest set ({cleanup.NewestStamp}).");
            if (!defaults && !await ConfirmAsync(input, output, "Remove these old rollback artifacts", true, ct))
            {
                output.WriteLine("Rollback cleanup skipped.");
                return false;
            }
            if (await actions.CheckCleanupTargetAsync(ct) != target)
            {
                output.WriteLine("Rollback cleanup skipped: the running service or installed build changed.");
                return false;
            }

            var result = actions.ApplyCleanup(cleanup);
            output.WriteLine($"Rollback cleanup: {result.Deleted} deleted, {result.Skipped} skipped; {cleanup.Kept} retained.");
            return result.Deleted != 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        {
            output.WriteLine("Rollback cleanup skipped: " + e.Message);
            return false;
        }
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
