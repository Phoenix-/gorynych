# Getting started

Gorynych is a cockpit for several native AI coding agents, with a per-machine service and an
ACP client such as Zed. It keeps sessions and lets agents work together on your machine.

## Install Gorynych

On Windows 10 1809 or later, x64, run this in Windows PowerShell 5.1 or PowerShell 7:

```powershell
irm https://github.com/Phoenix-/gorynych/releases/download/nightly/install.ps1 | iex
```

The installer checks the nightly archive's checksum and installs or updates Gorynych in
`%LOCALAPPDATA%\Programs\Gorynych`, then runs `setup`. Setup shows its diagnosis and asks which
agents to use. It defaults to Claude ACP and Codex ACP when their harnesses are found; Kimi,
DeepSeek Harness and Oh My Pi can also be chosen when found. It first offers to add the selection
to the service's `settings.json`, preserving existing agents and other settings; a service restart
applies this selection. It then offers to register or update the
logon task, download the Zed fork, and add entries to Zed's settings. If the fork is found or
installed, the Zed settings offer also enables `acp-beta` when it is absent, allowing ACP v2
negotiation for all ACP agents; an explicit value is preserved. Finally, setup offers to start the
service through the task and run doctor again. The archive includes private Node.js and both
ACP adapters. Setup leaves global npm packages and agent authentication alone.

Check the result at any time:

```powershell
& "$env:LOCALAPPDATA\Programs\Gorynych\Gorynych.Service.exe" doctor
```

For setup arguments, non-interactive use and downloading and reading the script first, see
[one-command install](install.md#install-on-windows). You can also follow the
[manual installation](#manual-installation) below.

On Unix, instance locks live in the protected data folder. A service checks for an existing socket before binding; simultaneous first starts with different data folders can still race.

On Linux and macOS the service builds, but no one-command installer or release archive is
published for them yet.

## What you need

- The agents you want, installed, on your `PATH` and working with their native configuration. Any
  subset works:
  - Claude Code: `claude`.
  - Kimi Code: `kimi`.
  - Codex CLI: `codex`.
  - DeepSeek Harness: `dsh`, from `npm install -g @deepseek-ai/dsh` (it needs Node.js on your
    `PATH`), configured through DSH's native tools.
  - Oh My Pi: `omp`.
- An ACP client. This guide uses Zed.

Set up login or API access using each harness's own tools and verify it works there first.
Gorynych does not manage authentication, select providers or impose a billing method.

Gorynych runs these agents as they are, with that configuration, and never edits their own
configuration (`~/.claude`, `~/.codex`, `~/.kimi-code`, `~/.dsh`). The first time Gorynych starts
DSH, DSH creates its own `acp` profile in `~/.dsh/profiles/acp`, as any `dsh acp` does.

## Manual installation

Use these steps if you prefer to set things up yourself. Every push to `main` that passes CI
publishes a Windows build on the [nightly](https://github.com/Phoenix-/gorynych/releases/tag/nightly)
prerelease. In PowerShell, download the archive and its checksums from that release:

```powershell
$zip = "$env:TEMP\gorynych-windows-x64.zip"
$sums = "$env:TEMP\Gorynych-SHA256SUMS"
Invoke-WebRequest -UseBasicParsing https://github.com/Phoenix-/gorynych/releases/download/nightly/gorynych-windows-x64.zip -OutFile $zip
Invoke-WebRequest -UseBasicParsing https://github.com/Phoenix-/gorynych/releases/download/nightly/SHA256SUMS -OutFile $sums
$entry = @(Get-Content $sums | Where-Object { $_ -match '^[a-fA-F0-9]{64}  gorynych-windows-x64\.zip$' })
if ($entry.Count -ne 1 -or (Get-FileHash $zip -Algorithm SHA256).Hash -ne $entry[0].Substring(0, 64)) {
    throw 'The archive does not match SHA256SUMS.'
}
$service = "$env:LOCALAPPDATA\Programs\Gorynych\Gorynych.Service.exe"
if (Test-Path -LiteralPath $service -PathType Leaf) {
    & $service update $zip
    if ($LASTEXITCODE -ne 0) { throw "Gorynych update failed (exit $LASTEXITCODE)." }
} else {
    Expand-Archive $zip "$env:LOCALAPPDATA\Programs" -Force
}
```

This gives `%LOCALAPPDATA%\Programs\Gorynych`, which holds `Gorynych.Service.exe` and
`outside\Gorynych.Outside.exe`. Any other folder works too; the paths below then change with it.

For an existing installation, use [`update`](#with-update) instead of extracting over running
files. The service keeps running after Zed quits; agents outside Gorynych start the outside
server themselves.

The binaries are not signed. A zip downloaded with a browser carries the Mark of the Web, and
Explorer's "Extract All" copies it to every file. `Expand-Archive` and `tar` do not. Files with
the mark may get a SmartScreen warning when you start them yourself. Clear the mark with
`Unblock-File`, on the zip before extracting or afterwards:

```powershell
Get-ChildItem "$env:LOCALAPPDATA\Programs\Gorynych" -Recurse -File | Unblock-File
```

### Or build from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) and, for Native AOT, Visual
Studio or its Build Tools with the "Desktop development with C++" workload. Native AOT finds
the C++ linker through `vswhere.exe`, which is not on `PATH` by default. In a clone of the
repository, with the service stopped ([Update](#update) says how):

```powershell
$env:PATH += ";${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
dotnet publish src/Gorynych.Service -c Release -r win-x64 -p:PublishAot=true -o "$env:LOCALAPPDATA\Programs\Gorynych"
dotnet publish src/Gorynych.Outside -c Release -r win-x64 -p:PublishAot=true -o "$env:LOCALAPPDATA\Programs\Gorynych\outside"
```

### Register the logon task

For a new task, register it with the options needed by Codex ACP:

```powershell
& "$env:LOCALAPPDATA\Programs\Gorynych\Gorynych.Service.exe" task install
```

It starts the service in your Windows session at logon and lets a bridge started over SSH
start it there. If a task already exists, use [`setup`](#repair-and-diagnosis) to update its
options while preserving its other settings. See [the task and its options](external-clients.md#setting-up-the-remote-machine).

### Install the ACP adapters

The Windows distribution already includes both forks. Install the native CLIs on PATH.
Use `--claude-acp-executable` or `--codex-acp-executable` to override a bundled adapter.
The private runtime is for these two adapters only.

For **source builds without the bundle**, install [Node.js](https://nodejs.org/en/download) and npm, then
open a fresh terminal. Run these commands for the agents you want. The checked adapter versions below come from the
[shared version table](../src/Gorynych.Acp/Hosting/CheckedVersions.cs); `claude-acp` also needs
Claude Code 2.1.328 or newer.

```powershell
npm.cmd install -g @agentclientprotocol/claude-agent-acp@0.117.1
npm.cmd install -g @agentclientprotocol/codex-acp@2.15.0
```

Kimi, DeepSeek Harness and Oh My Pi use their own installed harnesses instead of these two npm
adapters. Install and configure only the agents you use.

### Set up Zed

Two choices:

- **The Zed fork.** Its [nightly installer](https://github.com/Phoenix-/zed/releases/tag/nightly)
  (`zed-gorynych-setup-<build>.exe`) picks up sessions that agents start and shows child sessions
  under their parent. It installs per user to `%LOCALAPPDATA%\Programs\Zed Gorynych`, creates a
  Start menu shortcut and updates itself. Close Zed before migrating a portable copy in that
  folder. Portable copies update manually. The fork uses its own database and shares Zed's
  settings, `%APPDATA%\Zed\settings.json`.
- **Stock [Zed](https://zed.dev).** It works through the same bridge, but without the automatic
  pickup and without the tree: sessions made by agents show up only through "Import threads".

In Zed run `zed: open settings file` from the command palette and add the agents:

```json
{
  "agent_servers": {
    "Gorynych: Claude ACP": {
      "type": "custom",
      "command": "~\\AppData\\Local\\Programs\\Gorynych\\Gorynych.Service.exe",
      "args": ["acp", "--agent", "claude-acp"],
      "auto_import_sessions": true
    },
    "Gorynych: Kimi": {
      "type": "custom",
      "command": "~\\AppData\\Local\\Programs\\Gorynych\\Gorynych.Service.exe",
      "args": ["acp", "--agent", "kimi"],
      "auto_import_sessions": true
    },
    "Gorynych: Codex ACP": {
      "type": "custom",
      "command": "~\\AppData\\Local\\Programs\\Gorynych\\Gorynych.Service.exe",
      "args": ["acp", "--agent", "codex-acp"],
      "auto_import_sessions": true
    },
    "Gorynych: DeepSeek Harness": {
      "type": "custom",
      "command": "~\\AppData\\Local\\Programs\\Gorynych\\Gorynych.Service.exe",
      "args": ["acp", "--agent", "dsh"],
      "auto_import_sessions": true
    },
    "Gorynych: Oh My Pi": {
      "type": "custom",
      "command": "~\\AppData\\Local\\Programs\\Gorynych\\Gorynych.Service.exe",
      "args": ["acp", "--agent", "omp"],
      "auto_import_sessions": true
    }
  }
}
```

- Leave out the agents you do not use.
- Zed turns a leading `~` in `command` into the home folder of the machine where the agent
  runs; it expands nothing else, neither `%LOCALAPPDATA%` nor anything in `args` or `env`. So
  the same entries work on another machine in a remote project
  ([external-clients.md](external-clients.md#in-a-remote-project)).
- `auto_import_sessions` exists only in the fork. Stock Zed does not know it and ignores it.
- `default_config_options` is a stock Zed setting. It sets an agent's selectors for new
  threads, for example `"default_config_options": { "mode": "auto" }` for Codex. Zed applies it
  after `session/new`, so it also wins over Gorynych's own defaults for the same option.
- **Gorynych's defaults for new sessions** are per agent and per machine, in
  `%LOCALAPPDATA%\Gorynych\session-defaults.json` (the service's data folder), never in an
  agent's own configuration. They apply to new GUI threads, AHP sessions and `spawn_session`
  children, and never to an existing session when it is loaded or resumed. Example for DeepSeek
  Harness:

  ```json
  {
    "agents": {
      "dsh": {
        "configOptions": {
          "model": "[\"deepseek-official\",\"deepseek-flash\"]",
          "reasoning_effort": "high"
        }
      }
    }
  }
  ```

  Only model and model-related options are allowed, model first; permission modes keep their
  own selectors and checks. A missing file leaves every agent on its own choices. Restart the
  service after editing it; a malformed file stops the start with the reason. The full rules are
  in [service-protocol.md](service-protocol.md#default-session-configuration).
- Put per-machine service options in `%LOCALAPPDATA%\Gorynych\settings.json`, separate from
  `session-defaults.json`. The minimal `acp --agent` entries above then work for every starter:

  ```json
  {
    "$schema": "https://raw.githubusercontent.com/Phoenix-/gorynych/main/docs/schemas/service-settings.schema.json",
    "agents": ["claude-acp", "codex-acp", "kimi", "dsh", "omp"],
    "unloadAfter": 10,
    "claudeTransport": "headless"
  }
  ```

  `claudeTransport` applies to the native `claude` adapter, not `claude-acp`. Restart the service
  after editing. Flags passed by the starter override file values; options after
  `--agent` apply only when that bridge starts the service. See [service options](service-protocol.md#endpoint).

`Gorynych.Service.exe acp --agent …` is a small bridge. It starts the service if it is not
running, then passes ACP between Zed and the service. The service keeps running after Zed
quits and serves every client.

## Repair and diagnosis

Run the setup command again to repair the installation, or run doctor for a read-only diagnosis:

```powershell
& "$env:LOCALAPPDATA\Programs\Gorynych\Gorynych.Service.exe" setup
& "$env:LOCALAPPDATA\Programs\Gorynych\Gorynych.Service.exe" doctor
```

After an RDP disconnect, a logon task result of `0xC0000142` or another disconnected or down
session of your user can mean the task starts in a dead session. Doctor calls this out; end the
disconnected session or reboot, then run setup or doctor again. See
[doctor and setup](install.md#doctor) for details.

## Your first session

1. Open the folder you want to work in (File > Open Folder…).
2. In the Agent Panel's new-thread menu, pick an entry you configured, such as
   "Gorynych: Claude ACP", "Gorynych: Codex ACP", "Gorynych: Kimi", "Gorynych: DeepSeek
   Harness" or "Gorynych: Oh My Pi".
3. Write the first prompt.

Approvals, questions and the agent's answers come into the thread as with any ACP agent.

The default Claude ACP and Codex ACP entries use the bundled forks in the Windows distribution
and adapters from PATH in unbundled builds. Their current preview
behavior is documented under [Claude ACP](adapters.md#claude-acp-preview) and
[Codex ACP](adapters.md#codex-acp-preview). The following Claude and Codex details apply to the
alternative native `claude` and `codex` adapters, selected explicitly with those agent names.

**Native Claude** runs headless by default: the unmodified `claude -p` with your native configuration
([adapters.md](adapters.md#claude-code)). Its thread has three
selectors: **mode** (`Ask`, `Accept edits`, `Plan`, `Auto` where the model has it, and `Full
access`), **model** and **reasoning effort**. A change applies at once and stays with the session.
**Claude's `Full access` asks you nothing:** any command, any file, outside the folder too; you
choose it per thread, between turns. The first time Claude works in a folder you have not
trusted in Claude Code, Gorynych asks in the thread whether to trust it.

You can select the interactive transport explicitly with `--claude-transport tui`; sessions
carry over. Neither transport imposes a login or billing method.

**Only with `--claude-transport tui`: Claude asks once about development channels.** In the TUI,
other agents' questions reach a running Claude session through Claude Code's development
channels, a research preview. With them on, Claude Code shows a notice at every launch that
needs Enter, so before the first such launch Gorynych asks in the thread:

- **Allow:** Gorynych starts Claude with the channel and confirms the notice on each launch.
- **Don't allow:** Claude runs without the channel. Other agents' questions and child sessions'
  reports reach it as ordinary turns.

The answer is kept in `%LOCALAPPDATA%\Gorynych\claude\channels.json`. To be asked again, delete
that file and restart the service (`Gorynych.Service.exe shutdown`, then reopen Zed): a running
service keeps the answer it read. If you dismiss the question, that launch runs without the channel and Gorynych asks
again later ([adapters.md](adapters.md#consent-to-development-channels)). The headless transport
needs no channel and never asks this.

**Native Codex** has three selectors in the thread:

- **mode:** `read-only`, `auto`, `auto-review` ("Approve for me", Codex's automatic reviewer) or
  `full-access`.
- **model.**
- **reasoning effort.**

A new thread starts with your own Codex defaults, and a change applies from the next prompt
([adapters.md](adapters.md#modes-models-and-effort)). **Kimi** has its own model, thinking and
mode selectors.

**DeepSeek Harness** has three selectors: **mode**, **model** and **reasoning effort**. The mode
is `read-only` for every new thread, or `full-access`, which you choose per thread.

In `read-only` its shell is read-only, so DSH's Windows sandbox never changes a folder's
permissions. `read-only` protects your files from changes; it does not stop the agent from
reading secrets or sending them over the network.

- Commands that only read run without asking: searches, `git status`, `git diff`, `git log`.
- Commands that write cannot run, so builds, tests and package installs are not available in a
  DeepSeek session. Gorynych refuses them without asking you, and the agent is told so up front.
- Every file the agent writes or edits with its file tools asks you first. The card names the
  file, shows the change, and says why the agent wants to write it.

**`full-access` asks you nothing.** The agent runs any command and writes any file, anywhere
on your disk, without a single question, as Codex's `full-access` does: builds, tests and
installs work. It changes no folder's permissions. Switch the mode between turns; a thread
made in `dsh web`, or in Gorynych before full access existed, keeps the permissions DSH gave it
and shows them instead.

- Its sessions are DSH's own and live in `~/.dsh`, so `dsh web` shows them too. A session can be
  open in only one of them at a time: Gorynych lets go of an idle one after two minutes. DSH
  cannot delete a session through Gorynych; deleting one in Gorynych hides it, and `dsh web`
  can delete it for good. Even a thread you open and never prompt leaves an empty session there.

More in [adapters.md](adapters.md#deepseek-harness).

## Sessions that talk to each other

Every session gets a `gorynych` MCP server with these tools:

- `list_agents`: see the other sessions; use `query` to find a session by title or ID prefix and `cursor` to continue through pages.
- `send_message`: send and return after durable acceptance; replies arrive separately and
  automatically wake the sender. The one exception is a session
  that is not in full access asking one that is (Claude's, Codex's or DeepSeek's
  `Full access`): that session could act on the question without asking you, so Gorynych asks
  you first, in the asking session's thread.
- `reply_message`: reply to a received message; no reply is required for every message.
- `archive_session` and `restore_session`: hide a session from the lists or bring it back,
  without asking you. New prompts, local messages and child reports automatically bring it back.
- `spawn_session`: start a child session in another agent. When you ask for it yourself, in
  your own message, it starts right away; any other spawn (one the agent proposes, or one in a
  turn that another session's question or report came into) you approve first. The child starts in its agent's default
  mode, never in full access, and by default the child reports each finished turn to its
  parent. Its optional `config_options` picks model-related native choices for the child
  before its first prompt, and the result says which were confirmed
  ([service-protocol.md](service-protocol.md#default-session-configuration)).

A child is an ordinary session you can open and prompt yourself. How it works:
[design.md](design.md#sessions-that-talk-to-each-other).

## Optional: agents outside Gorynych

Claude Code in a terminal or in Claude Desktop, Codex, and Kimi Code can list Gorynych's
sessions, read them and exchange messages through the `gorynych-outside` MCP server.
Registering it changes that agent's own configuration, so Gorynych never does it for you. Run
the command yourself, and keep the name `gorynych-outside`:

- **Claude Code** (Claude Desktop's Code tab reads the same configuration):
  ```powershell
  claude mcp add --scope user gorynych-outside -- "$env:LOCALAPPDATA\Programs\Gorynych\outside\Gorynych.Outside.exe"
  ```
  To undo: `claude mcp remove --scope user gorynych-outside`.
- **Codex:**
  ```powershell
  codex mcp add gorynych-outside -- "$env:LOCALAPPDATA\Programs\Gorynych\outside\Gorynych.Outside.exe"
  ```
  To undo: `codex mcp remove gorynych-outside`.
- **Kimi Code:** add this entry to the `mcpServers` object of `~/.kimi-code/mcp.json`; to undo,
  remove it. Not tried yet:
  ```json
  { "mcpServers": { "gorynych-outside": { "command": "C:\\Users\\<you>\\AppData\\Local\\Programs\\Gorynych\\outside\\Gorynych.Outside.exe" } } }
  ```

The server starts the service from its parent folder when the service is not running. Details,
timeouts and how to try it without registering:
[external-clients.md](external-clients.md#agents-outside-gorynych).

## Optional: another machine

With Gorynych set up on a second machine that this one reaches with `ssh` and a key, open a
folder there as a Zed remote project (*Open Remote Project*). Zed runs that machine's agents
there, in that folder, through the same entries: `~` in them is that machine's home folder. The
fork's nightly brings the server Zed needs on that machine with it.

Setting up the other machine (its logon task, its Zed entries, the ssh key) and the other way,
a Zed entry that runs the bridge there over ssh, are in
[external-clients.md](external-clients.md#a-remote-machine).

## Update

When an update runs over Windows SSH and no bridge reconnects, it starts the registered
logon task. The task's options apply. Without the task, the updated files remain installed,
but the service is not started and its build is not verified: register and run the logon
task, or let a client in the user's session start it. `start --all` uses the same policy;
if it cannot start the service, the stopped-all marker remains in place.

Zed can stay open: its threads go on with the new service
([service-protocol.md](service-protocol.md#the-resumable-link)). On Windows the agents run in
*adapter hosts* of their own, which a restart leaves running, so a turn that runs goes on and its
answer arrives whole ([service-protocol.md](service-protocol.md#adapter-hosts)).

### With `update`

`Gorynych.Service update` updates Gorynych, including bundled adapters and their private runtime.
It never updates a harness, including the npm
Codex CLI, and it never changes an agent's configuration or authentication.

```powershell
# A local archive or an URL; --dry-run stages and checks it but changes nothing.
& "$env:LOCALAPPDATA\Programs\Gorynych\Gorynych.Service.exe" update .\gorynych-windows-x64.zip --dry-run
& "$env:LOCALAPPDATA\Programs\Gorynych\Gorynych.Service.exe" update https://example.invalid/gorynych-windows-x64.zip
```

- **What it accepts.** A `.zip` or `.tar.gz` archive whose root (or one folder in it) has either
  `gorynych-package.json` or exactly one `Gorynych.Service.exe`/`Gorynych.Service`. A manifest is:
  `{"schemaVersion": 1, "product": "gorynych", "version": "…", "os": "windows|linux|macos",
  "arch": "x64|arm64", "entry": "Gorynych.Service.exe", "build": "…", "files": {"name": "sha256"}}`;
  `build` and `files` are optional. The nightly's existing layout is accepted without a manifest,
  with its version read from the executable where the platform exposes one (`unknown` otherwise),
  its OS and architecture read from the native headers. Anything ambiguous (several roots or
  service binaries), unsupported (another OS/architecture, a non-Gorynych archive), or unsafe
  (absolute or `..` paths, symlinks, devices) is refused before the install is touched.
- **What it does.** It downloads and extracts first, compares the package with the running and
  on-disk build, checks the install's files for Windows locks, then stages the new files inside the
  install, renames the old ones aside (they are kept as rollback copies), copies the new ones, and
  restarts the conductor. Adapter hosts keep their turns; old hosts migrate idle sessions to the
  new build as [Updating adapters](service-protocol.md#updating-adapters) describes. It then checks
  that the service answers on the pipe with the package's build. If activation fails, it restores
  the previous files, restarts and verifies the previous conductor, and reports any recovery
  failure. It never forces a restart to cancel turns; a running binary is never deleted.
- **Blockers.** With adapter hosts (`--hosts on`, the default on Windows and Linux) a running turn
  is not a blocker: the restart leaves it in its host. Without hosts, or while a restart or a
  management stop is in progress, `update` refuses rather than interrupt work. `--dry-run` prints
  the same plan and blockers and changes nothing in the install or the service.
- **Where.** The running service's folder, or the folder this executable is in. If neither can be
  inferred, pass `--install <dir>`; an explicit path must already be a Gorynych install.
- **After it.** The command leaves `Gorynych.Service.<stamp>.old.exe` and other `*.old` copies.
  Delete one only when no process runs it: `status` says whether a host of an earlier build still
  waits. A harness's own update is the person's separate step.

### By hand

1. Windows will not overwrite an exe that runs (the service, Zed's bridges, an outside server),
   but it allows a rename. The stamp keeps the name free while a copy from an earlier update
   still runs; delete the `*.old.exe` files once nothing runs them.
   ```powershell
   $dir = "$env:LOCALAPPDATA\Programs\Gorynych"; $stamp = Get-Date -Format yyyyMMddHHmmss
   Rename-Item "$dir\Gorynych.Service.exe" "Gorynych.Service.$stamp.old.exe"
   Rename-Item "$dir\outside\Gorynych.Outside.exe" "Gorynych.Outside.$stamp.old.exe"
   ```
2. Install the new build as above. `Expand-Archive -Force` writes the new files in place.
3. Restart the service. It exits within seconds, and Zed's bridges, which held the prompts sent
   meanwhile, start the new service and carry on. The running turns go on in their hosts, and the
   new service takes them back:
   ```powershell
   & "$dir\Gorynych.Service.exe" restart
   ```
   The bridges themselves keep running the old copy until Zed restarts them, and an agent outside
   Gorynych keeps its outside server until it restarts its MCP servers. The hosts of the old copy
   go on with their sessions: each session moves to a host of the new build as soon as it is idle
   (at once, or after its running turn), and an old host exits when it has none left. New sessions
   open in hosts of the new build at once. To see what still waits:
   ```powershell
   & "$dir\Gorynych.Service.exe" status
   ```
   It lists each host with its build, sessions and running turns, and under a host of an earlier
   build what keeps each of its sessions there: a turn that runs, a question of the agent's that
   waits for an answer, an empty Codex draft (Zed makes one whenever its agent panel opens: it
   moves after its first prompt, or goes when the panel closes), or a close that failed (it moves
   at a later idle moment). A restart with other adapter options (`--claude-model`, …) moves the
   sessions the same way.
4. **Without hosts** (`--hosts off`, the default on macOS) a restart still stops the
   agents, so it starts no new turn and waits up to five minutes for the running ones
   (`--timeout <duration>` changes that; `30s`, `5m`, `1h`, or a number of minutes). **If a turn still runs after the wait**, the restart is
   called off: the command lists the sessions still at work and exits with 4, and the service goes
   on as before, the held prompts included. Run `restart` again once they end, give it a longer
   `--timeout`, or add `--force`, which cancels them and restarts all the same. `--no-wait`
   restarts only if nothing runs at that moment; `--no-wait --force` restarts at once.

**The first update onto hosts** still stops the agents: the service it replaces runs them in its
own process. So that restart waits for the running turns, as in step 4; the restarts after it
leave them running.

**The first update onto this scheme**, from a build without `restart`: the command asks the old
service to exit instead, which cancels its running turns, and the bridges Zed runs are old too,
so they end with it. Quit Zed before it and start it again after.

**The old copies.** A renamed `Gorynych.Service.<stamp>.old.exe` can be deleted once no process
runs it: no old bridge (Zed restarted them), and no old host (`status` says nothing waits to move,
as every session moved off them and they exited). What `status` lists under an old host keeps its
copy: a long turn until it ends, an empty Codex draft until it is prompted or its Zed panel closes.
Gorynych never deletes them itself. To see which ones still run:
```powershell
Get-Process Gorynych.Service, Gorynych.Outside | Select-Object Id, Path
```
The adapter hosts are `Gorynych.Service` processes too (`host --adapter …` on their command line).
A file that is still in use belongs to one of them.

## Bring a terminal Claude session into Gorynych

This is a manual handoff of the same conversation to a new Claude process. First find its UUID
with the utility's read-only list (Claude's resume picker shows names):

```powershell
& "$env:LOCALAPPDATA\Programs\Gorynych\tools\gorynych-adopt-claude.exe" --list
& "$env:LOCALAPPDATA\Programs\Gorynych\tools\gorynych-adopt-claude.exe" --list --cwd "D:\your-project" --limit 100
```

The list shows local modification date, session ID, native name (or the first prompt), and working
directory, newest first. It defaults to 50 sessions; `--limit` accepts 1 through 1000. It reads only
the head and tail of each candidate transcript, skips subagent files, and does not register anything.
`CLAUDE_CONFIG_DIR` is honored, just as for adoption. Active sessions can be listed too.

Before adopting, close the original Claude session (an idle terminal still holds its own context).
Gorynych does not check or lock out other Claude writers for you.

Run the separate utility from the Windows package:

```powershell
& "$env:LOCALAPPDATA\Programs\Gorynych\tools\gorynych-adopt-claude.exe" "your-session-id" --cwd "D:\your-project"
```

Or from source:

```
dotnet run --project tools/Gorynych.AdoptClaude -- <session-id> --cwd <folder>
```

Use `--data <folder>` if the service uses a custom data folder. The utility reads native
transcripts from `CLAUDE_CONFIG_DIR/projects` when that environment variable is set, otherwise
`~/.claude/projects`; use the same environment as the service. `--cwd` must name the original
working directory, which must still exist. No transcript is copied or edited, and no agent
configuration is changed.

The utility adds an absent record to `<data>/claude/sessions.json` under the same cross-process
lock as the adapter hosts, with an atomic replacement. Concurrent updates are kept, and a repeated
invocation leaves an existing registration and its settings unchanged. Lock/read/write failures
return a nonzero exit code; a malformed catalog is left unchanged. The service's root
`sessions.json` is never edited.

The service and other agents can keep running. Refresh the GUI session list, open its import
dialog, or reopen the GUI: the next `session/list` discovers the registration. Opening the thread
loads its native history; the next prompt uses `claude -p --resume <session-id>`. This is not an
attachment to the old terminal process, a fork, or automatic discovery of every Claude session.
If the session was deleted or archived in Gorynych, adoption does not clear that service state.

## Where things are

- **Programs:** `%LOCALAPPDATA%\Programs\Gorynych`, or wherever you put them.
- **Data:** `%LOCALAPPDATA%\Gorynych`. Only you (and SYSTEM) can read it: the service closes it at
  each start, also to the commands Codex's sandbox runs, which can read the rest of your profile.
  - `gorynych.db`: the session overlay, mailbox, report index and UI metadata, including titles, parents and archive flags.
    SQLite may also create `gorynych.db-wal` and `gorynych.db-shm` while it is open.
  - `sessions.json.migrated`: the pre-migration session overlay backup. `sessions.clean` records
    a clean shutdown. If an upgrade still needs to import legacy data and the migration gate
    blocks it, startup prints the reason and exits. See [storage migration](storage.md#per-domain-cutover).
  - `mailbox.json.migrated`: the mailbox backup retained after its import into SQLite.
  - `reports\`: report bodies, capture spools and the migrated index and sequence backups.
  - `ui-metadata.json*.migrated`: UI catalog backups retained after import.
  - `session-defaults.json`: optional per-agent model-related defaults for new sessions
    ([above](#set-up-zed)); missing means none.
  - `settings.json`: optional per-machine service options, read at service start ([above](#set-up-zed)).
  - `journal\`: what each session said, as the service relayed it.
  - `claude\`: the Claude adapter's session list (with each session's selector choices),
    `trusted.json` (folders you trusted in Gorynych), `channels.json` (TUI only), and per session
    the launch files and `stderr.log` (headless) or `terminal.log` (TUI).
  - `dsh\`: `gorynych.patch.yml` and `gorynych.full-access.patch.yml`, the overlays Gorynych gives
    its two DSH processes, rewritten at every start; `modes.json`, the threads in full access.
  - `host.token`: what proves an adapter host to the service; the service writes it.
  - `maintenance.json`: adapters a management `stop` disabled, and whether everything was stopped
    (`stop --all`). `start` clears it; a bridge will not start a stopped-all service.
  - `service-options.json`: explicit behavioral arguments of the last start that acquired the service mutex, stored in
    a version 1 JSON array. Detached `update` and `start --all` starts replay them as explicit
    arguments. A logon-task start uses its registered arguments. This file holds no secrets.
  - `logs\`: `service-<date>.log`, `host-<adapter>-<date>.log` for each adapter host, and
    `outside-<date>.log`.
- **The agents' own state** stays in their folders (`~/.claude`, `~/.codex`, `~/.kimi-code`,
  `~/.dsh`).
- **Elevation.** A service started by Zed in a plain session serves the user's plain and
  elevated clients alike, an SSH login included. A service started from an elevated
  (administrator) terminal serves only elevated clients, so a plain process can never drive an
  elevated service, which runs agents. A bridge started over SSH never starts a service
  itself: the logon task does ([external-clients.md](external-clients.md#a-remote-machine),
  [service-protocol.md](service-protocol.md#endpoint)).

## Uninstall

1. Undo any outside registrations (`claude mcp remove …`, `codex mcp remove …`, the Kimi entry).
2. Quit Zed and run `Gorynych.Service.exe shutdown`, and `Gorynych.Service.exe task uninstall`
   if you registered the logon task.
3. Remove the `Gorynych: …` entries from Zed's `agent_servers`.
4. Delete `%LOCALAPPDATA%\Programs\Gorynych`, and `%LOCALAPPDATA%\Gorynych` if you do not want
   its journals and logs. The agents' own transcripts stay where they are.

## Troubleshooting

Logs: Zed's `dev: open acp logs` shows the messages between Zed and the bridge. The service
writes `%LOCALAPPDATA%\Gorynych\logs\service-<date>.log`. Each client session open, including a
history read that imports a session, writes one timing line there. It reports elapsed seconds
for gate and host waits, host startup, the adapter open and its replay, journal alignment, and
replay to the client. Replay counts and bytes describe journal updates sent on the service
connection. For a history import they describe the page in the reply and its wire size. The
line also records when an open reuses a live session, is the first attempt for that session
since service start, or ends with an error or cancellation. The service streams a journal
snapshot in chunks while other clients can receive live updates. The opening client receives
the updates published during replay before it joins the live stream. The current commands
list, when sent, closes the replay handoff. If the pending updates exceed the replay buffer
or the handoff runs out of time, the client can retry the failed open. A replay write that
times out waiting for its turn on the connection leaves the connection available to other
sessions.

- **"claude was not found on PATH"**, likewise for `kimi`, `codex`, `dsh` and `node`. The service looks agents up
  on the `PATH` it inherited from whoever started it, usually Zed through the bridge. Install the
  agent, then restart the service so it picks up the new `PATH`: quit Zed, run
  `Gorynych.Service.exe shutdown`, and start Zed again from a fresh shell or the Start menu.
- **"gorynych acp: cannot reach the service on pipe …"**, with a note about elevation. An
  elevated service runs, and Zed is not elevated. Stop it from an elevated terminal with
  `Gorynych.Service.exe shutdown`, and let Zed start a plain one. When the message says instead
  that the pipe "is not this user's service", another user's process holds the pipe's name.
- **"gorynych acp: no service runs on pipe …, and this process runs outside the user's Windows
  session"**. A bridge over SSH found no service and no logon task. Run
  `Gorynych.Service.exe task install` on that machine once
  ([external-clients.md](external-clients.md#a-remote-machine)).
- **"Claude authentication or billing error (…)"**, or a native authentication error from another
  harness. Gorynych relays the harness's error and message. Diagnose it with that harness's
  native client and configuration; Gorynych does not select a login or repair credentials.
- **"Claude did not start the turn within 90 s. Last screen: …"** (TUI transport). Claude Code waited on a screen
  Gorynych cannot answer, such as a login. The error quotes the screen, and the session's
  `terminal.log` under `%LOCALAPPDATA%\Gorynych\claude\sessions\<session>\` has all of it. Run
  `claude` once in a terminal in that folder, deal with what it asks, then prompt again.
- **"llm-deepseek: no API key for provider route …"** in a DeepSeek thread. DSH has no DeepSeek
  API key. Set yours in DSH, for example on the Models page of `dsh web`, then prompt again.
- **"This DeepSeek Harness session is open in another DSH app …"**. `dsh web` or another `dsh`
  holds that session. Close it there, then open it again in Gorynych.
- **The update cannot overwrite a file.** A client or an agent outside Gorynych still runs it.
  See [Update](#update).
