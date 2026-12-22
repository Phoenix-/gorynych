# One-command install

**Status:** `doctor`, `setup` and the Windows one-command installation script are built.

The Windows x64 archive includes the Phoenix- Claude and Codex ACP forks, their dependencies
and private Node.js under `adapters/<revision>`. The native CLIs still come from PATH.
See [getting started](getting-started.md) for the manual steps.

CI publishes the Windows service with `-p:RequireAdapterBundle=true`. Even if the entire
`adapters` folder is missing, the distribution reports a damaged installation and skips npm.
CI runs `npm ci --omit=optional --ignore-scripts --no-bin-links` in `tools/adapter-bundle`.
The lockfile pins the GitHub release archives and their transitive dependencies by integrity.
`build.mjs` verifies the Node archive SHA256 and copies the runtime, license and production
files without the optional CLI binaries. To refresh, update the release URLs and lockfile
or the Node version and digest, then synchronize the pins in `CheckedVersions.cs`.
The revision uses the first 16 hex digits of SHA256 over the Node version, LF and LF-normalized
lockfile. Updates reuse identical files and retain earlier revisions for live hosts.
CI extracts the finished zip and checks doctor and ACP initialization with fake CLIs and an empty PATH.
Each revision contains `THIRD-PARTY-NOTICES.md` and the original license files. The npm packages
for Standard Webhooks and the Codex launcher omit files from their source trees. Review the
supplemental copies in `tools/adapter-bundle` when changing those versions. The build checks
the pins and license files, and the smoke test verifies the links after extraction.
Earlier revisions are retained even after rollback cleanup. A host may still need files from
its own revision after a service restart. Cleanup does not infer that a folder is unused
from the absence of a running Node process.

## Shape

The common pattern for developer tools on Windows is a PowerShell script piped from a stable
URL (`irm <url> | iex`), with `curl <url> | sh` on Linux and macOS. Gorynych follows it, with a
thin script and the logic in the executable:

- **`install.ps1`** (later `install.sh`) is a release asset of the
  [nightly](https://github.com/Phoenix-/gorynych/releases/tag/nightly) prerelease, published by the
  same CI run as the archive, together with `SHA256SUMS`. The script and the binaries therefore
  always come from one commit. The stable URL is
  `https://github.com/Phoenix-/gorynych/releases/download/nightly/install.ps1`.
- The script downloads the archive and checks its sha256 against `SHA256SUMS`. It extracts the
  archive to `%LOCALAPPDATA%\Programs\Gorynych`, or runs `update` with it when Gorynych is
  already installed. Then it starts `Gorynych.Service.exe setup` and passes its options through.
  It does nothing else.
- **`Gorynych.Service doctor`** reports the state of the machine. **`Gorynych.Service setup`**
  is the interactive installer. Both are C# in the service executable: testable, AOT, the same on
  every OS, and usable without the script for repair and diagnosis.

## Install on Windows

In Windows PowerShell 5.1 or PowerShell 7, run the interactive installer:

```powershell
irm https://github.com/Phoenix-/gorynych/releases/download/nightly/install.ps1 | iex
```

To pass setup options explicitly, invoke the downloaded script as a script block:

```powershell
& ([scriptblock]::Create((irm https://github.com/Phoenix-/gorynych/releases/download/nightly/install.ps1))) --yes
```

For `irm | iex`, set `GORYNYCH_INSTALL_ARGS` before running the first form, for example
`$env:GORYNYCH_INSTALL_ARGS = '--yes --agents claude-acp,codex-acp'`. Explicit script arguments
take precedence. The environment value accepts literal arguments and quoted strings, not expressions.

To read the script before running it:

```powershell
irm https://github.com/Phoenix-/gorynych/releases/download/nightly/install.ps1 -OutFile .\install.ps1
notepad .\install.ps1
& ([scriptblock]::Create((Get-Content .\install.ps1 -Raw)))
```

The script checks the archive against the `SHA256SUMS` from the same nightly release before
installing or invoking `update`. It passes the setup exit code through as `$LASTEXITCODE`;
when run as a script file, it also exits with that code.

## `doctor`

Run `Gorynych.Service doctor` for the local installation, harnesses, clients and Windows
session, or add `--json` for a JSON object with a `checks` array. `--verbose` includes the
logon task arguments in text output; JSON always includes them. Checks are read-only and
never inspect authentication. Windows-only checks are reported as `skip` on other systems.
Doctor asks the service for read-only status with a bounded deadline. It probes the private
Node and adapters and skips npm in a bundled installation. Without a bundle it reads npm's
version from package metadata. Zed discovery checks known install folders and
a bounded set of running processes. A missing registered task
executable is reported as a failure.

Read-only. One line per check, each with `ok`, `warn`, `missing` or `fail`, and a hint for
anything that is not `ok`. With `--json` it prints a machine-readable form. The exit code is
non-zero only when Gorynych itself cannot run.

- **Gorynych:** the install folder, the running and on-disk build, the pipe, the logon task and
  its options, the data folder ACL, and old `*.old` copies (counted, not removed).
- **Harnesses:** for each of `claude`, `codex`, `node`/`npm`, `claude-agent-acp`, `codex-acp`,
  `kimi`, `dsh` and `omp`, whether it is found on PATH, where, and its version. The version is
  compared with the versions Gorynych was checked against (the adapters' existing
  `CheckedVersions` and minimums, from one shared table). Authentication, accounts and
  subscriptions are never checked ([AGENTS.md](../AGENTS.md)).
- **Clients:** the Zed fork (found, version or commit) and stock Zed, the Gorynych entries in
  Zed's settings, and the state of `acp-beta`. With the fork detected, a missing flag prompts
  you to run setup. The check reports an explicit `"off"` as a valid setting.
- **Windows session:** the current Windows session, other sessions of the same user, and
  whether the logon task's last result points at a session problem. The case seen on R-PC-167,
  `0xC0000142` from a dead disconnected session, gets a direct hint.
  Task Scheduler results show the hexadecimal code and a plain-language label when recognized.
  A running task is healthy. Disabled tasks and trigger problems get warnings.

## `setup`

Each change is shown and requires confirmation unless defaults were explicitly or
non-interactively selected.

Interactive by default. Every step shows what it will do and asks first, with the default in
brackets:

1. **Diagnosis.** Runs `doctor` and shows the result.
2. **Agents.** Choose which agents to set up. The default is Claude ACP and Codex ACP when their
   harnesses are found. Kimi, DeepSeek Harness and Oh My Pi are offered when found. Setup offers
   to add the selection to the service's `settings.json`, preserving existing agents and other keys.
   It also includes any agents and default agent configured in the logon task, and the file's
   existing default agent. For a task with an absolute `--data`, setup updates that data folder's
   settings only after the service has recognized the folder; otherwise it skips the settings write
   and leaves the task allowlist in place. It refuses a relative task `--data` because the task's working directory may differ.
   An empty selection leaves the file alone; a service restart applies changes.
3. **Adapters.** Bundled installations skip npm even if diagnosis was skipped or a file is missing.
   Only builds without the bundle offer the following for missing or outdated adapters:
   `npm install -g <package>@<checked version>`, run on Windows by Node directly with npm-cli.js,
   preferring node.exe next to npm.cmd and falling back to PATH,
   so PowerShell's execution policy does not matter. Without Node, say so and print the adapter command for later.
   Node itself is not installed.
4. **Logon task.** Register it, or update its options, with the options it needs,
   such as `--pipe` or `--data`. Redundant `--acp-v2` and `--upstream-acp-v2 codex-acp` arguments are removed; other selections are retained. After removal, explicit settings.json values take precedence over the defaults. Existing task XML is preserved except for the service
   action's arguments (or its command too if its executable is missing). After the service settings
   are saved, setup offers to remove an existing task `--agents` allowlist, now included in the file.
   If task changes are skipped, the old flag still overrides the file. If the task has a RegistrationTrigger,
   the update prompt says saving starts it; setup does not ask to start it again.
5. **Zed fork.** If it is not found, offer to download and verify the nightly installer from
   [Phoenix-/zed](https://github.com/Phoenix-/zed/releases/tag/nightly). It installs to
   `%LOCALAPPDATA%\Programs\Zed Gorynych`, creates a Start menu shortcut and updates itself.
   Setup detects an installed fork independently of portable copies. If only portable copies
   exist, setup offers migration; the standard folder is upgraded in place. Copies elsewhere
   are left untouched and can be deleted after installation. Close Zed first. Stock Zed is not replaced.
6. **Zed entries.** Offer to add the chosen agents to Zed's `settings.json` as
   `Gorynych: <Agent>` entries. When the Phoenix fork is detected or just installed, the same
   prompt offers to set `feature_flags.acp-beta` to `"on"` if absent. This enables ACP v2
   negotiation for all ACP agents in that Zed. Setup keeps any explicit value. It preserves
   comments and formatting in the JSONC file and backs up an existing file before writing.
   On Unix the backup is owner-only (0600) and the existing file is
   updated in place, retaining its owner and ACL; on Windows the replacement retains the original
   permissions. An existing entry is left alone except
   that setup offers to repair its required `type: custom` field. This
   is the client's configuration, not an agent's, so the rule against editing agent
   configuration does not apply, but nothing is written without a yes.
7. **Start.** Starts the service through the task if it is not already reachable and waits briefly
   for it to answer. `--no-task` skips the task start.
8. **Cleanup.** Once a read-only status check confirms that the running service is the installed build, offer to
   remove old rollback copies and `.gorynych-update-*` staging folders. The newest stamped
   rollback set is retained. If no stamp can be recognized, all candidates are retained; files
   in use on Windows or inaccessible are skipped. On Unix, unlinking an open file leaves its inode available to existing holders.
   Incomplete staging folders are retained because an update or recovery may still be in progress;
   an incomplete newest staging folder prevents cleanup entirely. Deleted and skipped counts count
   each staging folder as one artifact. Setup checks the running build again after confirmation;
   a managed `dotnet` launch does not qualify as an installed service executable.
9. **Final diagnosis.** Runs `doctor` again to show the state after setup and the remaining rollback copies.

Close Zed for the edit, or setup rereads the file just before writing. A concurrent Zed save
between that reread and the write can still overwrite a change.
Similarly, a task changed by another process between its XML export and re-registration may
lose those concurrent changes.

Run again on an installed machine, `setup` acts as repair: it changes only what differs.

**Non-interactive.** `--yes` accepts every default. `--agents claude-acp,codex-acp` chooses
the agents. `--no-zed` skips installing the fork and setting `acp-beta`. `--no-zed-entries`
skips the entire Zed settings edit, including the flag. `--no-npm`, `--no-task` and
`--no-cleanup` skip their respective steps. `irm | iex` cannot pass arguments, so the script
also reads `GORYNYCH_INSTALL_ARGS`, and the docs show the
scriptblock form `& ([scriptblock]::Create((irm <url>))) --yes`. A session without a console,
such as ssh, runs non-interactively and says so.

## Safety

- The binaries are not signed. The archive is checked against `SHA256SUMS` from the same
  release, which guards against a broken download, not against a compromised release.
- The docs also show the careful form: download `install.ps1`, read it, then run it.
- `setup` never edits `~/.claude`, `~/.codex`, `~/.kimi-code` or `~/.dsh`, and never touches
  credentials.

## Stages

1. Done: `doctor`, with the shared table of checked versions.
2. Done: `install.ps1`, plus `SHA256SUMS` and the script as nightly assets in CI.
3. Done: `setup`: agents, adapters, logon task, Zed fork, Zed entries, repair.
4. Done: `getting-started.md` rewritten around the one command. The manual steps stay as a
   reference.
