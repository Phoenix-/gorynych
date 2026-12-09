# External ACP clients (Zed)

Any ACP client that starts an agent over stdio can use Gorynych through the bridge:

```
Gorynych.Service acp --agent claude|kimi|codex|dsh|omp|claude-acp|codex-acp [--pipe <name>] [service options]
```

The bridge connects to the service's pipe and passes ACP between its stdin/stdout and the pipe.
When the service is not running, the bridge starts it: with the logon task when there is one,
and never from an ssh login without it ([A remote machine](#a-remote-machine)). After
`Gorynych.Service stop --all` it starts nothing: the data folder's `maintenance.json` says the
person stopped everything, and only `Gorynych.Service start --all` (or `start --agent …`) clears
that. It changes one thing: it adds
`_meta["gorynych/agent"]` to the client's `initialize`, which scopes that connection to one
agent. New sessions then go to that agent and `session/list` shows only its sessions, so the
client needs no Gorynych extensions. `codex app-server proxy` follows the same idea.

Keep per-machine service options in `<data>/settings.json` so the bridge and logon task use the same
configuration. The service reads it at startup; explicit flags override its values. Service options after `--agent` (`--data`, `--claude-model`, `--default-agent`, `--agents <list>`,
`--unload-after <minutes>`, `--acp-v2`, `--upstream-acp-v2 [<adapters>]`, `--claude-transport headless|tui`,
`--claude-channels ask|accept|decline`, `--no-channel`,
`--no-peers`) apply only when the bridge has to start the service as a process. A running
service keeps its own options, and the logon task has its own. The service outlives the bridge
and the client: it is started without inherited handles, without a console and, when the
client's job object allows it, outside that job.
`--agents` limits agents offered for new agent-chosen work; the bridge's explicit `--agent` remains
usable even when it is not offered. See [the service options](service-protocol.md#endpoint).

The bridge passes through the protocol version negotiated by the client and service.
The v2 preview does not use the v1 resumable-link extensions.

## ACP v2 in Zed

Start the service with `--acp-v2`. The existing `acp --agent �` bridge passes the
negotiation through. `--upstream-acp-v2` controls the separate adapter connection.

On the Phoenix Zed fork's `gorynych` branch, set the flag in the user `settings.json`.

```json
{ "feature_flags": { "acp-beta": "on" } }
```

The Phoenix fork honours the `acp-beta` setting in release builds that include
the [local override](https://github.com/Phoenix-/zed/pull/1), regardless of staff access. Start a fresh ACP connection
after setting the flag. In Zed's command palette, open `dev: open acp logs`
and verify that the `initialize` response reports `protocolVersion: 2` with
`info` and `capabilities`.

- Switch an advertised mode, model or effort. Look for `session/set_config_option`
  and the full `configOptions` in its response. Reopen the session and check the
  adapter's current selection.
- Trigger a shell approval in an ask mode. Look for `requires_action`, a permission
  subject with its command and working directory when both are reported, then
  `running` after approving and `idle` after completion.
- Run a harness task that reports complete background snapshots. Check that the
  `state_update` list remains visible after foreground completion and clears
  with `background: []` when the harness confirms it. Partial observations use
  `_meta["gorynych/backgroundKnown"]`.
- Use `spawn_session` to start a worker. Open it from the session tree, then prompt
  it directly. In the logs, its `session/list` entry carries
  `_meta["gorynych/parentSessionId"]`. Reopen the parent with history and check
  that only the parent's history replays. The worker's own history replays
  when you reopen the worker.
- Start a native harness subagent, such as a Claude Task. In the owning thread,
  check for a `subagent_update` announcement before the native subagent's updates.

For a terminal check of the selectors, run
`gorynych-test --acp-v2 config <sessionId>` to read them, or
`gorynych-test --acp-v2 config <sessionId> <configId> id <value>` to select one.
For a boolean option, use `boolean true` or `boolean false`.

## What a plain client gets

Checked by `BridgeTests` (a client that sends no `_meta` and declares no forms, fs or
terminal) and by the live `PlainClient_ThroughTheBridge_…` test against real Claude:

- `initialize`: agent `gorynych`, title `Gorynych: Claude Code`, `Gorynych: Kimi Code`, `Gorynych: Codex` or `Gorynych: DeepSeek Harness`,
  `loadSession`, `sessionCapabilities.list/resume/close/delete`, no auth methods, text
  prompts only.
- The feed is standard `session/update`: message and thought chunks, `tool_call`,
  `tool_call_update`, `plan`, `usage_update`, `session_info_update`. Gorynych's own
  `_meta` keys can be ignored.
- Approvals are `session/request_permission`.
- With the TUI transport (`--claude-transport tui`) only: once, before the first Claude launch that would load Gorynych's channel, the person is asked
  on that session whether Gorynych may start Claude Code with development channels (a Claude
  Code research preview) and confirm the notice Claude shows for them on each launch
  (tool call `development-channels`, options "Allow" and "Don't allow"). The answer is kept in
  the service's data; declining runs Claude without the channel, and other agents' questions
  reach it as turns. `--claude-channels accept|decline` gives the answer up front
  ([adapters.md](adapters.md#consent-to-development-channels)).
- Questions (Claude's `AskUserQuestion`) are forms (`elicitation/create`) for clients that
  declare `elicitation.form`; for others the service asks each choice field as a
  `session/request_permission` whose options are the answers plus `Skip`. A form with free
  text is declined, and Claude then asks in plain text.
- The service and its agents never call the client's `fs/*` or `terminal/*`.
- `session/load` replays the history from the service journal. It and `session/resume`
  return the agent's config options and modes with their current values, also for a session
  the service already has open, so the selectors (Kimi's model, thinking, mode) survive a Zed
  restart. Neither applies a default: an existing session keeps its native model, effort and
  other choices.
- `session/new` applies Gorynych's per-agent defaults for model and model-related options
  ([service-protocol.md](service-protocol.md#default-session-configuration)). A client's later
  `session/set_config_option`, such as Zed's own `default_config_options`, wins; a client may
  also send explicit choices in `_meta["gorynych/configOptions"]` on `session/new`. Permission
  modes stay on their own separate surface.
- Sessions created but never prompted (drafts) are deleted when the client closes them or
  goes away, and are not listed ([service-protocol.md](service-protocol.md#drafts-and-deletion)).
  A bridge that went is given two minutes to come back for them.
- The connection outlives the service: when the pipe drops or the service restarts
  (`Gorynych.Service.exe restart`), the bridge connects to the next service, resumes the open
  sessions after the last update the client got, keeps a prompt in flight open until its turn
  ends there (or answers `cancelled` when it went with the old service), and shows a pending
  approval once. The client sees a pause, not a break
  ([service-protocol.md](service-protocol.md#the-resumable-link)). On Windows the service runs
  its adapters in adapter hosts, which a restart leaves running: a turn goes on, and the bridge
  gets its answer from the next service ([service-protocol.md](service-protocol.md#adapter-hosts)).
  Without them (`--hosts off`), a restart that running turns outlast is called off (unless
  `--force`), and the prompts the bridge held go to the service that stayed.
- A session an agent spawned is an ordinary session in `session/list`, with its parent in
  `_meta["gorynych/parentSessionId"]`. The service asks the person to approve a spawn with
  a `session/request_permission` on the parent session, unless the user asked for it in their
  own turn
  ([service-protocol.md](service-protocol.md#child-sessions)). If the spawn is withdrawn
  first, the service sends `$/cancel_request` for that question; a client that ignores it
  keeps the card, and its answer changes nothing. Whether Zed handles `$/cancel_request` for
  an agent's request is not confirmed.
- Folders in `session/list` are spelled one way (on Windows: backslashes, no trailing
  separator), whatever spelling the agent used.
- `_gorynych/sessions_changed` tells a client that a session appeared, changed or went
  away; a plain client ignores it and sees new sessions the next time it lists them
  ([service-protocol.md](service-protocol.md#list-changes)).
- `session/list` leaves out sessions archived in the service (by an agent's
  `archive_session`, or by a client's `_gorynych/archive`), as Codex and Kimi leave theirs out.
  A client that sends `_meta["gorynych/includeArchived"]: true` gets them too, each with
  `_meta["gorynych/archived"]: true` ([service-protocol.md](service-protocol.md#archive)). A
  plain client sends no `_meta`, so it never sees them in a list; it can still open one whose
  ID it already holds.

## Zed

### What Zed does with sessions

From Zed's source (main `b5cd310`, `crates/agent_servers/src/acp/v1.rs`, `crates/agent_ui`),
and what the service does about it:

- `session/new` is eager: it fires when a thread view is created (the panel opens, `+`),
  before any prompt. Zed does not keep the IDs of such drafts, so every restart makes
  another one, and quitting kills the bridge without `session/close`. The service deletes
  these drafts two minutes after the bridge disconnects, unless it came back for them, and
  sweeps any left over at its next start, two minutes in.
- `session/close` is sent, because the service advertises `close`, when Zed drops a thread:
  a thread or draft removed or replaced, idle threads beyond the five it keeps, an
  abandoned new or load. Archiving and quitting send nothing. When no other client has the
  session open, the service cancels a running turn that a client's prompt started, as ACP asks
  of a close (another agent's question or a child's report in it goes on), and unloads it
  from its agent once it has been idle for `--unload-after` minutes (10 by default). Quitting
  sends nothing, so the service takes the bridge going away as letting go of every session Zed
  had open: each is unloaded after the same idle time, counted from the end of its running
  turn if it has one. Nothing is cancelled, and a session whose approval waits for an answer
  stays loaded ([service-protocol.md](service-protocol.md#unloading-idle-sessions)).
- Archiving is local to Zed: stock Zed sends nothing, so the service and its agents see the
  session as merely closed and keep listing it (`list_agents` too). A client that wants the
  service to know calls `_gorynych/archive` ([service-protocol.md](service-protocol.md#archive)).
  Deleting a thread from its history sends `session/delete` only
  if the agent advertises `sessionCapabilities.delete`, which the service does; a
  "not found" error (`-32002`) counts as success. Kimi itself answers `-32602` for a session
  it no longer has; the service turns that into success when Kimi no longer lists it.
- `session/list` is called only from the "Import threads" dialog. It passes no `cwd`,
  follows `nextCursor`, and imports the sessions as archived threads.
- Forms (`elicitation/create`) need no flag. Zed renders string (with `minLength`,
  `maxLength`, `pattern`, `format`), single choice (`enum` or titled `oneOf`, never both),
  number, integer, boolean, and multi-select arrays of strings or titled `anyOf` (with
  `minItems`/`maxItems`). A required property it cannot render, or a string with both
  `enum` and `oneOf`, fails the whole form with `-32602`.
- Approvals accept only the option kinds `allow_once`, `allow_always`, `reject_once` and
  `reject_always`, and distinct option IDs; anything else fails the request with `-32602`.
  An unknown `toolCallId` makes Zed create the tool call.

`SessionLifecycleTests.ZedRules` checks the forms the Claude adapter builds and every
approval the service and the Claude adapter emit against these rules, the spawn approval
included.

### Settings

Zed registers custom agents under `agent_servers` in its `settings.json`
([docs](https://zed.dev/docs/ai/external-agents)). The entries for Gorynych, installing or
publishing the build they point to, and the fork's `auto_import_sessions` are in
[getting-started.md](getting-started.md#set-up-zed).

For debugging: Zed's `dev: open acp logs` shows the messages between Zed and the bridge; the
service writes `%LOCALAPPDATA%\Gorynych\logs\service-<date>.log`.

## Setting up a peer

To let managed sessions on two machines exchange messages, configure only the machine that can
reach the other over VPN and SSH. Both machines need Gorynych; on the accepting Windows machine,
set up its logon task as described under [Setting up the remote machine](#setting-up-the-remote-machine).
SSH must already authenticate non-interactively and trust the host key. On the dialing machine,
replace the host and executable path placeholders with the values for the other machine:

```powershell
Gorynych.Service.exe peer add R-PC-167 -- ssh.exe -T -o BatchMode=yes -o ServerAliveInterval=30 <ssh-host> <remote-path>\Gorynych.Service.exe peer
Gorynych.Service.exe restart
Gorynych.Service.exe status
```

`R-PC-167` must match the other service's machine name. The command writes `peers.json` in the
dialing service's data directory; use `--data <dir>` before the machine name for a non-default
directory. Restart applies additions and removals; `status` shows connection state and the last
error. Do not configure the reverse dial: the one link carries messages both ways. `peer list`
shows configured entries, and `peer remove R-PC-167` removes one. This connection exposes session
messaging, not remote sessions to Zed or the AHP face.

## A remote machine

Zed works with the agents of another Windows machine through ssh, in one of two ways. Both need
Gorynych set up on that machine ([below](#setting-up-the-remote-machine)).

- **In a remote project**, the way to work there ([In a remote project](#in-a-remote-project)):
  Zed opens a folder of that machine, as its own remote development does, and runs the agents
  there through its entries, which that machine's Zed settings may override. The folder, its
  paths and the sessions are all that machine's.
- **A Zed entry over ssh** ([The Zed entry](#the-zed-entry)): an entry on Zed's machine runs the
  bridge there through `ssh -T`. Zed shows that machine's sessions next to this one's, which is
  handy for following or continuing them. A new session, though, gets the folder of Zed's
  project on this machine, which that machine may not have.

A third way, a hub where the service on Zed's machine showed the other machine's agents as its
own, was built, parked and removed ([why](design.md#several-machines)).

### Setting up the remote machine

Do this once, as the person who works there.

1. Install Gorynych there and sign in to its agents, as in [getting-started.md](getting-started.md).
   Logins never move between machines.
2. Register the logon task, from a terminal or from an ssh login:

   Keep shared service options in `<data>/settings.json`. Options already in task arguments still
   work and override the file; reinstall the task without them when moving those options into the file.

   ```
   %LOCALAPPDATA%\Programs\Gorynych\Gorynych.Service.exe task install
   ```

   - Service options go after it (for example `--claude-model sonnet`) and become the task's
     arguments. A relative `--data` is made absolute. A `--data` the service would refuse (a
     drive, the profile, a folder of other files: [service-protocol.md](service-protocol.md#endpoint))
     is refused here, before the task is registered.
   - `task uninstall` removes the task, and leaves a running service running.
   - Run `task install` again after you move the installation: the task runs the executable
     that registered it.
   - *Unverified:* whether a plain (not elevated) terminal may register the task. If schtasks
     answers "Access is denied", run it from an elevated one: the task still runs with the
     limited token.

What the task does:

- **Where the service runs.** The task `Gorynych.Service.<pipe>` starts the service at the
  person's logon, in their own session and with the limited token. So the service never runs
  elevated or in session 0, although an administrator's ssh login is elevated. The pipe lets
  such an elevated client of the same user in ([service-protocol.md](service-protocol.md#endpoint)).
- **When it runs.** The bridge and the outside server run the task whenever the service's
  pipe is missing. It can run only while the person is signed in to Windows on that machine; a
  locked session will do, and after a reboot they sign in once.
- **Without the task**, a bridge started from ssh starts no service and says to run
  `task install`. A service started from ssh would run in session 0, and elevated for an
  administrator.
- **Console window.** Task Scheduler gives the service a console window of its own; the
  service lets it go at once, so the window only flashes at logon. *Unverified* on a real
  logon.

3. For [remote projects](#in-a-remote-project), check that the Zed entries of Zed's machine fit
   this one. Zed sends its own user settings to this machine, and Zed's remote server here lays
   this machine's own `%APPDATA%\Zed\settings.json` over them; an entry of the same name is taken
   whole from that file ([which agents](#in-a-remote-project)).
   - **Entries with `~`**, as in [getting-started.md](getting-started.md#set-up-zed), need
     nothing here: the remote server turns `~` into this machine's home folder. Checked live on
     12 November 2026.
   - **An entry with a full path** holds the profile folder of Zed's machine, which this machine
     may not have, and the agent fails to start. Give this machine an entry of the same name with
     its own path; likewise when Gorynych is installed elsewhere here.
   - This machine needs no Zed of its own: the remote server reads the file. From a remote
     project window, `zed: open server settings` opens it, and creates it when it is missing.
     *Unverified* live; read from Zed's code.

### In a remote project

Checked on 12 November 2026 against a Windows 11 machine, with stock Zed 1.27 and with the
fork's nightly from `ac4b93b`.

1. On that machine: Gorynych and its logon task, and Zed entries that fit it, as
   [above](#setting-up-the-remote-machine).
2. In Zed: *Open Remote Project* (`projects: open remote`), pick the host and the folder. From a
   terminal, `zed ssh://work-pc/~/src/project` does the same. Zed connects through your
   `~/.ssh/config` and key, as `ssh` does.

What happens:

- **Where things run.** Zed's remote server runs on that machine (Zed keeps it in `~\.zed_server`
  there). The agents of a remote project run there too, so the bridge talks to that machine's
  service, and `cwd` is the remote folder. ACP's working directory needs nothing from Gorynych.
- **Which agents.** The remote server takes Zed's user settings from this machine and lays that
  machine's own `settings.json` over them.
  - An entry of the same name is that machine's, whole: command, arguments, `env` and
    `auto_import_sessions`.
  - An entry only this machine has is added and runs there too. It fails there when its command
    does not exist, for example an entry over ssh, or a path under a profile folder that machine
    does not have. With `auto_import_sessions`, the fork tries it three times and logs why.
- **Between sessions.** Questions and child sessions work as on one machine, since all of them
  are that machine's.

Notes:

- **A drive letter in the URL fails.** `zed ssh://work-pc/C:/src/project` becomes `/C:/...`,
  and Zed reports `DevServerProjectPathDoesNotExist`. A path from the home folder (`~/...`)
  works, and so does the folder picker of *Open Remote Project*.
- **Restricted Mode** shows the first time Zed opens a remote folder, as it does for a local one.
- **Stock Zed** shows that machine's sessions only through "Import threads", as it does locally,
  and nests no child sessions.
- **The fork** does more:
  - It imports the sessions of the agents with `auto_import_sessions` as the window opens, and
    keeps them apart from this machine's sessions of an agent with the same name.
  - It nests child sessions under their parents, across agents.
  - Its nightly carries a remote server for Windows x64 machines and uploads it on the first
    connection, as `~\.zed_server\zed-remote-server-dev-<commit>.exe`.
  - A fork build from before `ac4b93b` cannot open remote projects: a dev-channel build
    downloads no server.
- **Linux and macOS machines** have not been tried, and the fork ships no server for them.

### The Zed entry

On the machine with Zed, add an entry to `agent_servers` for each remote agent. `work-pc` is a
host from your `~/.ssh/config` that logs in with a key:

- Make a key on each machine that connects (`ssh-keygen -t ed25519`); keys, like logins, never
  move between machines.
- On a Windows machine where you are an administrator, OpenSSH reads your key from
  `C:\ProgramData\ssh\administrators_authorized_keys`, not from `~\.ssh\authorized_keys`: its
  default `sshd_config` sends the Administrators group there.
- A host on an internal network (`*.local`, a domain name) is reached from outside only through
  its VPN.

```json
"Gorynych: Claude on the work PC": {
  "type": "custom",
  "command": "ssh",
  "args": ["-T", "-o", "BatchMode=yes", "work-pc",
           "%LOCALAPPDATA%\\Programs\\Gorynych\\Gorynych.Service.exe", "acp", "--agent", "claude"]
}
```

*Unverified:* this entry has not been tried with Zed yet.

- **The options.**
  - `-T`: no pseudo terminal, so ACP passes through as it is.
  - `-o BatchMode=yes`: ssh fails at once instead of waiting for a password that Zed cannot
    type.
- **The remote command** runs in the remote user's shell. OpenSSH for Windows uses `cmd.exe`
  by default, which expands `%LOCALAPPDATA%`; with another default shell, give the full path.
- **Service options** given to a bridge over ssh never apply: the task's do.
- **Paths** in such a thread, such as folders and links to files, are the remote machine's.
- **A new session** gets the folder of Zed's project on this machine. When the remote machine
  has no such folder, the agent cannot work there: open a [remote project](#in-a-remote-project)
  instead.
- **A dropped connection** ends only the bridge. The remote service and its agents work on, and
  Zed can open the session again.

## VS Code's Agents window

VS Code's Agents window (a preview since VS Code 1.120) speaks Microsoft's Agent Host Protocol,
not ACP ([design.md](design.md#the-gui)). Until the service has an AHP face of its own,
[ahp-acp-gateway](https://github.com/formulahendry/ahp-acp-gateway) (MIT, Node 24 or newer)
stands in between. To VS Code it is an AHP host; to Gorynych it is an ACP client that runs the
bridge, one bridge per VS Code chat. Checked on 10 November 2026 with VS Code 1.145.2 and the
gateway 0.2.2: Claude, Codex, Kimi and DeepSeek each answered and wrote a file after an
approval, and their sessions appeared in the service's list.

### Setting it up

1. Install the gateway at a fixed version:

   ```
   npm install ahp-acp-gateway@0.2.2 --prefix "%LOCALAPPDATA%\Programs\ahp-acp-gateway"
   ```

2. Write its configuration to `%LOCALAPPDATA%\Gorynych\ahp-gateway\gateway.json`, and let only
   yourself read it, since it holds the token:

   ```json
   {
     "version": 1,
     "listener": { "host": "127.0.0.1", "port": 8765, "path": "/ahp",
                   "allowAnyOrigin": false, "allowedOrigins": ["vscode-file://vscode-app"] },
     "auth": { "token": "<a long random hex string>" },
     "database": { "path": "C:\\Users\\<you>\\AppData\\Local\\Gorynych\\ahp-gateway\\gateway.db" },
     "providerDefaults": { "requestTimeoutMs": 86400000 },
     "providers": [
       { "id": "copilot", "enabled": false },
       { "id": "gorynych-claude", "displayName": "Gorynych: Claude",
         "command": "C:\\Users\\<you>\\AppData\\Local\\Programs\\Gorynych\\Gorynych.Service.exe",
         "args": ["acp", "--agent", "claude"], "startupTimeoutMs": 60000 }
     ]
   }
   ```

   - Turn off every built-in provider the same way as `copilot`, so the gateway never fetches
     an agent with npx: `copilot`, `claude`, `gemini`, `qwen`, `auggie`, `qoder`, `codex`,
     `opencode`, `openclaw`, `kiro`, `hermes`, `kimi`, `pi`.
   - Add `gorynych-codex`, `gorynych-kimi` and `gorynych-dsh` like `gorynych-claude`, with
     `--agent codex`, `kimi` and `dsh`.
   - `requestTimeoutMs` is how long the gateway lets a prompt run before it fails it and stops
     its bridge. Its default, five minutes, is shorter than many turns.
   - `--print-config` shows what the gateway makes of the file, with the token hidden.

3. Start it at logon with no window. Write `run-gateway.cmd` next to the configuration; it runs
   `"C:\Program Files\nodejs\node.exe" "%LOCALAPPDATA%\Programs\ahp-acp-gateway\node_modules\ahp-acp-gateway\dist\src\cli.js" --config gateway.json`
   and appends the output to `gateway.log`. Then register a task, `Gorynych.AhpGateway`, for
   your logon, with your limited token, no time limit and a restart on failure, that runs:

   ```
   %SystemRoot%\System32\conhost.exe --headless %SystemRoot%\System32\cmd.exe /d /c "%LOCALAPPDATA%\Gorynych\ahp-gateway\run-gateway.cmd"
   ```

   `conhost --headless` gives node a console that is never shown.

4. Add the host to VS Code's user settings:

   ```json
   "chat.remoteAgentHosts": [
     { "name": "Gorynych", "address": "127.0.0.1:8765/ahp?token=<the token>" }
   ]
   ```

   Then open the Agents window (`code --agents`, or **Chat: Open Agents Window**), choose
   **New**, the environment **Gorynych**, a folder and an agent.

### What to expect

- A session started in VS Code is an ordinary Gorynych session, which Zed sees too. Sessions
  started elsewhere do not show in VS Code: the gateway answers VS Code from a list of its own
  and never asks the service for its sessions ([design.md](design.md#the-gui)).
- The model picker starts at "Auto" for Codex and Kimi, and **Send** stays off until a model is
  picked. The gateway sets the picked model before every prompt, so pick one the account may
  use: on 10 November Kimi's `kimi-code/*` models failed with "Your current subscription does
  not have access to Kimi Code", while its default, under the picker's second tab
  (`moonshot-ai/kimi-k3.1-pro`), worked.
- Claude asks to trust a new folder first, as it does in Zed.
- VS Code's setting warns that a connected host receives your GitHub credentials. In the traffic
  checked on 10 November VS Code sent the gateway no `authenticate` and no GitHub token, and
  the gateway asks for none.
- With `chat.agentHost.ahpJsonlLoggingEnabled` on (by default only in Insiders), VS Code
  writes the host's address, token included, into the names of its AHP log files under
  `%APPDATA%\Code\logs`.
- Left out by the gateway: more than one chat in a session, forks, and Gorynych's own `_meta`
  (archive, child sessions, questions between sessions).

## Agents outside Gorynych

New discovery uses the [pull mailbox](messaging.md#outside-agents): `send_message`,
`reply_message` and `receive_messages`, alongside list/read. Outside agents explicitly
receive incoming messages and may long-poll. The `ask_agent` examples and old approval
observations below describe retained legacy compatibility.

An agent outside Gorynych, such as Claude Code in Claude Desktop or in a terminal, Codex, or
Kimi Code, can list Gorynych's sessions, read what they said and ask one for its opinion
through the `gorynych-outside` MCP server
([service-protocol.md](service-protocol.md#agents-outside-gorynych)). Gorynych never registers
it by itself: each command below changes the agent's own configuration, and the user runs it.

### Publishing the server

The server is its own small exe with its own folder (`outside\` in the published build,
[getting-started.md](getting-started.md#install-gorynych)), because a host keeps it running for
hours and Windows cannot overwrite a running exe.

It starts the service from the parent folder (`%LOCALAPPDATA%\Programs\Gorynych\Gorynych.Service.exe`)
when the service is not running. To replace it while hosts run it, first rename the old
`Gorynych.Outside.exe` aside (`Gorynych.Outside.old.exe`); Windows allows renaming a running exe
on the same volume. The hosts keep the old copy until they restart their servers, and its
answers still come from the new service. Its log is
`%LOCALAPPDATA%\Gorynych\logs\outside-<date>.log`.

### Registering the server

The commands for Claude Code (`claude mcp add --scope user`), Codex (`codex mcp add`) and Kimi
Code (an entry in `~/.kimi-code/mcp.json`), and how to undo each, are in
[getting-started.md](getting-started.md#optional-agents-outside-gorynych). What is known about them:

- **Claude Code.** Checked on 8 November 2026: the Code tab of Claude Desktop reads the same
  user configuration. For its first seconds the server shows as still connecting, and
  ToolSearch waits for it.
- **Kimi Code.** The `mcp.json` entry follows Kimi's docs. *Unverified:* the docs also name a
  TUI command, `/mcp-config`, that edits that file. Neither has been tried with Kimi Code 2.5.2.
- Keep the name `gorynych-outside`: the Claude adapter's deny rule matches it. Any other name
  still works, and the server still hides itself inside Gorynych.
- Optional: allow `mcp__gorynych-outside__list_sessions`, `mcp__gorynych-outside__read_session`
  and `mcp__gorynych-outside__ask_agent` in the agent's own permission settings, so they run
  without asking, as the gorynych tools do inside Gorynych. Gorynych adds no approval of its own
  for an agent outside it, so the host's approval is the only gate: leave `ask_agent` out to
  approve each question yourself.
- Timeouts (Claude Code): a question waits as long as the asked session needs, and Gorynych
  keeps the call alive with progress notifications. Leave `MCP_TOOL_TIMEOUT` (about 28 hours
  by default) and `CLAUDE_CODE_MCP_TOOL_IDLE_TIMEOUT` (30 minutes for stdio servers) as they
  are. A lower `MCP_TOOL_TIMEOUT`, or a per-server `timeout`, cuts long questions off,
  because progress does not extend it.
- To try it without changing any configuration, give the server to one run of Claude with
  `--mcp-config` (a file with `{"mcpServers": {"gorynych-outside": {"type": "stdio", "command": "<path to Gorynych.Outside.exe>"}}}`).

## Live session activity

The service reports aggregate running, waiting, and idle state through the optional
[ACP v1 session activity extension](session-activity.md), including work started by
other clients or the service and activity in sessions a client has not opened.


Outside senders receive automatic peer turn results through `receive_messages` for supported hosted recipients. A truncated result references `read_report`; the outside shim uses its private mailbox identity to read only reports addressed to it.
