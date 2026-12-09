# One-command install

**Status:** `doctor` and the interactive `setup` command are built. The one-command installation script is planned.

Why: since the agents moved to the upstream ACP adapters, a working setup takes several
manual steps spread over [getting-started.md](getting-started.md). You install Gorynych from a
zip, register the logon task, install Node and two npm adapters at checked versions, install the
Zed fork, and add the agent entries to Zed. Each step can fail in its own way: an outdated
service, a missing adapter, a stuck RDP session that keeps the logon task from starting.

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

## `doctor`

Run `Gorynych.Service doctor` for the local installation, harnesses, clients and Windows
session, or add `--json` for a JSON object with a `checks` array. `--verbose` includes the
logon task arguments in text output; JSON always includes them. Checks are read-only and
never inspect authentication. Windows-only checks are reported as `skip` on other systems.
Doctor asks the service for read-only status with a bounded deadline and reads npm's version
from its package metadata without starting npm. Zed discovery checks known install folders and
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
- **Clients:** the Zed fork (found, version or commit) and stock Zed, and which Gorynych entries
  each one's `settings.json` has.
- **Windows session:** the current Windows session, other sessions of the same user, and
  whether the logon task's last result points at a session problem. The case seen on R-PC-167,
  `0xC0000142` from a dead disconnected session, gets a direct hint.

## `setup`

Each change is shown and requires confirmation unless defaults were explicitly or
non-interactively selected.

Interactive by default. Every step shows what it will do and asks first, with the default in
brackets:

1. **Diagnosis.** Runs `doctor` and shows the result.
2. **Agents.** Choose which agents to set up. The default is Claude ACP and Codex ACP when their
   harnesses are found. Kimi, DeepSeek Harness and Oh My Pi are offered when found.
3. **Adapters.** For a chosen ACP agent whose adapter is missing or at another version, offer
   `npm install -g <package>@<checked version>`, run on Windows by Node directly with npm-cli.js,
   preferring node.exe next to npm.cmd and falling back to PATH,
   so PowerShell's execution policy does not matter. Without Node, say so and print the adapter command for later.
   Node itself is not installed.
4. **Logon task.** Register it, or update its options, with the flags the chosen agents need,
   such as `--upstream-acp-v2 codex-acp`. Existing task XML is preserved except for the service
   action's arguments (or its command too if its executable is missing). An existing `--agents`
   allowlist is widened only for an explicit selection. If the task has a RegistrationTrigger,
   the update prompt says saving starts it; setup does not ask to start it again.
5. **Zed fork.** If it is not found, offer to download the fork's nightly
   (`zed-gorynych-windows-x64.zip` from
   [Phoenix-/zed](https://github.com/Phoenix-/zed/releases/tag/nightly)), check it and unpack it to
   `%LOCALAPPDATA%\Programs\Zed Gorynych`. Stock Zed is reported but not replaced.
6. **Zed entries.** Offer to add the chosen agents to Zed's `settings.json` as
   `Gorynych: <Agent>` entries. The file is JSONC: comments and formatting are kept. A backup
   goes next to it first. On Unix the backup is owner-only (0600) and the existing file is
   updated in place, retaining its owner and ACL; on Windows the replacement retains the original
   permissions. An existing entry is left alone except
   that setup offers to repair its required `type: custom` field. This
   is the client's configuration, not an agent's, so the rule against editing agent
   configuration does not apply, but nothing is written without a yes.
7. **Check.** Starts the service through the task if it is not already reachable, waits briefly
   for it to answer, and runs `doctor` again. `--no-task` skips the task start.

Close Zed for the edit, or setup rereads the file just before writing. A concurrent Zed save
between that reread and the write can still overwrite a change.
Similarly, a task changed by another process between its XML export and re-registration may
lose those concurrent changes.

Run again on an installed machine, `setup` acts as repair: it changes only what differs.

**Non-interactive.** `--yes` accepts every default. `--agents claude-acp,codex-acp` chooses
the agents. `--no-zed`, `--no-zed-entries`, `--no-npm` and `--no-task` skip steps. `irm | iex`
cannot pass arguments, so the script also reads `GORYNYCH_INSTALL_ARGS`, and the docs show the
scriptblock form `& ([scriptblock]::Create((irm <url>))) --yes`. A session without a console,
such as ssh, runs non-interactively and says so.

## Safety

- The binaries are not signed. The archive is checked against `SHA256SUMS` from the same
  release, which guards against a broken download, not against a compromised release.
- The docs also show the careful form: download `install.ps1`, read it, then run it.
- `setup` never edits `~/.claude`, `~/.codex`, `~/.kimi-code` or `~/.dsh`, and never touches
  credentials.

## Stages

1. `doctor`, with the shared table of checked versions.
2. `install.ps1`, plus `SHA256SUMS` and the script as nightly assets in CI.
3. `setup`: agents, adapters, logon task, Zed fork, Zed entries, repair.
4. `getting-started.md` rewritten around the one command. The manual steps stay as a
   reference.
