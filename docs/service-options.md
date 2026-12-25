# Typed service options

**Status:** stages 1 and 2 implemented.

Before stage 1, each service option existed as a string in three places.

- **The command line.** The former parser knew each command's options and checked fixed values.
  Before stage 1, `Program.cs` and the starters read options directly with
  `line.Value("--x")` and `line.Flag("--x")`.
- **`<data>/settings.json`.** These are the per-machine options, with
  [a schema](schemas/service-settings.schema.json). Before stage 1, `ServiceSettings.Load` turned the file back
  into arguments and parsed them alongside the explicit ones.
- **`<data>/service-options.json`.** Version 1 stores the explicit behavioral arguments of the
  last start that acquired the service mutex. Detached management starters replay those arguments; it is not a configuration layer.

The precedence rules (explicit flag over file over default) and the conversions were spread over
`Program.cs`, `ServiceSettings`, `ServiceLaunch`, `ManagementCommand`, `UpdateCommand`,
`StatusCommand` and `SetupTask`. Stage 1 centralizes binding and precedence in the shared typed model.
Stage 2 declares commands, validation and help with System.CommandLine. Remembered arguments remain in version 1 for rollback compatibility.

## Standards

- **[Microsoft.Extensions.Configuration](https://learn.microsoft.com/dotnet/core/extensions/configuration)**
  layers sources over one another and binds the result to typed options. Its
  [binder source generator](https://learn.microsoft.com/dotnet/core/extensions/configuration-generator)
  (`EnableConfigurationBindingGenerator`) works without reflection, so the service stays
  Native AOT compatible.
- **[System.CommandLine](https://learn.microsoft.com/dotnet/standard/commandline/)** is .NET's
  command-line parser. It handles subcommands, help, validation, response files and tab
  completion. Its parse result feeds the configuration as the highest layer. The configuration's
  own command-line provider needs a value after every key and switch mappings for flags, which
  fits flags such as `--no-peers` badly.
- **Not the Generic Host** (`Microsoft.Extensions.Hosting`). It offers four things, and none of
  them pays off here:
  - **Dependency injection.** The service has none and composes the conductor and adapters
    explicitly.
  - **Lifetime management.** It targets Windows services and systemd. Gorynych runs as a logon
    task in the user's interactive session, because the agents need the user's profile and
    desktop.
  - **`ILogger`.** We have `ServiceLog`.
  - **Startup cost.** Most commands (`doctor`, `setup`, `update`, `status`, the bridge, `peers`)
    are short-lived and would pay startup time and binary size for nothing.

  `UseSystemd` may be worth a look on Linux later, as a separate question.

At implementation time, take the current stable package versions that support `net10.0` and AOT
(checked 2026-12-10: Configuration 11.0.1, System.CommandLine 3.0.1). Confirm with an AOT publish
that the build adds no trim or AOT warnings.

## Model

- **`ServiceOptions`**, a record in `src/Shared`, holds every service option with its type:
  - `string[]? Agents`;
  - `TimeSpan? UnloadAfter`;
  - `AhpSetting Ahp`;
  - `HostsSetting Hosts`;
  - `bool NoPeers`, `bool PeerTurnReplies`;
  - `IReadOnlySet<string> UpstreamAcpV2`;
  - and the rest.

  The record also owns the derived values: the offered and
  default agent check, the arguments for each adapter host (today's `AdapterArguments`), and the
  arguments to remember. The record is everything the service reads. `Program.cs` builds
  `ConductorOptions` and the adapters from it alone.
- **File keys.** `settings.json` uses flat camelCase keys with values described by its schema.
  Removed legacy file keys are ignored on load; removed command-line options are no longer accepted.
  The ignored keys are `peerTurnReplies`, `completionAuto`, `completionProject`, `completionGroup`,
  `completionInstance`, `completionObserveProject`, `completionObserveGroup` and
  `completionObserveInstance`.
- **The layers, lowest first:**
  1. built-in defaults;
  2. `settings.json`;
  3. the explicit options of this command line, including remembered arguments replayed by a
     detached management starter (`start --all` or `update`).

  A logon-task start uses the task's registered arguments and `settings.json`, including when
  a starter runs that task. It records those explicit arguments as the new remembered options.
  The remembered options keep their present meaning: a `restart`
  after a manual `--hosts off` still runs with hosts off. `pipe`, `data` and `console` stay
  command-line only and are never remembered.
- **Errors stay as strict as today.** An unknown key, a malformed file or an invalid value
  stops startup with exit code 2. The message names the file and the key, and the starters check
  before a detached launch. The binder is run with `ErrorOnUnknownConfiguration`. Values the
  binder cannot express are read from the configuration section and checked by the record:
  `upstreamAcpV2` (a boolean or an array) and `ahp` (`"on"`, `"off"` or a port). Configuration
  stores everything as strings, so the JSON types are checked as the file is read, as today: a
  boolean written as `"true"` stays an error.
- **Hosted steering.** `hostedSteering` or `--hosted-steering` enables the [local pending steering experiment](session-runtime.md#local-acp-v2-pending-steering) with hosts, ACP v2 and upstream Claude ACP v2. Off by default. Stores submitted text and receipts in the coordination database. Use an isolated pipe and data directory for testing. Older builds reject the new settings key.
- **Native capture.** `nativeCapture` or `--native-capture` opts into [diagnostic SQLite capture](native-cut-storage.md#background-capture-experiment) for hosted upstream ACP v2. Off by default. This stores an extra copy of conversation data.
- **Journal diagnostics.** `journalShadow` defaults to false (single v2 writer). Setting it to true keeps primary writes in v1 and adds a v2 diagnostic copy. Removing the key enables single v2 writes. See [offline replay and shadow writing](journal-replay.md) before enabling it.
- **Protocol defaults.** `acpV2` defaults to true; `upstreamAcpV2` defaults to `["codex-acp"]`. Set either to false to opt out. Claude ACP remains v1 by default pending ACP #1261. Empty arrays are invalid. AHP remains off.
- **The status snapshot stays.** `status` shows each supplied value and its source (`file` or
  `flag`). The source is the highest provider that has the key.

## Stages

1. **The typed record and configuration, on the current parser.**
   - `settings.json`, then the explicit options, go into a `ConfigurationBuilder`: the JSON
     provider, then an in-memory layer built from the parsed command line. The result binds to
     `ServiceOptions`.
   - `ServiceSettings.Load` no longer turns the file into arguments.
   - Every reader of service options takes the record: `Program.cs`, `ServiceLaunch`, `status`,
     `update`, `start`, `SetupTask` and the host generation.
   - `CommandLine` stays as the parser.
   - No behaviour or message changes. The existing tests pass unchanged, except where they read
     options through `CommandLine`.
   - New tests cover:
     - binding each key;
     - precedence;
     - the error for each kind of bad value;
     - the source in the snapshot;
     - that an existing `settings.json` and existing task arguments give the same effective
       options as before.
2. **System.CommandLine and compatible remembered arguments.**
   - Every command is declared in System.CommandLine:
     - the service (no command, or `serve`);
     - `acp`, `peers`, `host`, `status`, `doctor`, `setup`, `stop`, `start`, `update`, `restart`,
       `shutdown`, `task`, `peer` and `ahp`.
   - The rules carry over:
     - usage on `--help`, `-h` or `/?`, and on a wrong line, with exit code 2;
     - a value that is never empty and never an option;
     - an option given twice is an error, except `--env`;
     - `peer add <machine> -- <command>`;
     - the optional value of `--upstream-acp-v2`;
     - the duration syntax of `--timeout`.
   - `CommandLine.cs` is removed.
   - `service-options.json` remains `schemaVersion: 1` with an `arguments` array. Detached
     management starters replay it as explicit arguments; invalid files are ignored with a diagnostic.
     A task start uses the task's registered arguments.
   - The usage text in `service-protocol.md` and `getting-started.md` is regenerated from the
     declarations.

Each stage is one PR. After each one, `service-protocol.md` (Endpoint) and `getting-started.md`
(the data folder) are updated to match.
