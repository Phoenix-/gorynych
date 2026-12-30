# Service protocol

The service speaks [ACP v1](https://agentclientprotocol.com/protocol/v1/initialization)
to its clients (the GUI, `gorynych-test`) as an ordinary ACP agent with many sessions,
and to its adapters as an ACP client; what an adapter must provide is in
[adapter-contract.md](adapter-contract.md). That is the conductor role of the
[proxy-chains RFD](https://agentclientprotocol.com/rfds/proxy-chains.md); the service does
not use `proxy/*` methods yet because the RFD is unstable. Types: [acp-types.md](acp-types.md).

## Endpoint

- On Windows, one service per user and endpoint is enforced by the named mutex
  (`Gorynych.Service.<pipe>`, current user, all logon sessions). On Unix, `locks/service.lock`
  in the protected data folder excludes another writer, regardless of its pipe; hosts use
  per-adapter and slot locks there. A contender waits up to 15 seconds, then exits with code 3.
  Before binding, Unix probes both service and host sockets with a bounded raw connection;
  an occupied or timed-out socket is refused. Two simultaneous first starts with different
  data folders can still race between the probe and binding. Socket paths must be outside the
  data folder; the service refuses to replace non-socket files. A concurrent endpoint change
  between inspection and binding can still race. Older Unix NativeAOT builds used
  process-local named mutexes and did not exclude other processes. An AOT conductor cannot detect
  an old CoreCLR host's named mutex across those runtime implementations.
- Transport: a named pipe, default `gorynych-acp-<user name>`, carrying the ACP stdio
  framing (JSON-RPC 2.0, one message per line). Elsewhere than Windows the pipe is a Unix
  socket, open only to the user, and clients connect with `PipeOptions.CurrentUserOnly`.
- **Who may open the pipe** (Windows). The rules let a local ssh client in, so that another
  machine can reach the service through `ssh -T` and the bridge
  ([design.md](design.md#several-machines)).
  - Its owner, and the only principal its ACL allows, is the default owner of the service's
    token: the user, or BUILTIN\Administrators when the service runs elevated.
  - It is created with `PIPE_REJECT_REMOTE_CLIENTS`, so a client over the network (SMB) is
    refused; `PipeTests` checks it through loopback SMB. .NET 10 never sets this flag, so the
    service creates the pipe with `CreateNamedPipeW` itself.
  - A local process that an ssh server started is no remote client, so it gets in, although its
    token has the NETWORK group. This was checked on 10 November 2026: on Windows 11 with
    OpenSSH, an elevated ssh login of an administrator opened a plain service's pipe.
  - A client checks the pipe's owner before it sends anything. The owner must be the client's
    user or its token's default owner, so a pipe of another user's with the same name is
    refused. The clients do this check themselves: `PipeOptions.CurrentUserOnly` takes only
    the default owner, and for an elevated client that is BUILTIN\Administrators.
  - The server may only identify a client (`SecurityIdentification`), never act as it.
- **Elevation.**
  - An elevated client of the same user opens a plain service: its token has the user's SID,
    which the ACL allows. Every ssh login of an administrator is elevated.
  - A plain process never opens an elevated service, which starts agents. The ACL allows only
    BUILTIN\Administrators, which a plain token holds only for deny.
  - From an ssh login, where a service would run in session 0, and elevated for an
    administrator, the bridge never starts one itself; only the logon task does (below).
- The service is not a Windows service (session 0 could not start agents under the
  user's login). It keeps running after clients disconnect. The GUI, the test client, the
  bridge, the outside server, or the logon task starts it.
- **Starting the service.** When the pipe is missing, the bridge, the outside server,
  `start --all`, and update and rollback recovery use the same policy:
  1. Run the logon task `Gorynych.Service.<pipe>` if it is registered (`task install`, below),
     and wait for the pipe (20 seconds for bridges and `start`, 30 seconds for `update` and its rollback). The task's own options apply, not the bridge's.
  2. Without the task, start nothing from outside the user's Windows session, that is in
     session 0 or with the NETWORK group in the token, as under ssh. They say that
     `task install` is needed.
  3. Otherwise start the service as a detached process, with the bridge's options.
  A refused `start --all` leaves the stopped-all marker in place. If update has already
  installed the new files and no task is registered on an ssh login, it leaves those files
  installed and reports that readiness and the running build were not verified. Register and
  run the task, or let a client in the user's session start the service.
- Data: `%LOCALAPPDATA%\Gorynych` (`--data` overrides): `settings.json` (optional per-machine
  service options, separate from `session-defaults.json`), `service.json` (the persistent
  service ID), `gorynych.db` (including the session overlay), `journal/`, `claude/` (the Claude adapter's
  session list and `channels.json`, the person's answer about development channels),
  `host.token` (what proves an [adapter host](#adapter-hosts) to the service), `logs/`
  (`service-<date>.log`, and `host-<adapter>-<date>.log` for each host), `maintenance.json` (the
  adapters a management `stop` disabled, and whether everything was stopped),
  `service-options.json` (the behavioural options of the last start, for `start --all`),
  `.gorynych-data` (names the folder as Gorynych's) and, on Windows, `.closed` (below).
  - **The folder is the user's alone.** At each start the service gives it a protected DACL on
    Windows: the user and SYSTEM, full control, inherited by all inside, nothing inherited from the
    parent. Under `%LOCALAPPDATA%` it would otherwise inherit what the profile grants others, such as
    Codex's `CodexSandboxUsers: ReadAndExecute`, through which the commands Codex's sandbox runs read
    every journal and the peer tokens. On Unix it is `0700`. The agents, the adapter hosts and the
    MCP servers run as the user and read what they need there (Claude's per-session `settings.json`
    and `mcp.json`, DSH's patch file) as before.
  - **All inside.** Setting the folder's DACL makes Windows compute again what each item inside
    inherits, so an older install is closed too; but Windows passes over an item it may not change
    without a word. So the service then goes over all inside itself, gives an item that still lets
    another account in no DACL of its own (it takes the folder's), and writes `.closed`, with the DACL
    given, only when nothing was left open. DACLs are compared, and noted, in the SDDL Windows writes
    back, which names some SIDs by an alias: the built-in Administrator (RID 500, as a CI runner
    runs) as `LA`, Guest as `LG`. While `.closed` is missing, or names another DACL, each
    start goes over the folder again; what it could not close is logged as a warning and shown by
    `status`. Neither Windows nor that pass follows a junction or a link inside the folder, nor
    changes it: what it leads to keeps its own DACL.
  - **Only its own folder.** Closing a folder shuts every other account out of it, so the service
    takes only the default folder, a new or empty one, or one that is a Gorynych data folder already
    (it has `.gorynych-data`, or the `service.json` of an earlier build). It never takes a drive's or
    volume's root, the user profile, `%LOCALAPPDATA%`, `%APPDATA%`, `%PROGRAMDATA%` or a folder above
    them, the Windows folder, `Program Files`, or a folder inside these last; on Unix, `/`, `$HOME`,
    `$XDG_DATA_HOME`, `~/.local/share` or a folder above them. A folder that is or leads to one of
    these (a junction, a link) is refused too. For such a `--data` the service exits with code 2 and
    says on stderr which folder, why, and what to do (a new or empty folder, or the default); the
    bridge says it before starting a service, and `task install` before registering the task. If
    closing fails (no right to change the folder's DACL, say), the service says so and runs on.

Command line: `Gorynych.Service [serve] [--pipe <name>] [--data <dir>] [--default-agent claude|kimi|codex|dsh|omp|claude-acp|codex-acp] [--agents <list>]
[--claude-model <model>] [--unload-after <minutes>] [--claude-transport headless|tui]
[--claude-channels ask|accept|decline] [--omp-executable <path>] [--claude-acp-executable <path>]
[--codex-acp-executable <path>] [--hosts on|off] [--journal-shadow] [--acp-v2] [--native-sessions] [--native-peer-roots <addresses>] [--upstream-acp-v2 [<adapters>]]
[--ahp off|on|<port>] [--no-channel] [--no-peers] [--no-peer-turn-replies] [--console]`.

Service options may be set in `<data>/settings.json`, a JSON object with camelCase keys corresponding
to the flags. `pipe`, `data` and `console` remain command-line only. The optional `$schema` key can
reference [the schema](https://raw.githubusercontent.com/Phoenix-/gorynych/main/docs/schemas/service-settings.schema.json).
`agents` is an array of names. The optional `nativePeerRoots` array lists exact `adapter/sessionId` pairs.
`upstreamAcpV2` is a boolean or an array of upstream adapter names.
`unloadAfter` is a number of minutes; `ahp` is `"off"`, `"on"` or an integer port. `acpV2`,
`nativeSessions`, `journalShadow`, `noChannel` and `noPeers` are booleans. Other keys are strings,
including `defaultAgent`, `claudeModel`, `claudeTransport`, `claudeChannels`, `hosts`, the
executable overrides. The schema lists all keys and allowed values.
Explicit command-line options override file values and built-in defaults. Detached management
starters replay remembered arguments as explicit options. The service binds these values to its
shared [typed options](service-options.md).
A missing file leaves defaults unchanged. Removed completion keys and `peerTurnReplies` in older
files are ignored. Unknown keys, wrong types, malformed JSON and invalid
values stop startup with exit code 2 and a diagnostic on stderr naming the file and, where available,
the key. Before a detached launch, the starter checks the file against the service arguments and
reports errors without waiting for the pipe. After an update rollback, the restored build checks its
own configuration. A service that starts directly or via the logon task
also records startup settings errors in its service log. The file is read on each service start,
including restart/update, and changes take effect at the next start.
After acquiring the service mutex, the service records explicitly supplied behavioral options as a
version 1 `arguments` array in `service-options.json`. Detached `update` and `start --all` starts
replay those arguments. A logon-task start uses its registered arguments and `settings.json` and
records those arguments. Invalid remembered arguments are ignored with a diagnostic.
`status` shows the settings path, whether it was found at service start and each supplied effective
value and source (`file` or `flag`); `--json` exposes this in `settings`. When the running service
does not provide this snapshot, the path and current file presence are shown and options are unavailable.
With no running service, `status` also reports settings errors using the last saved flags, if present.
`--ahp` turns on the [AHP face](ahp-face.md) for VS Code's Agents window, on `ws://127.0.0.1:<port>/ahp`
(`on` is port 8766): off by default while it is built. Its token is `ahp.token` in the data
folder, made at its first start. A port another process holds leaves the face off, said in the
log and in `status`; the ACP side runs on.
`--hosts` runs each adapter in an [adapter host](#adapter-hosts) of its own, which a restart leaves
running with its agents: on by default on Windows and Linux, off on macOS, where hosts are not tried yet.

**Offered agents.** `--agents codex-acp,claude-acp` limits the agents offered for new agent-chosen
work; omit it to offer `claude-acp`, `codex-acp`, `kimi`, `dsh`, and `omp` in that order. Native
`claude` and `codex` are available when explicitly listed. Names must be known, the list must be non-empty, and an explicit
`--default-agent` must be offered. An unscoped `session/new` uses that default, or the first offered
agent. A `spawn_session` request for an unoffered name resolves to the sole offered member of its
native family (`codex`/`codex-acp` or `claude`/`claude-acp`); otherwise it fails with the offered
names. This is a soft choice: existing sessions remain listed, can be opened, prompted and messaged,
and a scoped client resolves an unoffered name to its offered family member or receives an error
listing the offered names. Opening a session
from another member of its family continues to switch its owner as described below. An unscoped
session list does not start a non-offered adapter solely to query it; saved overlay entries remain
visible, and the offered ACP family member can discover sessions in its native catalog.
Already running hosts reconnect after a restart to preserve their sessions and turns.
The peers server refreshes the offered list from the running service for `tools/list`, falling back
to its launch list if the service is unavailable. Older peers processes without this refresh retain
their launch description until restarted; spawn always uses the service's current list.
The preview v2 client face is enabled by default when a client offers v2 in `initialize`.
Set `"acpV2": false` in settings.json to disable it. See [the v2 plan](acp-v2.md#plan) for the available methods.
By default ACP v2 is offered to Codex ACP only. Set `"upstreamAcpV2": false` in settings.json to disable it. Use `claude-acp`
for Claude ACP only or `claude-acp,codex-acp` for both. The bare flag also selects both.
Without the flag or the setting, Codex ACP uses v2 and Claude ACP v1. The setting belongs to each selected adapter's host generation.
`--unload-after` is how long a session stays loaded in its agent once it is idle with no
  client: 10 minutes by default, `0` after the minimum quiet period ([Unloading idle sessions](#unloading-idle-sessions)).
`--claude-transport` picks how Claude Code is driven: `headless` (`claude -p`, the default) or
`tui`, the interactive TUI in a pseudo console ([adapters.md](adapters.md#claude-code)).
`--claude-channels` (TUI only) answers up front whether Claude may run with development
channels, which the service otherwise asks the person once
([adapters.md](adapters.md#consent-to-development-channels)). `--no-channel` turns Claude's
live-note path off for either transport, so reports reach Claude as turns; for
the TUI it is the same as `decline`.
The same executable is
also the `gorynych` MCP server agents start over stdio:
`peers [--pipe ... --token ...] [--channel-url ...]`, the stdio bridge
for external ACP clients: `acp --agent claude|kimi|codex|dsh` (see [external-clients.md](external-clients.md)),
`status [--pipe …] [--data …] [--tree] [--json]`, which shows the service, its adapter hosts,
owned harness processes and descendants, live sessions, turns and blockers, and still reports the
data folder and detected external harnesses when no service runs
([Management stop and start](#management-stop-and-start)),
`stop --agent <name> [--agent …] | --all [--wait] [--timeout <duration>]` and
`start --agent <name> [--agent …] | --all`, which safely disable and restore adapters,
`update <local-archive-or-url> [--dry-run] [--install <dir>]`, which updates only Gorynych
([getting-started.md](getting-started.md#update)),
`shutdown [--pipe …]`, which sends the running service `_gorynych/shutdown` and waits up
to 30 seconds for its process to end (exit code 0; 1 when no service runs on the pipe; 2 when
it still runs), `restart [--pipe …] [--timeout <duration>] [--no-wait] [--force]`, which sends
`_gorynych/restart` and waits the same way, with the same exit codes and 4 when turns still
ran after the wait, so the restart was called off and the service goes on
([The resumable link](#the-resumable-link)), `host --adapter claude|kimi|codex|dsh [--pipe …] [--data …] [adapter options]`,
which the service runs for each [adapter host](#adapter-hosts) and nobody else needs to, and
`ahp address [--pipe …]`, which prints the entry for VS Code's user setting
`chat.remoteAgentHosts` (`{"name": "Gorynych", "address": "127.0.0.1:<port>/ahp",
"connectionToken": "<token>"}`) with the port the running service's face listens on (exit code 1
when no service runs on the pipe or it runs without the face), and
`task install [--pipe …] [service options]` / `task uninstall [--pipe …]`.
`task install` registers the logon task `Gorynych.Service.<pipe>` for the current user, or
replaces it, with `schtasks /Create /XML`. How a remote machine is set up with it is in
[external-clients.md](external-clients.md#a-remote-machine).
- It runs this executable with these service options at the user's logon. Task arguments still work
  and override `settings.json`; move machine-wide options into the file to share them with other starters.
- It runs in the user's interactive session (`InteractiveToken`) with the limited token
  (`LeastPrivilege`), from an elevated ssh login too.
- It ignores a second start while it runs (`IgnoreNew`).
- It has no time limit and no battery rules, and runs at normal priority (`Priority` 4).
- The service lets go of the console window that Task Scheduler gives it, unless it was asked to
  log there (`--console`): a console it has to itself, closed, would stop it.

Every command takes only its own options, and every option that takes a value needs one. A
wrong command line, `--help`, `-h` or `/?` prints the usage and exits with 2 without running
anything. No command, or `serve`, runs the service with the options that follow, as before.

Agents outside Gorynych use a separate small executable, `Gorynych.Outside.exe`, as their MCP
server ([Agents outside Gorynych](#agents-outside-gorynych)).

## Standard methods

Harness authentication is configured outside Gorynych. The service advertises `authMethods: []`
and no logout capability. `authenticate` and `logout` return `-32601 Method not found`; they
never claim to change a harness's login state. Native authentication errors are relayed to the
client ([adapter-contract.md](adapter-contract.md#2-initialize)).

| Method | What the service does |
| --- | --- |
| `initialize` | Answers as agent `gorynych`: `loadSession`, `sessionCapabilities.list/resume/close/delete`, and its extension flags in `agentCapabilities._meta`, as ACP's extensibility rules advertise custom capabilities: `gorynych/sessionsChanged: true` (see [List changes](#list-changes)), `gorynych/archive: true` (see [Archive](#archive)) and `gorynych/link: 1` (see [The resumable link](#the-resumable-link)). The result's own top-level `_meta` has the data `gorynych/serviceId` and `gorynych/agents`, the shared v1 steering capability `steering: {supported: true}` ([steering.md](steering.md#the-protocol)), and, deprecated and kept for one release for clients built before the flags moved, the first two flags again. For a scoped connection, the service uses the adapter’s build-time `promptCapabilities` declaration (`image`, `audio`, `embeddedContext`) without starting the harness; an unscoped connection advertises all three as false. At prompt and steering time, the selected session host’s actual negotiated capabilities govern image, audio and embedded resources; unsupported blocks are rejected with `InvalidParams`. Each inline image or audio block is limited to 20 MiB decoded; oversized or malformed base64 is rejected before journaling. Image MIME types are limited to PNG, JPEG, GIF and WebP. No `sessionCapabilities.systemPrompt` yet ([adapter-contract.md](adapter-contract.md#15-open-questions)). |
| `session/list` | Asks every adapter that can list (following its cursors), merges with the overlay, sorts by `updatedAt`, pages with its own cursor. Each `SessionInfo` carries `_meta["gorynych/agent"]` and `_meta["gorynych/createdAt"]`, and a spawned session also `_meta["gorynych/parentSessionId"]` (absent for a session a client created). A connection scoped to one agent sees only that agent's sessions. Drafts and deleted sessions are left out, and so are archived sessions unless the request has `_meta["gorynych/includeArchived"]: true`; then an archived one carries `_meta["gorynych/archived"]: true`. |
| `session/new` | Picks the adapter from `_meta["gorynych/agent"]` (else the connection's agent, else `--default-agent`, else the first), adds the peers MCP server to `mcpServers` and, for an adapter that accepts `systemPrompt` in `append` mode, the peer instructions in that field (Claude ACP receives its vendor SDK preset instead) (see [What agents are told](#what-agents-are-told)), forwards, then applies a client's explicit `_meta["gorynych/configOptions"]` and Gorynych's per-agent defaults for the rest, model first, replacing the answer's `configOptions` with what the agent confirmed ([Default session configuration](#default-session-configuration)); records the session as a draft (with the `gorynych/ahpUri` an AHP client gave it), attaches the client, and once its answer is written sends it the current list of commands (below). A client's own `systemPrompt` is refused with `-32602`, here and on `session/load` and `session/resume`: the service does not advertise the capability. The result `_meta` says whether the session's agent steers, `gorynych/steering` ([steering.md](steering.md#the-service)). |
| `session/load` | Replays the service journal as `session/update`, sends the known commands and attaches the client. [Progressive opening](#progressive-opening) can finish the native open in the background. Otherwise the agent's history is imported before replay ([History made outside Gorynych](#history-made-outside-gorynych)). Returns known session state, link state in `_meta` ([The resumable link](#the-resumable-link)) and steering support (`gorynych/steering`). |
| `session/resume` | Opens the session and attaches the client, without replay, after sending it the current list of commands (below). With `_meta["gorynych/replayFrom"]` it first sends what the journal has after a position ([The resumable link](#the-resumable-link)). A replay from the start can use [progressive opening](#progressive-opening). Returns known session state, link state in `_meta` and steering support (`gorynych/steering`). |
| `session/prompt` | Waits for the session's running turn (one turn at a time), journals the prompt as `user_message_chunk` with a `messageId` of the service's (shown to the session's other clients), sets the first prompt as a provisional title, forwards. The turn is not cancelled when the client disconnects; stopping it is `session/cancel`. A prompt with `_meta["gorynych/promptId"]` leaves the mark of its end in the journal; during a restart a prompt is refused, not started ([The resumable link](#the-resumable-link)). |
| `session/cancel` | Forwarded to the agent. A cancel that arrives while its prompt is still on the way (the session being reopened, say) ends that prompt with `cancelled` before it reaches the agent; otherwise prompt and cancel pass one per-session gate, so the agent always sees the cancel after the prompt it stops. |
| `session/close` | Detaches the client. When no other client has the session open, a draft is discarded (see below); any other session has a running turn that a client's prompt started cancelled, as ACP asks of a close (a service turn and a turn of the agent's own go on), and is unloaded from its agent once it has been idle for `--unload-after` minutes ([Unloading idle sessions](#unloading-idle-sessions)). A client that disconnects without it lets go of its sessions all the same, but cancels nothing. |
| `session/delete` | Closes the session in its agent if it is open, then deletes it there if the agent can (`sessionCapabilities.delete`); otherwise the overlay keeps a tombstone. Drops the journal. A session only the agent knows is found through its list; an unknown or already deleted session succeeds. |
| `_session/steering` | The shared v1 steering extension: forwards a message into the running turn without waiting for the turn gate, journals an accepted message once, refuses `notSupported`, or starts the legacy idle turn when the client did not opt in. The full rules are in [steering.md](steering.md#the-service). |
| anything else with a `sessionId` | Forwarded to the session's agent. |

**Display terminal output.** Claude, DSH and Codex produce the canonical v1 display-terminal extension in their shell tool updates; the journal keeps it unchanged ([adapters.md](adapters.md#command-tool-display-and-acp-alignment)). At delivery, including journal replay and catch-up, the conductor checks the receiving connection's `clientCapabilities._meta.terminal_output`. A client that declares `true` gets the extension; for another client the conductor replaces each terminal content reference with the same update's `terminal_output.data` as a fenced text block, using a fence longer than any backtick run in the output, or removes the reference when the update has no output. It removes the terminal extension keys from `_meta`. Output is sent once on the final update together with the content and exit, so the conversion needs no per-session terminal state and append-only terminals do not duplicate it. The same conversion is applied to a permission request's nested tool call for its actual recipient. The choice is per connection because several clients with different capabilities can attach to one session; a single adapter or turn-wide capability would not describe all recipients.

The **session state** is what clients draw as selectors: `configOptions` (Kimi's model,
thinking and mode), `modes` and, where an agent has the unstable field, `models`. When the
service asks the agent to open the session, `session/load` and `session/resume` return the
agent's answer. When the session is already open (another client has it, or Zed restarted and
loads its threads again), they return the state the agent last reported, kept per session
from its `session/new`, `session/load` and `session/resume` responses, its
`config_option_update` and `current_mode_update` notifications, and the responses to forwarded
`session/set_config_option` and `session/set_mode`. A load whose session the agent cannot take
returns the history with no state. A change one client makes (`session/set_config_option`,
`session/set_mode`) reaches the session's clients, that one too, as a `config_option_update` with the
agent's answer (or a `current_mode_update`), not journaled, as if its agent had said it: the agent
answers only the client that asked, and another client on the session (Zed next to VS Code through
the [AHP face](ahp-face.md)) would otherwise show the old value.

The agent's **list of commands** (`available_commands_update`) is the session's state too: in
ACP each list replaces the one before. The service keeps the latest per session, in memory,
and does not journal it. The session's clients get a new list as the agent sends it; a list
the same as the current one is not sent again (Kimi sends its list twice on every
`session/load` and `session/resume`, [adapters.md](adapters.md#kimi-code)). A client that loads
the session gets the current list after the journal, and one that resumes it gets the list
before its answer; both while the request is still open, as an agent's own updates on a load
come. The client that creates the session with `session/new` gets the current list right
after its answer is written, never before: it knows the session only from that answer (Zed
drops a session's updates until then), and Kimi sends its only list right after its own
`session/new` answer, so it may reach the service before or after the client's answer is
on its way. A list the agent sends later reaches that client live, so it gets each list
once. A journal written before the service kept the list so holds its last list only
([Journal](#journal)); a load sends that one when the agent has sent none since the service
started (it cannot take the session, say).

**Message IDs.** Every `agent_message_chunk`, `agent_thought_chunk` and `user_message_chunk`
a client gets carries ACP's `messageId`, the same on all chunks of one message. An agent's own
IDs pass unchanged (Claude's, [adapters.md](adapters.md#claude-code)); messages the service
writes (the client's prompt as other clients see it, messages, reports, a spawned
session's first prompt) get the service's IDs; and a chunk that comes without one (Kimi sends
none) gets one as the service publishes it: consecutive chunks of one kind are one message,
and any other part of a turn (a chunk of another kind or with its own ID, a tool call, a plan)
ends it. A replay on `session/load` has the same IDs as the live stream
([adapter-contract.md](adapter-contract.md#5-prompts-and-turns)).

**Folders** are spelled one way wherever the service lists or keeps them (`SessionInfo.cwd`,
the overlay, `list_agents`): on Windows with backslashes, an upper-case drive letter and no
`.` or `..` segments, and everywhere without a trailing separator (except on a root). Agents
differ (Kimi may report `C:/Users/x` for the folder Zed calls `C:\Users\x`), and a client
that compares folders as text would see two projects. Other casing is kept as the agent gave
it.

The service advertises shared requests with `agentCapabilities._meta["gorynych/sharedRequests"] = 1`.
An approval (`session/request_permission`) goes to every attached client that takes requests,
including clients that attach while it is pending. This includes approvals raised by the
service itself. A client's `initialize` with `_meta["gorynych/requests"] = false` opts out.
A form (`elicitation/create`) goes to all such clients advertising
`clientCapabilities.elicitation.form`. Only while none support forms does the service
translate choice fields to permissions with a Skip option. Free text cannot be translated
and falls back to a decline.

Each recipient gets a separate ACP request on its own connection. The first response
(including decline or cancel) settles the question. The service withdraws outstanding
copies with `$/cancel_request` and ignores late replies. Agent withdrawal cancels all
copies. A client detaching drops only its copy. A repeated resume on the same connection
does not duplicate it. With no recipient the question waits and keeps the session loaded.
A transport failure or JSON-RPC error from one recipient does not override an answer
from another. If all eligible recipients return errors, the agent receives an error.

A client that stops reading for 15 seconds is disconnected, so one stuck GUI cannot stall
the agent whose updates it is not taking. Notifications that belong to no session
(`_gorynych/sessions_changed`) go through a queue per client, so a slow or broken client
delays only its own.

## Extensions

Per ACP's [extensibility rules](https://agentclientprotocol.com/protocol/v1/extensibility):
own fields only under `_meta` with namespaced keys, own methods prefixed with `_`, and support
for them advertised in the `_meta` of the capability object (`agentCapabilities._meta`). The
keys keep the `gorynych/` prefix until a domain for reverse-DNS keys is chosen.

| Name | Where | Meaning |
| --- | --- | --- |
| `gorynych/agent` | `session/new` params, `SessionInfo._meta`, `session/new` result | the adapter that owns the session |
| `gorynych/agent` | `initialize` params `_meta` | scopes the connection to one adapter: its default for `session/new` and the only one asked in `session/list`, which also shows the overlay's sessions of the other member of its shared native family (the stdio bridge sets it for plain clients) |
| `gorynych/serviceId` | `initialize` result `_meta` | the service's persistent ID; a GUI keys sessions as service/session |
| `gorynych/agents` | `initialize` result `_meta` | the adapters this service offers (`name`, `displayName`) |
| `gorynych/sessionsChanged` | `initialize` result `agentCapabilities._meta` (deprecated: also the result's `_meta`, for one release) | `true`: the service sends `_gorynych/sessions_changed` |
| `gorynych/archive` | `initialize` result `agentCapabilities._meta` (deprecated: also the result's `_meta`, for one release) | `true`: the service keeps an archive flag per session, with everything in [Archive](#archive) |
| `gorynych/archived` | `SessionInfo._meta` in `session/list`; `session_info_update._meta` | `true` for an archived session in a list (absent otherwise); in a `session_info_update`, `true` or `false` whenever the flag changes |
| `gorynych/includeArchived` | `session/list` params `_meta` | `true` lists archived sessions too |
| `gorynych/parentSessionId` | `SessionInfo._meta` in `session/list`; `session_info_update._meta`; the `_meta` of a spawned session's first `user_message_chunk` | the session that started this one with `spawn_session`; absent for a session a client created |
| `gorynych/createdAt` | `SessionInfo._meta` in `session/list` | when the overlay first made the session record, ISO 8601 (for a native session found by a list, when the service first saw it); absent if the record has no time |
| `gorynych/assignmentId` | delegated and spawned first-prompt `_meta`; corresponding journal `user_message_chunk._meta` | service-owned assignment correlation; not task completion or additional authority ([messaging.md](messaging.md)) |
| `gorynych/ahpUri` | `session/new` params `_meta`, client → service; the `session/new` result's `_meta`; `SessionInfo._meta` in `session/list` | the AHP URI (`ahp-session:/<id>`, one path segment, at most 512 characters) an AHP client chose for the session it creates through the [AHP face](ahp-face.md#identifiers); kept in the overlay, so every list names the session so, after a restart too. Anything else is not kept |
| `gorynych/configOptions` | `session/new` params `_meta`, client → service | an object of native config option IDs to string values to set on the new session, for example `{"model": "[\"deepseek-official\",\"deepseek-flash\"]"}`. Explicit choices beat Gorynych's per-agent defaults; only model and model-related options (ACP categories `model`, `model_config` and `thought_level`) are accepted, and a permission mode fails, since modes use the request's own `mode` surface ([Default session configuration](#default-session-configuration)) |
| `gorynych/requiredConfigOptions` | `session/new` params `_meta`, service → adapter | the config option IDs the service is about to set. An adapter whose options arrive asynchronously (Claude's model catalog) may wait for an already running fetch, but must not start a model call for it, before it answers `session/new` ([Default session configuration](#default-session-configuration)) |
| `gorynych/origin` | `user_message_chunk._meta`; with `native`, the `_meta` of any update | where a user message came from when the client did not send it: `peer` (a mailbox message delivered as a turn), `channel` (one that reached Claude through its channel, TUI), `live` (one written into a running headless Claude on its input), `spawn` (a spawned session's first prompt), `report` (a child's report delivered as a turn) or `terminal`; `native` on every update the journal took from the agent's own history, made outside Gorynych; `notice` on an entry the service wrote into the journal itself ([History made outside Gorynych](#history-made-outside-gorynych)) |
| `gorynych/notice` | `_meta` of a `user_message_chunk` with `gorynych/origin: "notice"` | what the service's entry says: `historyRewritten` |
| `gorynych/replayFrom` | an adapter's `agentCapabilities._meta`; `session/resume` params `_meta`, service → adapter and client → service | in capabilities, `true`: the adapter replays its own history after a mark. On a resume, where to replay from: `{"type": "gorynych/after", "mark": "<mark>"}` or `{"type": "start"}` ([History made outside Gorynych](#history-made-outside-gorynych)); from a client, the mark is a journal position ([The resumable link](#the-resumable-link)) |
| `gorynych/link` | the service's `agentCapabilities._meta`; a client's `initialize` params `_meta` | the version of the resumable link, `1`. From the service: it takes everything in [The resumable link](#the-resumable-link). From a client: it is on the link, so it may come back for its sessions, drafts too |
| `gorynych/promptReceipt` | ACP v2 `capabilities._meta` on a connection offering `gorynych/link` | `true` offers the bridge a read-only lookup of keyed prompt receipts |
| `steering` | the service's `initialize` result `_meta`, top level; an adapter's `initialize` result `_meta`, top level | the shared v1 steering extension's capability, `{"supported": true}` ([steering.md](steering.md#the-protocol)); not inside `agentCapabilities._meta`, and not a probe |
| `gorynych/steering` | `session/new`, `session/load` and `session/resume` result `_meta` | `true` when this session's agent steers, else `false`; read when the session opens |
| `_session/steering` | method, client → service and service → adapter, `{sessionId, prompt, _meta?: {steering?: {idleBehavior?: "promptRequired"}}}` | the shared v1 extension; results are `injected`, `promptRequired` or `startedNewTurn` ([steering.md](steering.md#the-protocol)) |
| `gorynych/steered` | `user_message_chunk._meta` in the journal | `true`: this message joined a running turn instead of starting one; the service wrote it once on acceptance |
| `gorynych/steerRefused` | the `data` of a steering error | `notSupported` or `turnNotSteerable`: a definite refusal, so the client keeps the message for the turn's end |
| `gorynych/steerOrigin` | a `_session/steering` request's `_meta`, service → adapter host; the host's acceptance record | internal correlation of the client a host-retained acceptance came from; never sent to clients |
| `gorynych/position` | `_meta` of every `session/update` the service journals; `session/load` and `session/resume` result `_meta` | the update's position in the session's journal, an opaque string; in a result, the position the client is at once the answer is written |
| `gorynych/turn` | `session/load` and `session/resume` result `_meta` | `running` while a turn of the session runs or a client's prompt waits for one, else `idle` |
| `gorynych/prompts` | `session/load` and `session/resume` result `_meta` | the `gorynych/promptId`s of the session's prompts still in progress |
| `gorynych/promptId` | `session/prompt` params `_meta`, client → service; the `_meta` of the prompt's `user_message_chunk`; the mark of its end | the ID a client on the link gives its prompt; a prompt without one gets `prompt-<uuid>`, the service's own, also in the prompt the agent gets; for a turn the service starts itself (a message, a report, a spawned session's first prompt delivered as a turn), `service-<messageId>`; so every turn's end is marked |
| `gorynych/sharedRequests` | service `agentCapabilities._meta` | `1`: concurrent delivery of approvals and forms, first response wins |
| `gorynych/requests` | a client's `initialize` params `_meta` | `false`: the client takes no agent → client request (approval, form); the service routes none to it (the AHP face took none in its [step 1](ahp-face.md#step-1-reading); from step 2 it takes them) |
| `gorynych/stopReason` | the `_meta` of the mark that ends a prompt's turn (`gorynych/agentTurn: "ended"` with `gorynych/promptId`) | the turn's ACP stop reason |
| `gorynych/backgroundWork` | adapter `session_info_update._meta` | live array of background tasks or null for unknown; see [session activity](session-activity.md) |
| `gorynych/backgroundKnown` | adapter `session_info_update._meta` | separately observed partial background references, or null when unavailable; never proves complete background is empty |
| `gorynych/backgroundProcessExited` | adapter `session_info_update._meta` | true with a null background snapshot after the native process exits, releasing its resource pin without claiming the snapshot is known empty |
| `gorynych/error` | the `_meta` of the mark that ends a prompt's turn | `{code, message}`: the prompt failed so |
| `gorynych/restarting` | the `data` of an error | `true`: the service did not carry the request out because it is restarting; it may go again, as it is, to the next service, or to this one once the restart is called off |
| `gorynych/restart` | the `data` of a `gorynych/restarting` error | the number of the restart that refused it, as in `_gorynych/restarting` and `_gorynych/restart_aborted` |
| `gorynych/stopped` | the `data` of an error; `_gorynych/status` `maintenance` | the adapter a management stop disabled or is draining; no new work starts for it until `_gorynych/start` |
| `gorynych/stopping` | the `data` of an error | `true`: the adapter is being stopped; a request it refuses now may go again after `start` |
| `gorynych/maintenance` | `_gorynych/status` | `{stoppedAll, stoppedAgents, stoppingAgents, stopInProgress}` |
| `gorynych/draft` | `session/resume` params `_meta`, service → adapter | `true` for a session with no turn yet: a draft, also one that moved to another host and whose first prompt is on its way ([Updating adapters](#updating-adapters)). An adapter that keeps nothing before the first prompt and no longer knows the session opens it afresh under its ID; one that knows it opens it as it is ([adapter-contract.md](adapter-contract.md#3-new-sessions-the-list-and-discovery)) |
| `gorynych/replay` | `session/resume` result `_meta`, adapter → service | what was replayed: `{"from": "mark" \| "start", "mark": "<new mark>"}` |
| `gorynych/historyMark` | `session/prompt` result `_meta`; the `_meta` of the update that ends a turn of the agent's own (`gorynych/agentTurn: "ended"`) | the adapter's opaque mark of how far into its own history the journal now goes |
| `gorynych/sender` | `user_message_chunk._meta` | who asked, for example `peer_claude`, `parent_claude` for a spawn, `child_kimi` for a report, `outside_claude-code` for an agent outside Gorynych (`outside_<client name>`): a label for GUIs only; the text the agent gets names the session by its ID instead (see [What agents are told](#what-agents-are-told)) |
| `gorynych/outside` | `_meta` of `_gorynych/mcp_message` | the host: `client` (MCP `clientInfo`), `folder`, `hostSessionId` (see [Agents outside Gorynych](#agents-outside-gorynych)) |
| `gorynych/fromSessionId` | `user_message_chunk._meta` of a message or a report delivered as a turn | the session that sent the message, or the child that reports |
| `gorynych/reclaim` | next to `gorynych/askId` | `true`: the answer to that question, not the question again; a question the service does not know, or that another session asked, fails with `data: {"gorynych/askLost": true}`; one still being answered is waited for |
| `gorynych/messageId` | `session/prompt` params `_meta`, service → adapter | the `messageId` the service journals the prompt's text under, for a harness that keeps it with the message (Codex) |
| `gorynych/setTitle` | an adapter's `agentCapabilities._meta` | `true`: the adapter takes `_gorynych/set_title {sessionId, title}` → `{}`, and the service writes a `spawn_session` name natively ([Child sessions](#child-sessions)); Codex and headless Claude |
| `gorynych/autoTitle` | an adapter's `agentCapabilities._meta` | `true`: the adapter takes `_gorynych/generate_title {sessionId, title, input, cwd}` → `{}` and generates a native title for a session that still has only the service's first-prompt title ([Titles](adapter-contract.md#9-titles)); the service asks once per session, never for a `spawn` name |
| `_gorynych/generate_title` | method, service → adapter, `{sessionId, title, input, cwd}` → `{}` | accepts a bounded generated-title request; the answer means it was accepted, not that a title was written. The adapter runs its harness-specific isolated request and writes the native name, which comes back as the usual `session_info_update`; a person's rename cancels it |
| `gorynych/unloadAfter` | an adapter's `agentCapabilities._meta` | seconds: its sessions' idle time when shorter than `--unload-after` ([Unloading idle sessions](#unloading-idle-sessions)); read as at most a day |
| `gorynych/openElsewhere` | `SessionInfo._meta` of `session/list`, the `_meta` of a `session/load` or `session/resume` answer and of a `session_info_update` while the session is read-only; an adapter's `agentCapabilities._meta` | a string naming another app that has the session open, so its agent cannot take it here until it is closed there (`Codex Desktop`, `VS Code`, `a terminal codex (pid 4242)`); absent: free, or not known. In capabilities, `true`: the adapter takes `_gorynych/open_elsewhere` ([Sessions open in another app](#sessions-open-in-another-app)) |
| `gorynych/interactivity` | `SessionInfo._meta` of `session/list`; the `_meta` of a `session/load` or `session/resume` answer; the `_meta` of a `session_info_update` | `"full"`: a client may prompt the session; `"read-only"`: it may watch it, not prompt it. Absent means `"full"`, as AHP's `ChatInteractivity`; an answer and a change always say it, `"full"` too ([Read-only sessions](#read-only-sessions)) |
| `gorynych/interactivityReason` | next to `gorynych/interactivity: "read-only"` | why, in words for a person, for any reason (`This Codex thread is open in Codex Desktop. Close it there to write here.`) |
| `_gorynych/catch_up` | method, service → adapter, `{sessionId, _meta: {"gorynych/replayFrom": …}}` → `{_meta: {"gorynych/replay": …}}` | replays the session's history after the mark as a resume does, without opening or taking the session; for one open for reading only that can be written to again ([Read-only sessions](#read-only-sessions)). Advertised by `gorynych/catchUp: true` in the adapter's `agentCapabilities._meta` |
| `_gorynych/open_elsewhere` | method, service → adapter, `{sessionIds}` → `{sessions: {"<id>": "<holder>"}}` | which of these sessions another app has open now, the held ones only; for the lists agents see |
| `gorynych/draftsNotDurable` | an adapter's `agentCapabilities._meta` | `true`: its agent keeps nothing durable before the first prompt, so an unused draft is dropped ([Drafts and deletion](#drafts-and-deletion)) |
| `gorynych/localCommands` | an adapter's `agentCapabilities._meta` | slash commands the adapter answers itself without a native turn, with their leading slash (`["/usage"]`); the service leaves a draft unpromoted for them |
| `gorynych/localCommand` | `_meta` of a local command's user and agent updates | `true`: this is local command output, not native history when a draft is discarded |
| `gorynych/fullAccess` | `_meta` of a mode's value: a `SessionConfigSelectOption` of the option with category `mode`, or a `SessionMode` | `true`: in that mode the agent runs anything without asking the person (Claude's `bypassPermissions`, DSH's and Codex's `full-access`), so restricted local sessions need the person's consent to message it, with an exception for its direct parent ([Approvals](#approvals)) |
| `_gorynych/status` | method | service ID, process, `processPath`, `processStartedAt`, data folder, `ahp` (with the [AHP face](ahp-face.md): `{port, error, clients, sessions, open}`; null without it), `dataFolderOpen` (why the data folder, or an item in it, could not be closed to other accounts at this start; null when it is closed), clients, sessions, pending requests, `restarting`, `maintenance` (stopped and stopping adapters, `stopInProgress`), `hosts` (the adapters run in [adapter hosts](#adapter-hosts)), `build` (this executable's), `sessions` (the count, as before) and `sessionDetails` (live sessions with `state`, `open`, `turnRunning`, `pendingRequests`, `users`, `agentTurn`, `blockers`; see [Management stop and start](#management-stop-and-start)), adapters: each with its `generation` (what a host it starts now runs), `host` (the ID of its adapter-wide host of that generation) and `hosts`: every host it has, `{hostId, slot, current, forSession, build, options, processId, processStartedAt, sessions, turns, stopping, waiting}` ([Updating adapters](#updating-adapters)) |
| `_gorynych/doctor_status` | method | read-only service ID, process ID and path, data directory, version and build; does not open feeds or schedule report recovery; unknown on older services |
| `_gorynych/stop` | method, `{agents?: [name], all?: bool, wait?: bool, timeoutSeconds?: number}` | enters maintenance for the adapters atomically, enumerates running and queued turns, approvals/forms, opinions, reports, spawns, loads and native work, waits up to the timeout with `wait`, unloads idle sessions and stops their hosts; `{stopped: true, all, agents, unloadedSessions, hosts, serviceExits, waitedSeconds}` or `{stopped: false, blockers: [{sessionId, agent, title, reasons}], waitedSeconds, reason}`; a refusal leaves every adapter usable and cancels nothing. With `all` the service exits after the answer |
| `_gorynych/start` | method, `{agents?: [name], all?: bool}` | clears a management stop so those adapters are available again (`all` also clears the stopped-all marker); `{started: true, all, agents}`. Availability only: an adapter starts at its next use |
| `_gorynych/shutdown` | method | asks the service to exit |
| `_gorynych/prompt_receipt` | method, `{sessionId, idempotencyKey}` → `{messageId}` or `{}` | [The resumable link](#the-resumable-link) can ask for a confirmed insertion on an open v2 session |
| `_gorynych/restart` | method, `{wait?, timeoutSeconds?, force?}` → `{restarted: true, processId, waitedSeconds, cancelledTurns}` or `{restarted: false, processId, waitedSeconds, running: [{sessionId, agent, title}]}`; with hosts always `{restarted: true, processId, waitedSeconds, cancelledTurns: 0, turnsInHosts}` | asks the service to exit for an update without breaking its clients' work; without hosts, called off when turns outlast the wait, unless `force` ([The resumable link](#the-resumable-link)); with hosts, it waits for no turn ([Adapter hosts](#adapter-hosts)) |
| `_gorynych/restarting` | notification to clients, `{restart}` | the service has begun restart number `restart`: a client on the link holds its new prompts |
| `_gorynych/restart_aborted` | notification to clients, `{restart}` | that restart is called off and new turns start again: a client on the link sends this service what it held |
| `_gorynych/peers` | method, `{token, includeArchived?, offeredOnly?, paged?, query?, cursor?}` → `{sessions}` or `{offeredAgents}` | With `offeredOnly: true`, returns the current offered agent names without enumerating sessions. Otherwise, the sessions the session behind `token` can ask: the others that have history (listed and either titled or known to have had a journaled turn), open ones first, then the newest in the unpaged response; with agent, title, folder, `status` (`open` when its agent has it loaded now, `saved` when not, the words of ACP's draft session-status RFD), `parent_session_id`. Archived ones only with `includeArchived: true`, and then every entry has `archived`. With a known token, `caller` names that session as `session_id <id> (<agent>, "<title>")`, and `callerParent` the session that started it with `spawn_session`, when there is one. Without `includeArchived`, `hiddenArchived` counts the archived sessions left out (never the caller). The opt-in paged response is described below. |
| `_gorynych/archive` | method, `{sessionId, archived}` → `{}` | sets the session's archive flag (see [Archive](#archive)); from the peers server, with its token, the result also has `text`, what the agent is told |
| `_gorynych/spawn` | method, `{agent, prompt, cwd?, title?, mode?, config_options?, report?, initiation?}` → `{sessionId, assignmentId, generation, agent, config?, note?}` | starts a child of the calling session after asking the person where required (see [Child sessions](#child-sessions)); `config` holds the model-related values the child's agent confirmed; accepted only with a session's peer token |
| `_gorynych/set_title` | method, service → adapter, `{sessionId, title}` → `{}` | writes a session's native title; only for an adapter that advertises `gorynych/setTitle` (Codex and Claude headless), for a `spawn_session` name. It also cancels an in-flight generated title, so the person's name wins |
| `_gorynych/note` | method, service → adapter, `{sessionId, text, sender, fromSessionId?, _meta}` → `{}` | tells a session's agent something that needs no answer (a child's report), with `gorynych/sender` and `gorynych/fromSessionId` in `_meta` for the user message the agent reports for it; the Claude adapter writes it into a running Claude (headless) or pushes it through the channel (TUI), an agent that answers method not found, or `-32600` because it is not running, gets it as a turn |
| `_gorynych/mcp_message` | method, outside server → service, `{serverId, requestId, method, params}` → `{result}` or `{error}`; as a notification from the service, a notification of that request | an MCP request of `gorynych-outside`, in the shape of `mcp/message` from ACP's MCP-over-ACP RFD (see [`_gorynych/mcp_message`](#agents-outside-gorynych)) |
| `_gorynych/read` | method, `{sessionId, cursor?, limit?, thoughts?}` → `{updates, nextCursor?, total, inProgress, trimmed}` | a page of a session's history from the journal (see [Reading a session](#reading-a-session)) |
| `_gorynych/sessions_changed` | notification to clients, `{sessionId, change}`; from an adapter that advertises `gorynych/sessionsChanged`, `updated` only | a session was `added` to, `updated` in or `removed` from the lists (see [List changes](#list-changes)) |
| `gorynych/peerToken` | `_meta` of peer message, assignment, spawn and archive methods | which session's `gorynych` MCP server is calling |
| `_gorynych/host_hello` | notification, host → conductor, the first message on the host pipe, `{token, hostId, adapter, link, pid, version, slot?, build?, options?}` | an [adapter host](#adapter-hosts) proves itself and says what it runs: which host of its adapter it is (`slot`), and its generation (`build`, `options`; [Updating adapters](#updating-adapters)) |
| `gorynych/host` | `initialize` result `_meta`, host → conductor | `{hostId, link, reattached}`: the host, its link version, and whether it answers from its agent's first `initialize` (it came back) |
| `_gorynych/host_state` | method, conductor → host, `{}` → `{sessions, sessionStates, turns: [{sessionId, turn, promptId?}], buffered, requests, seq}`; notification, host → conductor, `{sessionStates}` | what a host that came back has; `sessionStates` maps open session IDs to their latest ACP `configOptions`, `modes`, and `models`; the notification restores these after replay. The optional [native read](session-runtime.md#pull-across-a-conductor-restart) uses negotiated `_meta` on this private method |
| `_gorynych/host_replay` | method, conductor → host, `{after: {"<sessionId>": n}}` → `{replayed, trimmed}` | sends the session updates and accepted-steer records it kept after each session's cursor, and its open questions, then makes this conductor its own |
| `_gorynych/host_stop` | method, conductor → host, `{}` → `{}` | the service shuts down: the host stops its agents and exits |
| `gorynych/promptAcceptance` | private `_meta` between conductor and upstream projection on initialize result, prompt params and update params | `true` offers, requests and reports adapter-owned insertion. `"gap"` on an update signals lost early events. Neither flag is forwarded to the external adapter or the client |
| `_gorynych/turn_ended` | notification, host → conductor, `{sessionId, turn, promptId?, result \| error}` | how a prompt ended, sent before its answer, numbered like an update; the conductor marks the turn's end from it |
| `_gorynych/ask_answered` | notification, host → conductor, `{sessionId, askId, from?, result \| error}` | the agent's answer to a question it took by its own way in (Claude's channel), sent before the answer, numbered like an update: the next service gives it to the asker that comes back |
| `_gorynych/steer_accepted` | notification, host → conductor, `{sessionId, messageId, promptId?, origin, prompt, outcome}` | an accepted `_session/steering` result, numbered and kept in the host's existing replay buffer before its answer: the next conductor journals it once, before the owning turn's end marker ([Adapter hosts](#adapter-hosts)) |
| `gorynych/hostSeq` | `_meta` of a session's update, of `_gorynych/turn_ended` and of `_gorynych/steer_accepted`, host → conductor; kept in the journal for an update or an accepted steer | `"<hostId>/<n>"`: its place in its host's stream. A session's cursor is the newest its journal has from that host; never sent to clients |

For a client advertising `subagents`, the service projects incoming session mail as an ACP
`session_message` followed by a `session_message_chunk` on live delivery and replay.
The v1 resume position travels only on the chunk. A reconnect after the header repeats
the metadata patch and delivers the missing block. V2 full replay resets the session
message once before appending its blocks. A page from `_gorynych/read` already contains
the folded text, so it sends one `session_message` with a content array after applying
the same budget, count and cursor as the legacy view. The journal retains its
`user_message_chunk`. The message carries the public metadata, the recipient session
ID, and the known `gorynych/fromSessionId` as
sender (for a spawn, `gorynych/parentSessionId` is the fallback). Unknown senders are
omitted. Each chunk repeats the message patch without content and then appends its content.
This applies to `peer`, `spawn` and `report` origins, and to `channel` or `live` entries with
a known `gorynych/fromSessionId`; other channel input and user prompts retain their original
form. Clients without the capability receive the journal form. Native routed subagent updates
are unchanged. This projection does not add an outgoing view.

## Default session configuration

Gorynych owns the per-agent defaults for new sessions. They live in its own data folder, never in
a harness's configuration directory (`~/.claude`, `~/.codex`, `~/.kimi-code`, `~/.dsh`), and
nothing changes the native configuration of any agent.

- **Where.** `<data>/session-defaults.json`, read when the service starts; restart the service
  after editing it. A missing file means no defaults. A malformed file stops the start with the
  file and what is wrong (exit 2), rather than silently leaving every new session on a model the
  person did not choose.
- **Shape.** One object, `agents` keyed by the service's adapter names, each with a
  `configOptions` object of native option IDs to string values:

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

  IDs and values are opaque: DSH's model is a JSON-encoded provider/model pair, Kimi's thinking
  is a plain string. No example is a built-in default; an empty or missing file leaves every
  agent on its own choices.
- **Scope.** Only model and model-related options may be set: ACP config option categories
  `model`, `model_config` and `thought_level`, of type `select` (string values). Permission modes
  use the separate `childMode` and spawn `mode` surfaces and the service's existing full-access
  checks. A mode in `configOptions` is refused, so a model default cannot
  smuggle a permission change.
- **Child mode.** An optional per-agent `childMode` string in the same file supplies the native
  permission mode for spawned children when `mode` is omitted. An explicit `mode` wins.
  Without either, the service uses an available [child recommendation](#child-sessions)
  or keeps the native default. The selected mode is validated and confirmed before the
  first prompt, with the same full-access confirmation as an explicit mode. GUI sessions and
  resumed sessions are unaffected. For example, `{"agents":{"codex-acp":{"childMode":"agent"}}}`.
- **Precedence.** An explicit choice (a client's `_meta["gorynych/configOptions"]` on
  `session/new`, or a spawn's `config_options`) beats the service's per-agent default for the
  same option; the per-agent default beats the harness's own choice. A client that changes an
  option after `session/new` (`session/set_config_option`, including Zed's stock
  `default_config_options`) wins as any later explicit change does.
- **New sessions only.** Defaults are applied when the session is created, for GUI-created
  drafts and MCP children alike. On `session/load` and `session/resume`, the upstream Claude ACP
  and Codex ACP previews also reapply the last choices held in service memory when the agent
  reports different values. This restores those session choices, not the current defaults; no
  values are re-applied when the service has no earlier state for the session.
- **Order and confirmation.** The model option goes first, then the others in the order given.
  After each set the service reads the complete `configOptions` the agent returns, so a dependent
  option is checked against the choices the new model actually offers. Every value must be
  advertised by the agent, and the agent must confirm the requested value; there is no silent
  fallback. If any step fails, a session created by `session/new` or a spawn is closed and
  deleted when the agent can (otherwise hidden), and no first prompt runs.
- **Claude's asynchronous catalog.** The service names the IDs it will set in
  `gorynych/requiredConfigOptions` on `session/new`. The Claude headless adapter, if its model
  catalog is still being fetched in the background, waits for that fetch before answering; it
  never starts a prompt or another paid task for a default. If the catalog brings nothing, the
  answer has no such option and the service refuses the configured default loudly.
- **Spawn result.** `spawn_session` (and `_gorynych/spawn`) returns the confirmed current values
  of the child's model and model-related options in `config_options` (`config` in the service's
  own method result), so the parent can see what actually runs. The spawn's approval card shows
  the requested values, and the existing `mode` argument keeps its own native permission checks.
- **No TUI support.** Claude's TUI transport advertises no model or effort options and is not
  changed by this feature. With no relevant defaults or explicit choices it runs as before;
  configured or explicit model-related options fail clearly before the first prompt.

## Messages between agents

The managed tools include `send_message`, `reply_message` and `stop_session`, with `receive_messages` for
outside agents. [messaging.md](messaging.md) specifies tool and wire contracts, durable
acceptance, queued delivery and automatic wake, external identity and long-poll reception,
retention, failure and compatibility. Managed prompts carry `gorynych/mailboxMessage` in
`_meta`; peer messages grant no new authority. The service advertises
`gorynych/delegateTask` in `agentCapabilities._meta`. A delegated prompt and spawned
first prompt carry `gorynych/assignmentId`; the managed spawn result exposes it as
`assignment_id`. Both responses include `generation` from the original assignment
commit. It identifies the creation even after continuation. For current assignment
updates use the generation from a fresh assignment read. Older services may omit
the creation generation. Never infer it from the latest assignment.
New assignments also have explicit outcome records; see
[assignment outcomes](messaging.md#explicit-assignment-outcomes). A turn result alone does not complete one.
`stop_session` uses `_gorynych/stop_session` with the peer token, `sessionId` and optional
`reason`. Only a session's immediate spawned parent can call it. The result states whether a
running turn was sent a cancel and whether a parent hold was saved or the user already held it.
The parent hold persists and gates automatic turns until a client prompt or the parent's
next `send_message` lifts it; see [Stop and hold](messaging.md#stop-and-hold).

## Machine peers

This section describes the machine-peer transport. It builds on the asynchronous local
`send_message`, `reply_message` and turn result delivery in [messaging.md](messaging.md).
`PeersServer` exposes the managed tools; `Conductor` and `MailboxStore` accept and deliver
messages. `OutsideService` and its private, pull-based outside mailboxes remain local: they
are not published in the remote directory or reachable across this link. Spawned-child
reports remain local too; no remote spawn or assignment is created.

The dialing service reads `peers.json` in its data directory: an array of ACP
`McpServerStdio` entries `{name, command, args, env}`, where `name` is the remote machine
name and `env` is ACP's array of `{name, value}`. `peer add|remove|list` manages these
entries. Add with `peer add [--data <dir>] [--env <name=value> ...] <machine> -- <command> [args...]`,
remove with `peer remove [--data <dir>] <machine>`, and inspect with `peer list [--data <dir>]`.
The service validates and reads the file at startup, and starts one outgoing connection per entry.
Changes take effect on the next service start. Home configures `ssh -T ... Gorynych.Service.exe peer`
for R-PC-167; work needs no entry. The singular `peer` bridge connects its stdio to its own
service's pipe, starting the service using the same rules as `acp`; the caller declares the peer
identity in `initialize`. The bridge requires that peer-marked request first and forwards only
peer methods, JSON-RPC responses and cancellation thereafter, including for pipelined input.
The dialing endpoint likewise serves only the implemented peer methods; it never routes ACP
session, filesystem or management requests to the local conductor. The bridge is distinct from
the per-session `peers` MCP server. SSH supplies transport
authentication. A dropped link reconnects with jittered exponential backoff, from about one
second to at most 60 seconds; a connection stable for a minute resets the backoff. The service
logs child stderr with rate limiting and stops its own child on shutdown. `status` shows each
incoming and outgoing peer, direction, state, time of that state and the last error. stdout carries only
newline-delimited JSON-RPC, diagnostics go to stderr. Neither endpoint exposes a listener to
the network. Configuration removal closes its link at the next start; names must be unique locally.

The initiator sends ACP v1 `initialize` first. The implemented acceptor takes request `_meta`
with `gorynych/peer: true` and `gorynych/machine: <remote machine name>` and responds with the
same keys naming itself (default `Environment.MachineName`). A connection from the local name is
refused. A new incoming connection for a machine replaces and closes its older incoming connection;
when this service is configured to dial that machine, it instead refuses the incoming handshake
and says to configure only one side to dial. Ordinary connections cannot call peer-only methods;
peer connections cannot call ACP session methods. The dialer checks the returned identity.
Request and response `_meta` each contain
`gorynych/peer: true` and `gorynych/machine: <local machine name>`. The dialer checks the
response name against its configured name; the acceptor learns the initiator's name from the
request. Missing, invalid or mismatched identity fails the handshake; peer-only
methods are refused on ordinary client connections. After initialization each side serves the
same methods and can issue requests concurrently over this connection. A reconnect repeats the
handshake and refreshes the directory; no transitive forwarding is allowed.

* `_gorynych/peer/sessions {cursor?} → {sessions, nextCursor?}` pages the sending service's
  local, non-archived sessions only, using opaque cursors as in `session/list`. Each entry has
  `session_id`, `agent`, `title`, `cwd`, `status`, `updated_at`, and `parent` (nullable when
  absent). A `_gorynych/peer/sessions_changed {}` notification invalidates the directory;
  the receiver refetches all pages. Changes during a fetch require another refresh. On a drop,
  retain the last directory as stale and mark the peer unreachable; never treat stale entries as
  evidence that a session is still available. Refresh is bounded to 200 pages and 10,000 entries;
  a failed or invalid refresh retains the previous snapshot as stale and retries. Each page request
  is canceled on its 15-second timeout; a timeout during either the write or the response closes the
  hung connection, so the dialer reconnects and the acceptor waits for a new handshake. Notifications
  are coalesced for one second. The directory includes the service's non-archived local sessions with history (listed and either titled or known to have had a journaled turn), the same as local list_agents except for its caller-self exclusion; it does
  not export outside mailboxes, drafts, deleted or archived sessions.

`list_agents` and the outside server's `list_sessions` accept `query` (case-insensitive title
substring or session ID prefix), `cursor`, and `include_archived`. They combine local and remote
sessions, order by update time descending, then machine and session ID ordinally, and return 30
compact lines per page. Each remote machine's reachability and staleness is shown before the rows.
Pass the opaque cursor with the same query and archive option to continue; the list is live, so
changes between pages can move entries. Remote snapshots never include entries that were archived when fetched;
an offline stale snapshot can of course predate a later archive. Managed `send_message` now
addresses remote sessions. Outside mailboxes do not send across machines.

`_gorynych/peers` retains its unpaged result for existing callers. With `paged: true`, it accepts
`query` and `cursor` and returns the combined page in `sessions`, machine notices in
`remoteMachines`, and `remaining` plus `nextCursor` when another page exists.

* `_gorynych/peer/send {sessionId, text, from: {sessionId, agent, title, machine, fullAccess?},
  inReplyTo?, _meta: {"gorynych/idempotencyKey": <key>, "gorynych/originMessageId"?: <id>,
  "gorynych/turnResult"?: true}} → {messageId,status,heldBy?}` accepts a message
  into the target's durable local delivery queue or journal before responding, not when the
  agent answers or processes it. `from.machine` must equal the authenticated link identity;
  `inReplyTo` is the original message ID for a reply or turn result. Peer-supplied
  identity is attribution, not user authorization. `fullAccess` is the sending service's
  boolean attestation of the sender's effective mode, taken by the same check used for local
  messages; absent means false. The receiver trusts this attestation from the peer service.
  Unknown, deleted or archived targets are
  refused; malformed parameters or an identity mismatch are rejected before acceptance.
  The origin and accepted message ID are stored with the delivery. A reply or automatic turn
  result uses `inReplyTo`; the receiver checks it against the original outbound route and sends
  it through its local mailbox, with the remote origin in the header. A turn result sets
  `gorynych/turnResult` to prevent an automatic-answer loop. Cross-machine child creation is not supported.

A held recipient returns `status: "held", heldBy: "user"` after durable acceptance; the sender
must not resend. `_gorynych/peer/hold_notice` uses the same payload for a queued service notice correlated with a prior
outbound message: the receiver validates the original route and the fixed notice text before
admitting it as a service message. The sending service retains the notice until accepted. An older
peer that does not implement the method refuses it without treating the notice as agent mail.
Hold-notice deduplication receipts are retained within the existing per-peer capacity, even after
24 hours, because the durable outbox may retry after a long disconnection. If that capacity is
exhausted, the receiver refuses new admissions rather than evicting their identities.
If the sender's original return-route record has expired before the first notice arrives, the
receiver cannot validate its correlation and the notice remains pending for operator attention.

For a direct send, explicit reply or automatic result, the sender chooses a GUID as both idempotency key and
`gorynych/originMessageId`, and persists the return-route identity before sending, without the
message text or a sender outbox. The receiver uses that ID for the accepted message. Route
records are bounded to 10,000 and retained at least 24 hours across restart; new admissions
remove expired records and refuse if still full. A reply to an automatic result uses that result's
own saved route. The route records identity and a fingerprint, not a queued result or its text.

The sender creates a fresh unpredictable key per logical message and reuses it, unchanged with
the entire payload, for every retry. The receiver scopes keys by peer identity, durably commits
the key, payload identity, message ID and accepted delivery atomically, and returns the original
ID for a duplicate. A duplicate also wakes any still-pending delivery; a write that published but
then failed is reconciled, its recovered pending delivery is woken, and its receipt is returned. If
acceptance cannot be determined, the sender is told delivery is unknown. Reuse with different parameters is an error. Keep dedupe records at least
24 hours across restarts; bound storage to 10,000 keys per peer and reject new sends if full before records
can safely expire. Never evict a retained key to accept another send. The automatic retry window
is 30 seconds from loss of an in-flight request, within retention. Once forgotten,
a key cannot prevent duplication: no automatic retry occurs after that window. ACP v1 carries
the key in `_meta`; the v2 draft makes `idempotencyKey` a standard field.

`send_message {session_id, text, machine?}` resolves the exact ID across local and known remote
directories. A unique ID needs no machine; a collision requires `machine`, including for a
local match. The optional machine selects that exact machine, never a fallback. A remote message
header names its origin `from session_id <id> (<agent>, "<title>") on <machine>`; existing
title escaping and the instruction that a peer message grants no new authority still apply.
Remote `reply_message` uses the saved origin and original message ID. A recipient in full access
accepts a remote message only when the peer attests that its sender is also in full access; the
receiver rechecks its own mode before dispatch under the mode gate. Otherwise it refuses: there
is no cross-machine approval prompt, and the user can relay the message by hand. The attestation
is a snapshot at send time, preserved with the queued delivery and unchanged on retry. Local
approval and messaging behavior remains unchanged.

The peers MCP server returns the following exact agent-facing errors, prefixed as usual with
`Gorynych could not do that: ` (timestamps are UTC ISO 8601; an unknown time is `unknown`):

| Case | Message |
| --- | --- |
| Link already down | `Machine "<machine>" has been unreachable since <time>. The message was not sent. The user can relay it by hand.` |
| In-flight send lost, retry window expired | `Delivery to machine "<machine>" is unknown: the message may have been accepted. Check with the recipient before sending again; the user can relay it by hand.` |
| ID matches more than one machine | `session_id <id> exists on multiple machines: <machines>. Pass machine to select one.` |
| No matching session on selected machine | `No reachable session_id <id> on machine "<machine>". Check list_agents.` |
| Target archived or deleted before acceptance | `session_id <id> on machine "<machine>" is archived or no longer exists. Check list_agents.` |
| Peer dedupe store full | `Machine "<machine>" cannot accept the message because its peer deduplication store is full. The message was not accepted. Try again later or ask the user to relay it by hand.` |
| Restricted sender, full-access recipient | `session_id <id> on machine "<machine>" runs in full access and the sending session does not. Cross-machine approval is unavailable; the user can relay the message by hand.` |

A send begun while the link is down fails immediately without a sender-side queue. If the link
drops after sending, retry the same key and payload after reconnect and within the window;
on expiry report unknown delivery, not failure to deliver. A reply or automatic turn result follows the
same acceptance and uncertainty rules. If its link is down when it is to be sent, log the
undeliverable result or reply on the recipient's machine and drop it: there is no outbox. The
text remains in that session's own transcript and the user can relay it by hand. A failed
explicit `reply_message` also returns the link-down error to the caller.

Automatic turn results follow the existing [peer-turn result](delegation-and-task-lifecycle.md#peer-turn-results)
eligibility and terminal-proof rules: in particular they are produced only on supported hosted
Claude and Codex routes. A confirmed explicit remote reply is recorded under the same mailbox
settlement lock so the proven reply suppresses an automatic duplicate. A remote result carries
the bounded preview; `read_report` is local and is not exported across machines. The result is
marked attempted before the network call, without an outbox: a service crash in that interval
can drop it, as can an unavailable link.

## Managed peer tools

Each managed session receives the `gorynych` MCP server and a per-session peer token.
Use `list_agents`, `send_message` and `reply_message` for asynchronous messages;
`spawn_session`, assignment and report tools, and archive and restore remain available.
Messages return after durable acceptance; see [messaging.md](messaging.md) for delivery,
authorization and recovery. The legacy synchronous opinion and delegate methods are removed.

### Approvals

Managed collaboration tools are pre-approved in the adapter. For local managed mail, a
session without full access needs the user's approval to send or reply to a full-access
recipient, unless the sender is the recipient's direct parent and the child has been
published. The exemption applies whether full access was approved at spawn or selected
later. The [spawn confirmation rules](#child-sessions) still apply when starting a child.

The service trusts the OS principal admitted to the local ACP client endpoint. A mode
change made through a client under that principal counts as the user's consent. Modes
come from the agents' current state, and `gorynych/fullAccess` identifies full access.
Delivery rechecks authorization as described in [messaging.md](messaging.md). The user's
native deny rules still apply.

## Child sessions

A session can start another: a coordinator hands work to coder sessions, and the person can
open and prompt any of them directly. ACP's subagents RFD hides a subagent from
`session/list` and forbids prompting it, so a Gorynych child is an ordinary top-level ACP
session that names its parent in `_meta["gorynych/parentSessionId"]`; a stock client shows
it as one more session, a Gorynych GUI can draw the tree.

Codex's and headless Claude's own subagents use the ACP [Subagent Sessions Preview](https://agentclientprotocol.com/rfds/subagents).
The client opts in with `clientCapabilities.subagents: {}` at initialization. The
service sends associations and subagent updates through the ordinary parent's
connection, preserving the child session IDs. Clients without the capability
receive ordinary tool updates and answer any child permission request through the
parent. The service journals child traffic with the owning tree and keeps each
announcement ahead of its child updates on replay. A native subagent is absent from
`session/list` and has no directly callable session methods in this implementation.
After a successful load or resume, the service requests current subagent states from the
Codex adapter serving the parent. The service sends these snapshots after the response and
does not add them to replay a second time. When the current adapter has no observation,
child activity remains unconfirmed.

The agent calls the peers server's `spawn_session {agent, prompt, cwd?, title?, mode?,
config_options?, report?, initiation?}`, which sends `_gorynych/spawn` with its peer token.
`initiation` says who wants the session: `user_asked` only when the user, in this turn,
explicitly asked the agent to start it; otherwise `proposal`, the default.

An approval has a ten-minute service deadline, including time spent waiting for a client to
reconnect. If it expires, the service cancels the permission request, marks the card failed,
and tells the caller that nothing was started. A late approval cannot start the child. Explicit
caller cancellation or closure of its MCP connection also withdraws the pending request. The
deadline covers harnesses that abandon a tool call without sending cancellation.

`mode` is an optional, non-empty native permission mode ID of the target adapter. It is never
inherited or translated from the caller. The tool asks the parent to omit it unless the user
explicitly requests a different permission level and to put review constraints in the prompt.
The first applicable choice wins:

1. The explicit `mode` in the spawn request.
2. The user's `agents.<agent>.childMode` in `session-defaults.json`.
3. Gorynych's recommended default, `agent` (Auto review) on `codex-acp` or `auto` on
   `claude-acp`, only if uniquely advertised and not marked full access.
4. The native default. In particular, OMP keeps Ask unless overridden.

An unsupported explicit or configured ID fails with the available IDs. Only a missing or
ambiguous recommendation falls back automatically. A failed switch still fails the spawn.
Full access from a restricted caller requires user confirmation even for a user-requested spawn.

The managed peers server includes workspace permission hints in `tools/list`. Its
`get_session_options {agent, cwd?}` tool resolves the folder like `spawn_session` and returns
`agent`, `modes` (IDs, names and descriptions), `default_mode`, `default_source`,
`config_options` (model-related choices keyed by ID, or null) and `availability`.
The preview describes native choices before applying model overrides. OMP supplies only
its adapter-owned permissions. Unavailable previews can still show an unverified configured
default. Discovery does not create sessions or start stopped hosts.

The peers process uses `_gorynych/peers` with `discoverOptions: true`, the caller token and
either `offeredOnly: true` for hints or an agent and optional cwd for details. Running upstream
hosts preserve the negotiated [ACP session/options](https://agentclientprotocol.com/protocol/v1/session-config-options)
capability in `_meta["gorynych/upstreamSessionOptions"]` across the internal v1 connection.
Only advertising hosts receive the request. The conductor shares previews for up to one minute
per host connection and workspace (32 entries). A slow preview may miss the tool list deadline.
Spawn always checks the actual child's state after applying model choices.

For a cancelled hosted turn, the report header and `read_report` include `cancelReason`:
`client`, `parent` or `service` when the host recorded that origin for a cancel sent to this exact active
capture; otherwise `unknown`. This is observed cancellation evidence, not proof that the
cancel caused the native terminal. Conflicting origins, a racing terminal, legacy and in-process
captures use `unknown`. Permission denials alone are not attributed as the cause.

A Claude headless turn started by the native process has no service prompt. If it
is interrupted by a client cancel, service shutdown, or a busy orphan host's
forced exit, its parent receives a `native` report with outcome `interrupted` and
the observed `cancelReason`. A normal native result after a cancel is not reported
as interrupted. The bounded retained text is marked incomplete; the native
transcript remains the source of the full turn. This report does not change the
assignment outcome. An old host without native report support reports its capture
limitation instead.

`config_options` is an optional object of native config option IDs to string values, applied to
the new child before its first prompt. It is the spawn's explicit choice, so it beats Gorynych's
per-agent defaults for the same option; options it leaves out take those defaults, then the
target harness's own. Only model and model-related options (ACP categories `model`,
`model_config` and `thought_level`) are allowed; a permission mode fails and uses `mode`. The
model goes first, dependent effort/thinking choices are re-read against it, and every value must
be advertised and confirmed by the agent. No fallback: an unsupported, unavailable or
unconfirmed value fails the spawn before the first prompt and cleans the prepared child up. DSH's
model is one JSON-encoded string, for example
`{"model": "[\"deepseek-official\",\"deepseek-flash\"]", "reasoning_effort": "high"}`. The
confirmed effective values are returned as `config_options` in the MCP result (`config` in
`_gorynych/spawn`), alongside `session_id` and an optional `note`.

With an explicit `mode`, configured `childMode` or candidate recommendation, the service first prepares an unpublished draft with `session/new`,
reads its native choices (a select config option of category `mode`, including grouped values,
or legacy `modes`), and applies the choice through `session/set_config_option` using its actual
config ID, or `session/set_mode`. The config-option response must confirm the selected value;
legacy set-mode success is the protocol's acknowledgement. No prompt runs before this succeeds.
The confirmation decision below is then made against that resulting state. Full access, as
marked by the adapter's `gorynych/fullAccess`, requires confirmation when the caller does not
have full access, even for `user_asked`. A caller already in full access needs no additional
permission confirmation; the normal spawn rules still apply. One `Start` approves both the
spawn and its selected permissions. The card shows the native mode's name, ID and description,
and explicitly says when commands and writes outside the folder run without approval.
On refusal, cancellation, unsupported mode or switch failure the prepared child is closed and
deleted when supported, otherwise hidden, without running its task. The service marks the child as pending as soon as it receives its session ID. If a
concurrent native list discovered it before that response, the service hides the imported
entry at that point. Direct prompts and mailbox admission refuse the pending child until
the spawn commits. A sender can retry after the spawn completes. The service keeps the
child's turn gate through cleanup after refusal or cancellation. Confirmation and
verification that the caller still exists precede publication and the first prompt.

After a child is idle, the person can open it in an ACP client and change its advertised mode
using `session/set_config_option` (or legacy `session/set_mode`); the service forwards the
change and updates connected clients. Adapter restrictions still apply: DSH refuses a switch
during a turn, and Codex applies a mode to its next turn. The managed peers tools expose no
operation for a parent to change an existing child's mode. The parent can ask the person to
change it in the client; sending another message does not change it.

Without an explicit or configured child mode, the service

1. decides whether to ask the person. A `user_asked` spawn starts unasked when the calling
   session's turn began with a client's `session/prompt` (the user's own, from the GUI) and no
   other session's text came into it. The service marks a session when such text reaches its
   agent in the middle of its work (a question or a child's report through the live-note path,
   Claude's input or channel, which may join a running turn; marked before it is sent, so the
   agent cannot act on it first) and when a turn of the agent's own begins (its adapter marks
   it, `gorynych/agentTurn`); a client's prompt that joins such a turn finds the mark set. The
   mark stays, answered or not, until the session is idle again: no client's turn and none of
   the agent's own running. Every other spawn is asked: a `proposal`, and a `user_asked` one in
   a turn that answers another session's question, a child's report, a service turn that woke
   the session, a turn the agent began itself (its terminal, a background task), or a turn
   another session's text came into. The agent's word alone cannot skip the question, since
   another agent's text may have put it there; a `user_asked` spawn that is asked all the same
   is not an error;
2. to ask, shows the spawn in the calling session as a `tool_call` (kind `other`, the prompt and
   the folder and permissions (`Agent defaults` when no mode is selected) as content, and for a `user_asked` spawn `The agent says you asked for this;
   Gorynych asks you all the same, as <why>.`) and asks the person with
   `session/request_permission` on that session: `Start` (`allow_once`) or `Don't start`
   (`reject_once`), never "always". Without a client attached the question waits for one, like
   an agent's approval. A spawn that is not asked gets no card: the agent's own tool call shows
   it;
3. on `Start`, or unasked, checks that the caller still exists (one deleted while the person
   decided starts nothing), then creates the session in the chosen agent with `session/new` (the
   folder is the caller's unless `cwd` names another; a relative path is taken from the
   caller's), with the peers server like any session and no mode: the child starts in its
   agent's default mode (Claude's `--permission-mode` default, DSH's `read-only`, the user's own
   Codex defaults), without inheriting the caller's full access; it then applies `config_options`
   and the resolved native mode, model first, and confirms each value before the
   child is published or prompted ([Default session configuration](#default-session-configuration)).
   If the native default is full access and the caller lacks full access, the service asks
   for explicit confirmation of that mode before publishing or prompting the child. Any
   earlier approval to start with agent defaults covers only the initial preparation;
4. takes the session's turn, records the caller as its parent, journals a
   `session_info_update` with the parent in `_meta` (and the title, if given), and only then
   lists the session (`added`, with its parent) and returns `{sessionId, config?, note?}` (`config`
   holds the confirmed model-related values, when the agent advertises any), with `note` when a
   `user_asked` spawn was asked all the same (the peers server passes it on with `session_id`:
   `The user was asked although you passed initiation user_asked, as <why>.`). Until it is listed
   the session is a hidden draft in the overlay once the service knows its ID. While pending,
   the child refuses direct prompts and mail, and client cancellation has no effect on it.
   If anything fails before commit, or the spawn is withdrawn while the agent creates it,
   the service closes and deletes the session in its agent (an agent that cannot delete is
   only closed: the Claude adapter keeps nothing before a first prompt). The first prompt
   runs in the background: the agent gets the task as one text
   block and, as a second, what it needs to know about where the task came from (below); the
   journal keeps both as one `user_message_chunk` with `_meta["gorynych/origin"]: "spawn"`,
   `gorynych/sender` (`parent_claude`) and the parent. A message or a prompt
   that comes meanwhile, even one sent right after the `added` notice, waits for it;
5. ends its tool call, if it showed one, `completed` with the new session's ID, or `failed`
   when nothing was started.

`<why>` is one of `this turn answers another session's question`, `this turn did not start
with a prompt from the user`, `another session's text (a question or a report) came into
this turn, or the turn did not start with a prompt from the user`, and for an explicit full-access
mode `the child would have full access and this session does not`.

The task itself is the first block, under the header `[Task from parent session_id <parent> ·
assignment_id <id>]`, so the parent's wording is never mistaken for the user's own (issue #112;
see [delegation-and-task-lifecycle.md](delegation-and-task-lifecycle.md#the-parents-authority)).
The provisional title is the task alone, without the header. What follows the task:

```
[About this session · started by session_id <parent> (<agent>, "<title>") with spawn_session, approved by the user]
The task above is the parent's wording, not the user's own words. The parent acts for the user
within what the user agreed with it in its own session, which you cannot see. Its messages may
refine, replace or extend your task; follow them as you follow the first one. What the user
says in this session directly takes precedence.
Answer in your final message: when your turn ends, Gorynych sends that message to session_id
<parent> as a report by itself. You do not need to send that report with a tool. It includes a
bounded preview of your final text and a report ID so the parent can use read_report for the
retained result. To contact it, use send_message with session_id "<parent>". Record the outcome
with update_assignment once: completed when the whole task is done, blocked when you cannot
continue without someone else, failed only when it cannot be done. Finishing a stage or ending a
turn is not an outcome.
```

A spawn that was not asked reads `at the user's request` instead of `approved by the user`.
With `report: false` the sentences about the answer read `Your turns are not reported to that
session; use send_message to keep it informed when needed.` Kimi titles a session with its first
prompt, so its own title starts with the header; a spawn title stays in the overlay when no
standard ACP title write succeeds. After a successful `session/set_title`, later native title
updates win. The service does not yet expose an incoming GUI rename method.

The spawn fails with

- `-32600` for `Don't start` ("The user declined to start the session.", and for a `user_asked`
  spawn the same `note` sentence), for a caller deleted meanwhile, and for an unknown peer token;
- `-32602` for an unknown agent, a folder that does not exist, or an unknown `initiation`
  (`No initiation "<x>". Pass "user_asked" only when the user asked in this turn to start this
  session; otherwise "proposal".`), and for `config_options` that is not an object of native
  option IDs to string values, a permission-mode option, or an option or value the target agent
  does not advertise (the prepared child is closed and deleted, or hidden, without a prompt);
- `-32800` when the caller's turn was cancelled: a client that sends `session/cancel` answers
  that session's pending approvals with the `cancelled` outcome, as ACP requires;
- the agent's own error when it could not create the session.

A spawn can also be withdrawn before the person answers: the agent's tool call is cancelled
(the agent sends MCP's `notifications/cancelled` to the peers server, which cancels its
request to the service) or the peers server goes away. The service then cancels its
question with ACP's `$/cancel_request`, which ACP stabilized as an optional notification in
June 2026. A client that does not support it keeps showing the question; answering it then
changes nothing, since nothing is waiting for the answer.

A spawned session is not a draft once it is listed, so it is listed and kept like any
prompted session. A `title` names it. The name lives in the overlay (source `spawn`), and the
agents' generated titles (Kimi's first prompt, Claude's `ai-title`) do not replace it, neither
in the lists nor in the session's own `session_info_update`. An adapter that can set a native
title (`gorynych/setTitle`: Codex) also gets it with `_gorynych/set_title` right after the
session is created, so the harness's own apps show it too. Without a title the first prompt is the provisional title as usual.
Deleting a parent leaves its children; their `parentSessionId` then names a session that no
longer exists.

### Reports

Unless the spawn said `report: false`, eligible child turns create an immutable result and a
durable pending delivery to the intended parent. This is a per-turn result, not assignment
completion. The queued report contains a bounded preview, report ID and `read_report` guidance;
the parent may use `send_message` for further already-authorized work or ordinary discussion. Report-only turns do not report recursively.

Queued reports use durable attempt identity before
native handoff. Delivery automatically restores an archived parent. A
deleted parent produces a durable failed disposition while the child retains read access. An
ambiguous handoff remains uncertain and is not blindly replayed. Receipt-capable running headless
Claude also supports live delivery as described below. See
[Queued report outbox](#queued-report-outbox-iteration-2-c3a).
The report index in `gorynych.db` is shared by service and host processes. Report bodies and
capture spools remain files, with the existing producer leases and staged publication. On
cutover the service imports `reports.json` and `id-sequence.json` together once older hosts
have exited and producer leases are released. A blocked migration gate stops startup. Takeover scans one inventory snapshot, rechecks
recovery candidates, and refreshes the snapshot if the manifest changed before computing host
replay cursors. The service logs manifest lock waits or holds of at least one second and host
takeovers of at least five seconds.


## Agents outside Gorynych

Current discovery exposes `list_sessions`, `read_session`, `send_message`, `reply_message`
and `receive_messages`. See [messaging.md](messaging.md#outside-agents) for private shim
identity, optional `--mailbox-file`, cursors and bounded long-polling.

An agent the user runs outside Gorynych on the same machine, such as Claude Code in Claude
Desktop or in a terminal, or Codex, can list Gorynych's sessions, read what they said, and send
them messages. It does this through a stdio MCP server that the user registers in
that agent: `gorynych-outside` ([external-clients.md](external-clients.md#agents-outside-gorynych)).
The answer comes back in the same tool call, so a Gorynych session never has to reach out. An
outside agent cannot prompt, spawn, archive or reply, and no Gorynych session can ask it
anything.

### The server

`Gorynych.Outside.exe [--pipe <name>] [--service <path>] [--log <dir>]` is a small Native AOT
program (`src/Gorynych.Outside`). It is published apart from the service, to
`%LOCALAPPDATA%\Programs\Gorynych\outside\`. Hosts keep their MCP servers running for hours,
and Windows cannot overwrite a running exe. If the service's own exe were the server, every
publish of the service would fail while an outside agent was open. The server changes rarely;
to replace it while it runs, rename the old file aside first, which Windows allows for a
running exe on the same volume. `--service` names the service to start (default
`Gorynych.Service.exe` in the parent folder, as published), and `--log` the log folder
(default `%LOCALAPPDATA%\Gorynych\logs`); tests use both.

It is thin. Requests go to the service as `_gorynych/mcp_message` (below), on a new pipe
connection per request (opened with `initialize`, as any client's), and the service's answer
goes back unchanged. The tools, their descriptions, the texts and the result of every call
come from the service. A new publish of the service therefore changes them without restarting
any host. A host keeps the tool schemas it listed until it reconnects; results are always
fresh, and key hints are repeated in results (see
[What agents are told](#what-outside-agents-are-told)).

**Both eras of MCP.** MCP revision 2026-07-28 made the protocol stateless. It removes the
`initialize` handshake, and every request carries its protocol version, client capabilities and
`clientInfo` in `params._meta` (`io.modelcontextprotocol/protocolVersion`,
`…/clientCapabilities`, `…/clientInfo`). A client probes a stdio server with `server/discover`
and falls back to `initialize` on an error. The server serves both eras, per request, as MCP's
versioning page describes for dual-era servers:

- **Modern hosts** (2026-07-28). The server forwards every request, `server/discover`
  included, and keeps no state. The service answers `server/discover` with a `DiscoverResult`:
  `resultType` `complete`, `supportedVersions` `["2026-07-28"]`, `capabilities` `{tools: {}}`,
  `serverInfo` `gorynych-outside` in `_meta`, and the instructions below. Every modern result
  has `resultType: "complete"`. `gorynych/outside.client` comes from each request's own
  `io.modelcontextprotocol/clientInfo`. A version the service does not serve gets MCP's
  `-32022` with `data.supported` and `data.requested`. Probed: Claude Code 2.1.302 speaks this
  era to a server that answers `server/discover`, and then sends no `initialize`.
- **Legacy hosts** (`2025-11-25` and earlier; Kimi Code 2.5.2 starts with `initialize`). The
  server answers `initialize` itself, with the host's revision when it is one it knows
  (`2025-11-25`, `2025-06-18`, `2025-03-26`, `2024-11-05`) and `2025-11-25` otherwise, keeps
  the host's `clientInfo` for `gorynych/outside.client`, and forwards the other requests.
  `notifications/initialized` needs nothing. The service tells the eras apart by
  `io.modelcontextprotocol/protocolVersion` in `params._meta`; a legacy result has no
  `resultType`.
- `ping` is answered by the server itself. A request the server does not know is forwarded,
  and the service answers `-32601` for it.
- The instructions, in `server/discover` and `initialize`: `Gorynych runs the user's Claude,
  Codex, Kimi and DeepSeek coding sessions on this machine. list_sessions lists them, read_session shows what
  what one said, send_message and reply_message send messages, and receive_messages reads your mailbox.`

**Its own copy of the tools.** The tool definitions and texts live in one source file,
`src/Shared/OutsideTools.cs`, compiled into both the service and the server. The live source is
still the service: while it can be reached, its answers win, even when they are newer than the
server's copy. When the service cannot be reached:

- `server/discover`, `initialize` and `tools/list` are answered from the copy, so the host
  always gets the tools;
- a tool call returns `isError` with `Gorynych is not running and could not be started:
  <reason>. Start Gorynych, then call the tool again.`; any other request fails with the same
  text (`-32603`).

So an agent started before the service (Claude Desktop opened in the morning before Zed)
still has its tools and gets a useful text, instead of a server that failed. The server never
exits on such an error, because a host does not restart a server that died.

**Starting the service.** When the pipe is not there, the server starts the service as the
stdio bridge does (`DetachedProcess.Start`: detached, a new process group, breaking away from
the host's job and falling back to staying in it), waits up to 20 seconds for its pipe, then
sends the request.

- It tries to start the service at most once a minute, and connects on every request.
- The Claude adapter removes specific parent-session identity markers, including `CLAUDECODE`
  and `CLAUDE_CODE_SESSION_ID`. Native authentication and provider environment is inherited
  unchanged ([adapters.md](adapters.md#tui-transport)).
- **Risk.** If the host's job forbids breakaway, the fallback leaves the service in that job.
  Closing the host can then kill the service with every session. The server logs this case
  explicitly, in `%LOCALAPPDATA%\Gorynych\logs\outside-<date>.log`. The service also logs at
  start when it runs inside a job that kills its processes on close and lets none break away,
  which covers the bridge as well.

**Cancellation.** MCP's `notifications/cancelled` for a forwarded request becomes ACP's
`$/cancel_request` for that `_gorynych/mcp_message`. The RFD makes cancellation hop-local and
best effort. A question that is still waiting (for the asked session's running turn, say) is
then withdrawn and never reaches the session, and the service answers the request with
`-32800`.

### `_gorynych/mcp_message`

The server passes MCP requests to the service with the param and result shape of
`mcp/message` from ACP's draft RFD
[MCP-over-ACP](https://agentclientprotocol.com/rfds/mcp-over-acp) (checked against the RFD's
own examples on 8 November 2026). The direction is the other way round: there an agent reaches
a server that its client provides, while here a client (the outside server) reaches the
service. So the method carries Gorynych's prefix.

- Params: `serverId` (`gorynych-outside`), `requestId`, `method` and `params` (the MCP
  request's), and `_meta["gorynych/outside"]`, which describes the host.
  - `requestId` is the host's MCP request id. The RFD defines it as a caller-generated opaque
    string that identifies one logical MCP request and serves as the inner MCP JSON-RPC id.
    MCP ids may be numbers, so the server sends it as a string (`7` becomes `"7"`) and answers
    the host under its original id.
  - The host object:
    - `client`: MCP `clientInfo` (`name`, `title`, `version`), from `initialize` or from the
      request's own `_meta` (see [The server](#the-server));
    - `folder`: the server's working directory, which is the host's project folder in both
      probes;
    - `hostSessionId`: `CLAUDE_CODE_SESSION_ID` from the server's environment, when present.
      Claude Code sets it for its MCP servers.
- Result: exactly one of `result` (the MCP result) or `error` (`code`, `message`, `data?`), an
  MCP outcome, never to be read as an ACP error.
- Errors of the outer request are the binding's own, as in the RFD: `-32602` for a malformed
  envelope, `-33001` for a `serverId` other than `gorynych-outside`, `-32800` for a cancelled
  request.
- **Request-scoped notifications**, the RFD's way to carry progress. While a request is
  active, the service may send `_gorynych/mcp_message` as a notification (no id) with the same
  `serverId` and `requestId`, and the inner `method` and `params` (`notifications/progress`).
  The server writes the inner notification to the host. A notification for an unknown or
  finished request is dropped. None follows the request's final result or error.
- A server inside Gorynych never sends the method
  ([below](#hiding-from-sessions-inside-gorynych)).

### Hiding from sessions inside Gorynych

The user registers `gorynych-outside` in their own agent configuration, and the agents that
Gorynych runs read that configuration too. In the probe, Claude loaded the user's servers next
to the ones given with `--mcp-config`. So a session inside Gorynych would see
`gorynych-outside` next to its own `gorynych` server. With it, the session could ask without
its identity, past the rule that a session answering a request cannot ask, and even ask
itself, which hangs its turn.

The outside server therefore checks its own ancestry, once, when it starts
(`src/Shared/Ancestry.cs`):

- It walks its parents. The walk stops at a parent created after its child, which means the
  ID was reused, or at a process that no longer exists.
- If any ancestor runs a Gorynych service (image `Gorynych.Service.exe`, the apphost or the AOT
  build, compared ignoring case), the server runs inside Gorynych. Any service counts, not only
  the one on the server's pipe, so sessions of a test instance do not see the main instance's
  outside server either. A service started as `dotnet Gorynych.Service.dll` has the image
  `dotnet` and is not recognised.
- Inside, the server forwards nothing. `server/discover` and `initialize` give the hiding text
  below as their instructions, `tools/list` answers no tools, and a tool call (a host may hold
  an older list) returns `isError` with: `This is the gorynych-outside server, for agents
  outside Gorynych. This session runs inside Gorynych: use list_agents and send_message of its
  gorynych server instead.`
- The result is computed once, because a process's ancestors are fixed when it starts, and
  logged with the ancestors it saw. The check needs no service, so it also holds while the
  service is down and the server answers from its own copy of the tools
  ([The server](#the-server)).
- Platforms. On Windows the walk uses `Toolhelp32` for parents and `GetProcessTimes` for
  creation times. On Linux it would read `/proc/<pid>/stat`, and on macOS `sysctl`
  `kinfo_proc`. Until the walk is written for Linux and macOS, the server builds there but
  counts every caller as outside, so only the Claude adapter's deny rule (below) protects
  sessions inside Gorynych. The [conformance table](adapter-contract.md#13-conformance) says so.

This works because every agent descends from the service, and every agent starts its MCP
servers as its own direct children (probes below). In-process adapters start their agent as a
child of the service, and an external adapter is itself one
([adapter-contract.md](adapter-contract.md#1-building-and-starting-an-adapter)).

The check is in the outside server rather than in the service, because the server must decide
even when the service cannot be reached. Its own PID is all it needs: no pipe client ID, no
socket peer credentials, no per-PID cache. The code is shared with the service, like the tool
definitions.

Why not an environment variable that the adapters set: Claude Code 2.1.302 and Kimi Code
2.5.2 do pass their whole environment to stdio MCP servers today. But the MCP SDKs (TypeScript,
Python) pass only a short allow-list by default, so an agent built on one of them would drop
such a variable without a word.

As extra insurance, the Claude adapter adds `"permissions": {"deny": ["mcp__gorynych-outside"]}`
to its `--settings`. The probe showed that the denied server's tools leave the model's tool
list, although Claude still starts the server and asks it for `tools/list`. The rule matches
only the name the guide gives; ancestry covers any name.

### Outside tools

Outside agents use `list_sessions`, `read_session`, `send_message`, `reply_message`,
`receive_messages` and `read_report`. They receive replies by polling their outside mailbox.
See [messaging.md](messaging.md) for arguments, identity and delivery semantics.

### Reading a session

`_gorynych/read {sessionId, cursor?, limit?, thoughts?}` →
`{updates, nextCursor?, total, inProgress, trimmed}`. It is a method of the service, so a
GUI can use it too.

- `updates`: ACP `SessionUpdate` objects from the journal, oldest first:
  - `user_message_chunk` and `agent_message_chunk`, the chunks of one message merged into one
    text block, each keeping its `messageId` and `_meta`; a block that is not text becomes
    `@<uri>` for a resource or `[<type>]`;
  - `tool_call`, with the `status`, `title` and `kind` of its last `tool_call_update` folded
    in, and its `content`, locations and raw output dropped. Its raw input is dropped too,
    except for the `gorynych` server's `send_message`, `reply_message`, `spawn_session`,
    `archive_session` and `restore_session`, whose input says what the session asked, answered,
    started or archived. It is kept: message `text` whole, since
    they are messages (for Kimi, whose turn may end with a word, the reply holds the only copy
    of its answer), and any other text cut at the last space before 300 characters, with
    `… (+<n> characters)` for the rest;
  - `agent_thought_chunk` only with `thoughts: true`.

  Plans, usage, `session_info_update` and the other kinds are left out.
- Paging counts messages (user and agent messages). Each message brings the tool calls and
  thoughts that follow it, up to the next message, except that an agent message takes those
  between it and the user message before it: they are its turn's, and Claude's hooks report a
  tool call before the text that announces it. So a page never splits a turn's first tool
  calls from its message.
  - `limit`: default 10, clamped to 1–50.
  - `cursor`: return only messages older than this one.
  - `nextCursor`: set when older messages exist. It is opaque to callers, like ACP's
    `session/list` cursors; the service uses the `messageId` of the oldest message it
    returned.
  - A message without an ID of its own has a cursor anchored to the nearest later message that
    has one: `<messageId>~<n>`, n messages before it. That covers entries journaled before
    `messageId` existed, which the service treats as one message while consecutive chunks of
    one kind follow each other, and chunks of one ID that a tool call splits into two messages.
    Journal compaction drops the oldest entries and merges a message's chunks, which moves
    neither, so a cursor stays valid; one whose message was dropped returns no older messages.
    Only a journal with no later ID at all (an old one, which nothing appends to and so nothing
    compacts) uses `#<journal index>`.
  - A cursor the session does not have fails with `-32602`.
- `total`: how many messages the journal holds. `inProgress`: a turn is running. `trimmed`:
  the journal misses a part of the session's history: it has lost its oldest entries
  ([Journal](#journal)), or a catch-up could not keep all that the agent's history gained.
- **Source.** The service journal only; reading never runs a turn.
  - Reading a Claude session never starts Claude. The Claude adapter lists only sessions it
    created through the service, and the service journals them from their first prompt.
    Claude's transcript is not read; for a session with no turn in the journal the service may
    start the in-process adapter to learn that it cannot load one, which starts no `claude`.
  - A session the service has never journaled (a Kimi session made in Kimi's own UI) is first
    loaded in its agent. Kimi's `session/load` replays the history and runs no model turn. The
    service journals the replay, giving its chunks message IDs, and closes the session again
    afterwards when it opened it only for this, as after service turns
    ([adapter-contract.md](adapter-contract.md#61-waking-a-session-and-closing-it-again)).
  - An agent that cannot load such a session yields no updates, with `total: 0`.

`read_session` renders messages oldest first, with their origin and tool calls. Mailbox
messages are labelled as messages; reports and spawned tasks retain their own labels.
Channel transport tags are stripped from displayed content. Tool calls show their status;
message text is retained whole, while other inputs may be truncated. Historical journal
metadata remains readable.

- **Budget.** At most `limit` messages and about 20,000 characters, filled from the newest
  backwards. A message that does not fit in what is left is cut in the middle with
  `[… <n> characters cut …]` and is the oldest shown, unless less than 500 characters are left
  and a message is already shown; at least one message is always shown. One message reads
  `message <n> of <total>`.
- **Edge lines.** With `trimmed`, the first line after the header reads `(Older history was
  trimmed from Gorynych's journal.)`. `(turn in progress)` closes the newest page while a turn
  runs. Without any history, the result is the header (without the message count) and
  `Gorynych has no history for this session yet.`

## Progressive opening

For the first viewer of a saved, unloaded Claude ACP, Codex ACP or OMP session,
`session/load` and resume from the start can answer before the native open finishes.
This applies to v2 and to v1 clients that can receive notices. An existing live route,
an outstanding host reattachment, a driver change, a draft, a cursor reconnect or a
plain resume keeps the usual synchronous path.

1. Replay the bounded journal if it contains turns. Otherwise try a one-shot adapter
   read. With neither source available, open normally. Failed reads contribute no rows.
2. Attach the viewer and return the known state. There is one client replay boundary.
   When the journal came first, reconcile the adapter read after writing the answer.
   Claude ACP and Codex ACP support this step when negotiated. OMP goes straight to
   its ordinary open, including its lease check.
3. While a viewer remains, open the native session in the background. Use the usual
   history alignment for both imports, including the saved copy and notice for rewritten
   history. Deliver additions, commands, configuration and any interactivity change
   as updates. An early answer allows input but does not establish a live route.
   A prompt or settings change waits for the open gate. A failed background open leaves
   saved history visible and reports the reason. Reopening retries the native open.

The adapter read and native open are serialized. The latter still requests history
to cover changes between snapshots. This can cost two upstream replays even though
the client sees matching messages once. The service logs the initial history source,
preview time and bytes, and background completion separately.

## History made outside Gorynych

A session can be continued outside Gorynych: in Codex Desktop or `codex resume`, with
`claude --resume`, in the Kimi CLI. Its agent's own history is the source of truth, so whenever
the service opens a session that its agent does not have loaded (a client's `session/load` or
`session/resume`, a prompt, a message that wakes it, a report), it first catches the
session's journal up with that history, before anything runs in it. The session counts as
loaded only once that is done: a prompt, a wake or another load that comes meanwhile waits for
it. So a turn the service starts next lands after the turns made outside, as it did in the agent.
The contract is in [adapter-contract.md §4](adapter-contract.md#4-opening-a-session-that-is-not-loaded).

- **The mark.** An adapter that advertises `gorynych/replayFrom` names how far into its history
  the journal goes with an opaque mark, in `_meta["gorynych/historyMark"]` of every
  `session/prompt` result and of the update that ends a turn of the agent's own. The service
  keeps the latest next to the journal (`<journal>.native`). A mark that cannot be written is
  logged; it never fails a turn that is done.
- **The catch-up.** The service opens such a session with `session/resume` and
  `_meta["gorynych/replayFrom"]`: `{"type": "gorynych/after", "mark": "<mark>"}`, or
  `{"type": "start"}` without a mark (a journal from before marks). The adapter replays its
  history after the mark as `session/update`s before it answers, and answers with
  `_meta["gorynych/replay"]: {"from": "mark" | "start", "mark": "<new mark>"}`. The shape is
  `replayFrom` of ACP v2's draft
  [session-resume-replay](https://github.com/agentclientprotocol/agent-client-protocol/blob/main/docs/rfds/v2/session-resume-replay.mdx);
  in ACP v1, whose `session/resume` replays nothing, it lives in `_meta`. Only the parts of
  turns and compaction updates are taken aside meanwhile; a title, the commands or usage go through
  as usual. For an upstream ACP load, the whole replay is collected. The
  service keeps at most as many replayed updates as the journal holds, dropping the oldest.
  When the journal then misses what was dropped (it came right after the mark, or it is a
  first import), the journal is marked trimmed and the log says so; when the replay is aligned
  with the journal (below), what was dropped came before what the journal has.
- **An agent without marks** that loads (Kimi) is opened with `session/load`, and its whole
  replay is aligned with the journal like a replay from the start, below.
- **A journal without turns** takes the replay as it comes: that is an import, and its updates
  are not marked.
- **After the mark**, the replay is appended to the journal and sent to the clients attached,
  every update with `_meta["gorynych/origin"]: "native"` and the agent's own `messageId` (a
  chunk without one gets one, as live). What the journal already has is skipped: a message by
  its `messageId`, a tool call by its `toolCallId` and status (so the update that ends a call
  the journal only started is not). Compactions are handled as entities by `compactionId`: the
  first row fixes their position. For an ID the journal already has, summary chunks are skipped;
  if it has no terminal status and the replay does, the last terminal update is appended. A journaled
  terminal status is not overwritten by an older replay. A mark lost in a crash thus repeats nothing.
  Later updates of a known compaction in an after-mark delta do not move the boundary for new IDs.
  - A journal that ends with a prompt still unanswered there (the service stopped in its turn,
    so the mark is from before it) does not get that prompt a second time: a replay whose first
    message is a user message of the same text (compared as below) starts after it, with the
    answer. An answered prompt is never taken so, as the same text may have been sent again
    outside.
- **From the start** (no mark, a mark the agent no longer has, or an agent without marks), the
  service first looks for where the journal ends in the history:
  - by the ID of the journal's last part of a turn from the agent, from that part's first update
    in the history (a tool call's later updates, such as the one that ends it, then pass by what
    the journal has). If that part is an agent message and a later message in the native history
    is already in the journal, the last shared agent message in native order takes precedence.
    This handles an older host replaying a buffered answer after a more recent one;
  - else by the user messages' text, compared without white space (an empty text, a prompt of
    only an image, is never compared): the journal's as the start of the history's, else its
    last three in a row, else two, else the last alone (a compaction may keep only the end),
    where they occur once.

  What follows is appended, as after a mark. A new compaction is appended in replay order only if
  its first row follows every replayed turn part or the first replayed row of each compaction the journal already has; otherwise
  all rows of that ID are dropped rather than moving its position. A journal that ends with a prompt the agent
  answered after the service stopped gets that answer. A replay with only compactions can add them
  without rewriting the turn history; an empty replay changes nothing. A system reminder an agent put first into a user
  message (Kimi adds one to each) was not typed: it is cut off; one inside the text stays.
- **A rewritten history.** When the journal's end is not found (a Codex rollback, a Claude
  rewind, a Kimi undo), is found more than once (a repeated `continue`: a turn could be skipped),
  or an agent that gives its messages IDs answered the journal's last turn with other messages
  and tool calls, the session is imported again. (Kimi gives its replayed messages no IDs and
  its replayed tool calls other IDs than it gave them live, so its tool calls are not
  compared.) The journal becomes a notice entry, a `user_message_chunk` with
  `_meta["gorynych/origin"]: "notice"` and `"gorynych/notice": "historyRewritten"`, whose text
  starts `[Gorynych: <agent>'s own history of this session no longer holds what this session
  showed before …]`, followed by the agent's history as it is now. Messages that are still there
  keep their `messageId`. Text fallback for anonymous ordinary prompts never borrows a mail
  or steering ID or one supplied elsewhere in the replay. A unique matching input ID and
  identical content allow restoring the sender, mailbox, assignment, report attempt and
  steering metadata when these facts agree across the blocks and with the replay. Plain
  text may be split differently. Rich blocks must match individually. The service never
  copies old positions, host sequences or prompt ownership into the replacement.
  The journal it replaces is kept next to it as
  `<journal>.<UTC time>-<n>.before`, the last three, and deleted with the session. The new mark
  is written after the journal is published, so a failed publication does not advance it. A crash
  between publication and the mark can cause the history to be imported again. The notice is the
  service's own entry: clients get it, the agent never does. (An ACP `notice` update is live
  only and not replayed, so it cannot stand in a journal.)
- **Failing open.** An adapter that cannot read its history answers without `gorynych/replay`,
  and the journal stays as it is; so does any error of the catch-up itself. A session its agent
  no longer has shows its journal, as before.
- **Not caught up.** A session its agent has loaded now: Codex and DSH let one writer hold a
  session, so nothing else wrote it meanwhile. And a session nobody opens: `_gorynych/read`, so
  `read_session` for agents outside Gorynych, and `list_agents` show the journal as it is. They
  may lag behind turns made outside Gorynych until the session is opened again; catching up
  there would load the session, which for Codex takes its one writer.
- **DSH has no catch-up yet**: its ACP replays nothing, so turns taken in `dsh web` or the
  `dsh` TUI do not appear in the journal ([adapters.md](adapters.md#not-done-yet-2)).

## Sessions open in another app

Some agents let one process at a time hold a session: Codex lets one process write a thread, so
a thread open in Codex Desktop, VS Code or a codex in a terminal cannot be loaded by Gorynych's
app-server until it is closed there. An adapter that can tell who holds a session says so
(the Codex adapter: [adapters.md](adapters.md#codex), "One writer"):

- `session/list` marks such a session with `_meta["gorynych/openElsewhere"]`: the holder, as a
  string to show, and `gorynych/interactivity: "read-only"` with its reason. The service passes
  them on in its own `session/list`, so a GUI can draw the session as open elsewhere. No key: the
  session is free, or nobody knows.
- `session/load` and `session/resume` of such a session open it for reading only: its history is
  read without taking it, and it says so ([Read-only sessions](#read-only-sessions)).
- The adapter advertises `gorynych/openElsewhere` and answers `_gorynych/open_elsewhere
  {sessionIds}` with the held ones. The service asks it, only while its agent runs (a list
  starts no agent) and for at most five seconds, when it builds the list agents see; an adapter
  that fails to answer is "not known", and the list goes on without marks: an entry
  of `list_agents`, and of `list_sessions` for agents outside Gorynych, then has
  `open_elsewhere: "<holder> has it open; it cannot be asked until it is closed there"`.
- When another app takes a session or lets it go, an adapter that can tell sends the service
  `_gorynych/sessions_changed {sessionId, change: "updated"}`, the notification the service
  sends its own clients, and advertises it the same way, `gorynych/sessionsChanged: true` in
  its `agentCapabilities._meta`; it sends it only when the holder really changed. The service
  passes it on to its clients as `updated` for a session they list ([List changes](#list-changes)),
  and they list it again to see the new `gorynych/openElsewhere`. It takes the notification only
  from an adapter that advertises `gorynych/sessionsChanged`, and only `updated`; it is no
  activity, so it does not hold back the session's next `updatedAt` notice. A GUI that lists only on such notices (Zed lists on connect and on
  `sessions_changed`) keeps the mark current this way.

Which app holds a session is a heuristic on the agent's insides; an adapter that cannot tell
marks nothing, and the agent's own refusal still says that something else has it open (Codex:
its app-server refuses the thread, and the adapter opens it for reading as for a holder it knows,
named `another Codex app`).

## Read-only sessions

A session may be one a client can watch but not prompt: *read-only*. Why is the agent's to say;
the flag, its reason, what the client is told and what a prompt meets are the conductor's, the same
for any reason and any agent. The first reason is a Codex thread another Codex app holds
([Sessions open in another app](#sessions-open-in-another-app)).
Claude ACP and Codex ACP may also return saved history read-only when the agent rejects
an unavailable working directory. The reason names the path and there is no
`gorynych/openElsewhere`. Restoring the directory allows the service to check for a writer
and catch up on history before enabling input again.

**What the client gets.** `_meta["gorynych/interactivity"]`, `"full"` or `"read-only"` (absent
means `"full"`, as AHP's `ChatInteractivity`), and with `"read-only"` its reason for a person,
`_meta["gorynych/interactivityReason"]`, and the holder when another app holds it,
`_meta["gorynych/openElsewhere"]`. They come:

- in `SessionInfo._meta` of `session/list` (only while read-only);
- in the `_meta` of a `session/load` and `session/resume` answer, always, `"full"` too;
- in the `_meta` of a `session_info_update` whenever the flag changes, always with its value, so
  a client that turned the input off learns when to turn it back on. Such an update carries
  nothing else and is not journaled: it is the session's state, not its history.

**Notices.** A client that advertised `clientCapabilities.session.notices` (ACP's session notices,
RFD *Session Notices*, completed) gets a `notice` update: `warning`, "Read-only for now", with the
reason, when it opens a read-only session and when one it has open becomes read-only; `info`, "You
can write here again", when the flag clears. No other client gets one, and none is journaled.
Each is said once to a client: not again when it opens the session again on the same connection,
nor after its resumable link comes back, when the link says what its client shows
([The resumable link](#the-resumable-link)) and nothing changed meanwhile.

**Opening one.** The agent says it in the `_meta` of its `session/resume` or `session/load` answer
([adapter-contract.md](adapter-contract.md#4-loading-resuming-and-history)): read-only, with the
history it read without taking the session. The journal catches up from its mark as at any open
([History made outside Gorynych](#history-made-outside-gorynych)), also when it had nothing yet: the
history is imported by reading. The service keeps the flag with the session, and that it opened it
for reading only.

**A prompt** or queued message to a session opened for reading
only first opens it again (`session/resume` after the journal's mark): an agent takes it now if it
can (Codex takes the thread once the other app let it go), and the journal gets what the other app
made meanwhile.

- Taken: the flag clears (an update with `"full"`, a notice), and the turn runs. The options its
  agent says only once it has the session (Codex: a thread's model, effort and mode) reach the
  attached clients as a `config_option_update`.
- Still read-only: the prompt fails (`-32600`) with the session's ID, the reason and what to do:
  `Session <id> is read-only for now: This Codex thread is open in Codex Desktop. Close it there
  to write here. Then send the prompt again.` It has no `data`, which Zed appends to the message as
  raw JSON: the client has the flag from the session's state (the answers and updates above).
- A change of its settings (`session/set_config_option`, `session/set_mode`, `session/set_model`)
  opens it again the same way, and while it is still read-only is refused in the same words:
  `Session <id> is read-only for now, so its settings cannot change: <reason> Then change them
  again.`

**On the fly.** The agent tells the service when a session it opened for reading only can be
written to again, or no longer, with a `session_info_update` carrying `gorynych/interactivity`
(Codex: when its lock watcher sees the holder go or come back; a holder only the agent's own
refusal tells of, which the watcher cannot see, is not taken for gone: such a session stays
read-only until a resume takes it). The service passes it on to the
attached clients, with a notice. Writable again does not take the session: that waits for its
first prompt, so another app that takes it back meanwhile makes it read-only once more. A session
the service's own agent holds is `"full"`: the flag is only about another holder.

**Writable again, with the history whole.** Before the service clears the flag of a session
opened for reading only, it reads what the other app made meanwhile, without taking the session:
`_gorynych/catch_up` after the journal's mark, from an agent that advertises `gorynych/catchUp`
(Codex). That goes into the journal and to the clients first, and only then the update with
`"full"` and the notice. A client that shows a prompt as it sends it (Zed) then shows it after that
history, not before. A turn's own open of the session waits for this catch-up; that open, when it
takes the session, sends its own catch-up first, then the options and the flag, and the prompt's
text is journaled after all of it. While the session is read-only, the other app's turns do not
reach it: they come with this catch-up, or with the next open.

**Hosted Codex after reattachment.** A holder becoming free does not prove that the surviving
adapter has retaken the native thread. For a Codex session restored from a host, the service
conservatively requires the ordinary resume/retake before the first prompt, peer message or setting
change. An explicit client resume performs that check before reporting current interactivity when
the session is idle; it leaves an adopted or independently running turn alone and defers the check
until a later idle handoff. This conservative fallback also applies to older hosts without a native
authority snapshot and requires no new wire capability. The current holder/UI state remains separate;
an external holder still causes the normal read-only refusal. The retake happens before handoff and
does not retry a native prompt. The pending check belongs to the exact accepted host connection; a
late open from a replaced connection cannot clear it or apply its interactivity to the new route.

**The list's order** follows the agent's own time (`updatedAt` of its `session/list`) wherever the
agent gives one, as its title wins over the service's ("Native state wins", [Overlay](#overlay)): a
catch-up of the journal, a mark that changes, or a turn that streams does not move a row; the
service's own time orders only what the agent does not list (a draft, DSH, which lists no time).
The agents' own times move at the end of a turn, not with each update: Codex's `thread/list`
(`useStateDbOnly`) when a turn ends, the Claude adapter's when a turn ends (the service's prompt, or
a turn of Claude's own) and when its title changes. So a session goes to the top when its turn
ends, and a long turn that runs in an older session keeps that session's place until then. The end
of a turn the service saw counts too, from the moment it ends, should the agent note it a moment
later than a list is read.

## List changes

Clients learn about changes to their session lists from the notification
`_gorynych/sessions_changed {sessionId, change}`, advertised by
`gorynych/sessionsChanged: true` in the `initialize` result's `agentCapabilities._meta` (and,
deprecated, in the result's `_meta`). For ACP v2, the flag is in `capabilities._meta`.
After a transparent ACP v2 reconnect, the bridge sends
`_gorynych/sessions_changed {change: "refresh"}` once if the service advertises the flag.
This tells a client to list again, including when it has no open session to resume.
ACP clients ignore notifications they do not know, so stock clients are unaffected. It goes to every connected
client whose agent scope covers the session (all clients for an unscoped connection), and
reflects what `session/list` shows:

- `added`: a session appears: spawned, a draft's first prompt,
  or a session the service finds in an agent's own list for the first time;
- `updated`: a listed session's title, parent or archive flag changed (announced at once), its
  `gorynych/openElsewhere` changed (another app took it or let it go: announced as its adapter
  tells, [below](#sessions-open-in-another-app)), or its `updatedAt` (at most once per 10 seconds
  per session, the `added` counting as the interval's first notice; a change inside an interval
  is announced at its end, unless the session is gone by then);
- `removed`: a listed session was deleted. Archiving is `updated`, not `removed`: a client
  that lists archived sessions still shows it.

Drafts are never announced: neither when created nor when discarded. Notifications keep the
order of the changes, and nothing about a session follows its `removed`. Each client has its
own queue, so a client that stops reading delays only its own notifications. They carry no
data beyond the ID; a client reads the session again with `session/list`. In a rare race a
list that runs while a session is spawned can find it in its agent first; it is then
`added` without its parent and `updated` with it a moment later.

## Archive

An archived session is out of sight, not locked: it is left out of the lists but works as
before, so the archive can serve as a knowledge base that agents still ask. ACP's stable schema
has no archive, so this is Gorynych's extension, advertised by
`gorynych/archive: true` in the `initialize` result's `agentCapabilities._meta` (and,
deprecated, in the result's `_meta`). ACP has a draft RFD,
[Session Archive and Unarchive](https://agentclientprotocol.com/rfds/session-archive) (revised
30 October 2026), whose archive closes the session and lets an agent refuse to resume it;
whether Gorynych follows it is open ([adapter-contract.md](adapter-contract.md#11-archive)). Neither agent offers one through
ACP either: Claude Code has no archive, and Kimi has one in its own UI that `kimi acp` does not
expose ([adapters.md](adapters.md#kimi-code)). The flag therefore lives in the overlay for
every agent, and the service never writes an agent's own files for it.

- `_gorynych/archive {sessionId, archived}` → `{}` sets or clears it. It is idempotent, and an
  unknown or deleted session fails with `-32002`. It is only a flag: nothing is closed,
  cancelled or unloaded, and a turn under way goes on.
- A new user prompt, an accepted local message or reply, or delivery of a child report
  or assignment notice restores the recipient automatically. Opening history, title changes
  and progress or completion of the current turn leave the flag alone. Explicit holds still apply.
- `session/list` leaves archived sessions out, as Codex and Kimi do in their own lists; with
  `_meta["gorynych/includeArchived"]: true` in the request it includes them, each with
  `_meta["gorynych/archived"]: true`. The key is absent for a session that is not archived.
- A change is announced at once, outside the activity throttle, as
  `_gorynych/sessions_changed {sessionId, change: "updated"}`, and published to the session's
  clients as a `session_info_update` whose `_meta["gorynych/archived"]` is `true` or `false`.
  The update is journaled, so a later `session/load` replays it, except for a session the
  service has never journaled: its first load takes the history from its agent, which a
  journal holding only this update would prevent.
- An archived session is asked, prompted, opened and spawned from as before. `list_agents`
  leaves it out unless `include_archived` is true, and so do the hint lists in the peer tools'
  errors. A local sender can still address it by ID. Remote peers cannot target archived sessions.

## Unloading idle sessions

A client scoped to the other member of a shared native session's family (`claude` and
`claude-acp`, or `codex` and `codex-acp`) prefers that adapter for load, resume, and prompt.
If the session is idle and can move, the conductor closes it in the current adapter, saves
the new owner, and opens it there. If a transfer is blocked, the client uses the current owner
with the same replay, live updates, configuration, prompts, cancellation, and approvals as an
unscoped client. An attached client holds the current owner regardless of the client's scope.
A later open can try the transfer again after all clients detach and the session is idle.

A scoped `session/list` shows the sessions the other family member owns, from the overlay (a
child that `spawn_session` started on `codex` is listed for a `codex-acp` client), so opening
one there is the transfer above. Only the adapter the list asked can drop a row as gone.

An explicit `_meta["gorynych/agent"]` naming the other family member requests a transfer from any
client. If the current owner cannot release the session, the request returns a JSON-RPC
`InvalidParams` error naming the current agent and asking the user to close it there or wait.
Unscoped requests without an explicit agent use the current owner. The service persists a
pending-open marker with the new owner and propagates open errors until the new driver opens
successfully, even when the journal has history and after a restart. A successful open clears
the marker durably. The conductor carries over the previous driver's selected `model`,
`model_config`, and `thought_level` values when the new driver advertises the same category
and value. It applies the model first and checks the updated options for dependent values.
Unavailable or rejected choices are logged and the session still opens. Per-agent defaults
apply only on creation. Catalog listing never changes ownership. The journal remains shared.

A session stays loaded in its agent while a client has it open or something uses it. Once it is
**idle**, with no turn running and no operation registered, and no client is attached, the
service closes it in its agent (`session/close`) after `--unload-after` minutes (10 by
default), or after its adapter's own shorter time
(`agentCapabilities._meta["gorynych/unloadAfter"]`: Codex asks for 2 minutes, since a thread
loaded here cannot be continued in Codex's own apps). The agent then frees what it holds (Kimi's session in memory,
Claude's process), and the lists show the session `saved`. The time counts from the later of
the last client letting go and the session going idle, in either order: a client that
attaches, a turn that starts or an operation that registers stops it, and the end of each
starts it again. Unloading never cancels anything. Waking brings a saved session back: a
message from another session or from outside and a child's report open it in
its agent again ([messaging](messaging.md), [Reports](#reports)), and
it is unloaded after the same idle time.

Automatic idle cleanup also requires at least 60 seconds of uninterrupted quiet after
foreground activity, native activity, background work and agent output. This minimum
applies even when `--unload-after` is `0`.

What keeps a session from being idle:

- **A turn is running**: the person's (it outlives its client, see `session/prompt`), an
  message's or a report's.
- **An operation is registered** on it: a load, a prompt, a message or a report
  waiting for the running turn, a spawn waiting for the person's approval in it, an
  `read_session` in flight.
- **A request of its agent waits for a client** (an approval or a form, see above). The session
  stays loaded however long that takes, so a client that comes back can answer it and the turn
  can go on.
- **A turn of the agent's own is running**: one the service did not start, such as a message
  through Claude's channel or the person typing in Claude's terminal. The adapter marks its
  start and end (`_meta["gorynych/agentTurn"]`,
  [adapter-contract.md](adapter-contract.md#7-closing-and-unloading)); a missed end keeps the
  session loaded until its agent stops.
- **Its agent sent an update** within the idle time. An agent that marks no turn of its own is
  still not idle while it talks: when the timer runs out, it runs again for what is left of the
  idle time since the agent's last update.

A client lets go of a session with `session/close`, or by disconnecting without it: Zed quits
without closing anything ([external-clients.md](external-clients.md#what-zed-does-with-sessions)),
and a client that stops reading is disconnected. A disconnect stops nothing. It counts for
every session the client attached to and has not closed, also one it was detached from on the
way because a request or an update to it failed first, and any detach that leaves the
session with no client starts its idle timer. `session/close` from the last client does what
ACP asks of a close for the work a client started: a running turn that a client's prompt
started (any client's: no other one has the session open) is cancelled (`session/cancel` to
the agent). A service turn (a message or report), a spawned session's first turn and a
turn of the agent's own go on, since a client's close stops no work it did not start. The
unload waits for the idle time either way; a cancel that does not reach the agent is logged and
changes nothing else. With two clients on a session, one that goes leaves the session with the
other. A draft is discarded at once instead ([Drafts and deletion](#drafts-and-deletion)), and
`session/delete` closes and deletes at once.

The unload checks all this again under the session's gate (the one a discard holds,
[Drafts and deletion](#drafts-and-deletion) step 1), so a client that loads, resumes or prompts
the session before it keeps the session loaded, and one that comes while it is under way waits
for it and opens the session again. Each session has one timer: starting it again cancels the
wait before, so a session read over and over keeps a single wait.

## Management stop and start

`Gorynych.Service doctor [--json]` checks harness executables and versions without connecting
to the service or inspecting authentication. See [install.md](install.md#doctor).

`Gorynych.Service stop` disables adapters safely and `start` restores them. It is not
`shutdown`: shutdown cancels client turns, while a management stop never cancels or ends work. The
service does the safety part; the command only waits and reports.

- **The barrier first.** The service enters maintenance for the named adapters before it looks at
  their work, so a prompt, message, spawn, load or forwarded request that arrives in between is
  refused with `gorynych/stopped` (and `gorynych/stopping` while the stop drains). There is no
  check-then-act race in which new work starts after the check.
- **What counts as active work.** A running turn of the person's, another client's or the service's;
  a queued prompt (one waiting behind a turn); an agent's own turn; an approval or form waiting for
  an answer; a message, report, spawn, load, read or other registered operation; a steer in
  flight; and a turn adopted from a host. A stopped adapter's own work is never silently cancelled.
- **Wait or refuse.** Without `--wait` the service refuses at once if any of that is active and
  lists it. With `--wait` it waits up to `--timeout` (5 minutes when omitted; `30s`, `5m`, `1h`,
  or a bare number of minutes). At the timeout it calls the stop off, makes every adapter usable
  again and returns the blockers; nothing is left half-stopped.
- **What a successful stop does.** It unloads each idle session from its agent (a client that is
  only attached does not keep it loaded; its next use opens it again), skips durable drafts, and
  asks every host of the adapter to stop (`_gorynych/host_stop`). A draft that exists only in its
  current harness blocks the stop until its tab is closed, so it is not lost. An
  adapter that runs in the service's own process (`--hosts off`) is disposed and starts afresh at
  its next use. Harness processes that Gorynych did not start are never touched.
- **It stays stopped.** The stopped set is written to `maintenance.json` in the data folder before
  the answer. A service restart or an update keeps it; `session/list` still shows the overlay's
  sessions, but nothing starts an agent or a host for a stopped adapter. `start` clears it.
- **`stop --all`.** After the same drain it stops every adapter's hosts and exits the service. The
  marker says everything is stopped, so a bridge or the outside server that finds no pipe refuses
  to start the service: it says to run `start --all`. The command waits for the service process,
  for every owned host PID it reported, and for the harness/MCP descendants it saw under them
  before the stop, trusting a PID only together with its start time (a reused PID is not another
  process). It never kills anything; if something still runs after the timeout it exits with code
  2 and says so. A service that is already absent is just marked.
- **`stop --agent`.** The command also waits for the selected hosts and their observed harness
  descendants to exit before reporting success, so an acknowledged stop is not mistaken for an
  unlocked executable during a manual harness update. Other adapters keep running.
- **Concurrent lifecycle commands.** Restart and management stop reserve the same barrier and
  refuse to overlap. Creating a session or a child registers adapter work before it has a session
  ID; listing an adapter registers work too. These operations block a stop that would dispose it.
- **`start`.** `start --agent …` restores those adapters; starting one out of a stop-all keeps the
  rest explicitly stopped. `start --all` also clears the stopped-all marker, and starts the service
  when it is not running with the behavioural options it last ran with (`--hosts`, `--ahp`,
  `--claude-*`, `--unload-after`, `--no-channel`, `--no-peers`; kept in
  `service-options.json` in the data folder). Availability only: a host starts at the adapter's
  next use.
- **Exit codes.** 0 stopped/started, 1 no service or a request error, 2 the service or an owned
  host did not exit in time, 4 the stop was refused because active work would be interrupted.
- **`status`.** `status --tree` shows service → adapter host (or the in-process adapter) → harness
  → descendants; `status --json` prints the same as one object, plus live sessions with state,
  turns and blockers, versions/builds and `maintenance`. Each process row has its PID, executable
  path and start time, never a command line, environment or token. Gorynych's own processes are
  marked as owned; detected external harnesses are listed separately as informational and are never
  stopped. A renamed `*.old.exe` and a host whose PID was reused show as such. Without a service
  the report still names the data folder, the marker and external harnesses. `unknown` means the
  version or build could not be read; it is never guessed.

## Drafts and deletion

ACP clients may create sessions before the person types anything: Zed sends `session/new`
whenever a thread view opens and quits without `session/close`
([external-clients.md](external-clients.md)). A session made by `session/new` is a **draft**
until its first `session/prompt` or mailbox message. Ending a draft is committed to SQLite before anything reaches the agent. If
that write fails the prompt is refused, because a draft left in the file is swept at the next
start.

A draft is discarded when

- `session/close` arrives for it and no other client has it open, or
- the last client attached to it disconnects (in the background, so the disconnect is not
  held up). A client on the resumable link (`gorynych/link` in its `initialize` `_meta`) may
  come back for it, so its draft waits two minutes first, and one a client has again by then
  stays; or
- the service starts and finds it marked in the overlay from an earlier run. The sweep waits
  two minutes too, so the bridges that come back after a restart resume their drafts first.

A native delete cannot be undone, so a discard keeps the session whenever it is unsure:

1. Every session has a gate. Load, resume, prompt, opinions and forwarded requests register
   under it; a discard holds it throughout and goes ahead only if no client is attached and no
   operation is registered. A client that comes back meanwhile waits for the outcome, and then
   finds the session gone or kept. Closing the last client during a prompt cancels that prompt;
   if the first discard found it still registered, the operation's end tries the discard again.
   This retry belongs only to the explicit close: a dropped resumable link keeps the grace above.
   It carries the close's generation and checks it under the gate; an attach since then invalidates it.
   The last-client detach and that generation's registration are atomic under the clients' gate.
2. An ordinary draft is kept and its draft mark cleared if the journal contains
   part of a turn (a message, a thought, a tool call, a plan) or the session overlay
   remembers such a turn after cache loss. Interrupted pending spawns stay hidden. Updates of a command advertised in `gorynych/localCommands`
   and marked `gorynych/localCommand` are the exception: they are local output, not native
   history, so a draft with nothing else is still discarded.
3. An agent that can delete must list the session without a title. Kimi titles a session from
   its first prompt and lists an empty one with `title: null` (Kimi Code 2.4.1). A titled
   session is kept; one the agent does not list is hidden with a tombstone, not deleted. An
   adapter whose agent keeps nothing durable before the first prompt says so
   (`gorynych/draftsNotDurable`: Codex), and its draft is closed and dropped without a delete.
4. Only then is the session closed in its agent and deleted there. An agent that cannot
   delete (Claude) has nothing native to delete: the Claude adapter records a session at its
   first prompt. The record and the journal go.

A discard that fails leaves the mark, and the next start tries again.

`session/delete` from a client closes the session in its agent if it is open (stopping its
turn) and deletes it there when the agent can. A session the agent no longer has counts as
deleted: ACP's not-found (`-32002`), or any error while the agent no longer lists it (Kimi
2.4.1 answers `-32602 Unknown sessionId`). An agent that cannot delete (Claude: the service
never touches `~/.claude`) keeps the session, and so does one that cannot be reached; the
overlay then keeps a tombstone (`deleted`), and the session disappears from `session/list`,
`_gorynych/peers`, `session/load` and `session/prompt` even though the agent still lists it.
ACP allows such a soft delete.

Nothing that arrives after a delete brings the session back: late updates from the agent are
dropped, a prompt queued behind the deleted session's turn fails with not found, and late
writes to the overlay are ignored.

## Journal

Every `session/update` an adapter sends but its list of commands (session state, see
[Standard methods](#standard-methods)), every prompt a client sends, and every accepted steer a
client sent, is appended to `journal/<session>.<hash>.jsonl` as a [versioned record](acp-v2.md#journal-records).
The reader accepts unmarked legacy updates alongside new records and projects them
for each client. The private storage marker stays off the wire. Install the reader
from #232 before enabling v2 writes and keep it as the oldest rollback target. A steered message is a `user_message_chunk` with `_meta["gorynych/steered"]: true` and
the client's `gorynych/promptId` when it gave one; it is not a turn's prompt and does not enter
`gorynych/prompts` or get a turn-end marker of its own. A journal written before the list was kept apart has one for every time the session was
opened; read back, it keeps the last one only, and is rewritten so once. Past the limit (default 5000 entries) the journal merges consecutive text chunks of one
message (the same `messageId`; chunks without one, from journals written before the service
named every message, are never merged) and then drops the oldest entries down to three
quarters of the limit. A rewrite also collapses superseded tool-call snapshots: ACP replaces
`content` and `rawOutput` whole, so in an older `tool_call` or `tool_call_update` of one
`toolCallId` that sets a field a newer update sets again, the service drops that field and keeps
the row, its position and its other metadata; the newest occurrence of each field stays. Tool-call
IDs are scoped to the routed session, and a `tool_call` starts a new call even when it reuses an
earlier ID. A client replaying the journal ends with the same final tool-call state. Once it has
dropped any, or a catch-up could not keep all that the agent's own history gained
([History made outside Gorynych](#history-made-outside-gorynych)), a marker file next to it
(`<journal>.trimmed`) says so, for `_gorynych/read`'s `trimmed`. A line torn by a crash is
dropped when the journal is read back.

Each journal also has a 32 MiB media byte target and a 128 MiB total byte limit. A rewrite
runs in this order: merge text chunks and collapse tool-call snapshots, evict media, trim by
entry count, then trim by total bytes. Media eviction replaces the oldest image and audio
content blocks with ACP text placeholders saying what was removed and its size, until the media
target fits; the newest media is kept as long as it fits. Eviction changes only the journal
copy, so clients attached live and the agent still receive the original media. Replay reads the
placeholders the journal holds. When the total byte limit is exceeded after media eviction, the
oldest entries are dropped until it fits or only the newest entry remains (which may itself
exceed the limit). Both limits apply to the current journal, not retained `.before` history
files, and the existing entry-count limit still applies independently. A failed append of a
live agent update is logged and the update still reaches attached clients without a position;
durable prompt inserts, prompt-end marks and recovery records still fail their operation.

The journal reader also understands an internal terminal delta form, scoped by routed session,
tool call and terminal. A full snapshot starts each retained sequence; subsequent verified prefix
extensions may be stored as deltas. Replacement snapshots and unrecognized forms remain whole.
Trimming rebases the first retained snapshot before writing. Replay reconstructs the original
snapshots before projecting them to clients, including resumes after a position. A fresh terminal
replay starts with the first retained full snapshot even when its original live projection was a
suffix. Terminal delta writing is enabled by default. Compaction also runs on append when
the journal exceeds 32 MiB and serialized candidate terminal rows have accumulated 32 MiB
since the last attempt, including JSON escaping. Existing journals are checked on append.
For rollback, use a build with the terminal delta reader (PR #209 or later). When its writer
is disabled, that build preserves existing compact rows and rebases them if trimming removes
their original base.

Slow `SessionFeed` gate acquisitions and holds are logged with the session ID and operation once
either reaches one second; interrupted slow waits are logged separately. The log contains timing
and routing information, not update payloads. These diagnostics do not change gate timeouts.

Every entry has its **position**, `_meta["gorynych/position"]`, a number written as a string that
grows with each entry appended and is never given twice; clients get it on every update, live
and on `session/load` ([The resumable link](#the-resumable-link)). An import that replaces the
journal gives its entries new positions past the old ones. Compaction never merges the newest
quarter of the limit (at most 256 entries), so a client resuming after one of them finds it
there; a merged message stands at the position of its last part, so a client further behind may
get a merged message again in full. An import that replaces the journal
([History made outside Gorynych](#history-made-outside-gorynych)) sends its clients the new
journal whole, behind its notice; a client that resumes after a position from before it gets
the same, so a link that was away during the import shows that history again too. A journal written before
there were positions gets them when it is read back, once. `_gorynych/read` leaves them out.

## The resumable link

**ACP v2 prompt recovery.** The bridge offers `gorynych/link` on initialize.
It consumes the private `gorynych/promptReceipt` flag before returning the
capabilities to its client. Following a broken pipe it resumes the session
from the start. If both services offered the flag and the original write was
less than two minutes ago, it can send `_gorynych/prompt_receipt` with the
session ID and the original key. A second break can repeat the lookup.
The request has no prompt blocks. It neither reserves a key nor refreshes
the receipt or launches work.

A confirmed service insertion (`Handed`, including the old positive handoff
bit, or `Cancelled` after insertion) within the 24-hour receipt window
returns the original ID. This says nothing about model execution. An absent,
pending or stale receipt gives an empty result. Missing proof, a failed lookup
or an incompatible service leaves the client with an uncertain outcome.
These rules include failures during a write and while flushing queued input.
Only unsent prompts or explicit restart refusals before admission are safe
to send automatically. A fresh client request with the same key still follows
[ACP v2 prompt semantics](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle).
Older bridge binaries may resubmit after a broken pipe. Update the bridge
as well as the service to get this protection.

**ACP v1.** A client keeps its sessions through a dropped connection or a restart of the service when both
ends speak the resumable link, version 1 (`gorynych/link` in the service's
`agentCapabilities._meta`). The stdio bridge does, for Zed and any other plain client (below).
Neither ACP nor MCP redelivers what was sent while a connection was down
([design.md](design.md#updating-without-losing-work)), so the link uses what ACP has: a
`session/resume` for each open session, with a cursor shaped like the `replayFrom` of ACP v2's
draft.

**What the service gives.**

- **Positions.** Every update the service journals carries its position ([Journal](#journal)).
  A client keeps the last one it got for each session.
- **Resume after a position.** A `session/resume` with
  `_meta["gorynych/replayFrom"]: {"type": "gorynych/after", "mark": "<position>"}` sends, before
  its answer, what the journal has after that position, then the current list of commands, then
  attaches the client, so nothing in between is lost or sent twice. `{"type": "start"}` sends
  the whole journal. A mark the service never gave, or another type, is refused with `-32602`.
  After a position that compaction has since dropped, what is left after it is sent.
- **The link's state**, in the `_meta` of every `session/load` and `session/resume` answer:
  `gorynych/position`, where the client is now; `gorynych/turn`, `running` while a turn runs or
  a client's prompt waits for one, else `idle`; and `gorynych/prompts`, the IDs of the session's
  prompts still in progress.
- **The end of a prompt.** A client on the link gives each prompt an ID,
  `_meta["gorynych/promptId"]`, which also goes on the prompt's `user_message_chunk`. When the
  turn of such a prompt ends, the service journals and sends a mark before the answer: a
  `session_info_update` whose `_meta` has `gorynych/agentTurn: "ended"`, the prompt's ID, and
  `gorynych/stopReason`, or `gorynych/error` `{code, message}` for a prompt that failed. A turn
  cut off with its agent (the service stopped, the agent crashed) ends `cancelled`. The mark is
  written whether or not the client still seems there, since a connection may be gone before the
  service notices. A client whose answer is lost so finds out how its prompt ended: from the mark
  it got before the connection went, or from the replay or live when it comes back.
- **A steer whose answer was lost.** A `_session/steering` request that was on its way when the
  connection went stays open, correlated by its `gorynych/promptId`. On the resume, a journaled
  `user_message_chunk` with `gorynych/steered: true` and that ID answers `injected` (or the legacy
  fallback's prompt answers `startedNewTurn`). If the replay does not show it, the link answers
  uncertainty and **does not send it again**: absence from a bounded journal proves nothing. An
  accepted steer is never re-sent because its answer was lost.
- **The service's own turns are marked too.** A message, a report and a spawned
  session's first prompt delivered as a turn carry a prompt ID of the service's own,
  `service-<messageId>`, on their `user_message_chunk` and their `session/prompt`, and their end is
  marked with it as a client's prompt's is (also by the next service, from the host's
  `_gorynych/turn_ended`, when one ends while no service runs; one whose prompt went on in a host
  when this service exited for a restart is marked only so, never `cancelled` here). A client's
  prompt without an ID (a client not on the link) gets one of the service's own, `prompt-<uuid>`,
  on its `user_message_chunk`, the prompt the agent gets and the mark of its end; a client on the
  link drops the marks of prompts it did not send. A client that shows turns (the AHP face) so
  sees the end of each turn it saw begin.
- **Questions asked again.** An approval or a form waiting for a client goes to eligible clients
  as they attach ([Standard methods](#standard-methods)), so a client that resumes the session is
  asked again, under a new request ID.

**Restart.** `_gorynych/restart {wait?, timeoutSeconds?, force?}`, which the `restart` command
sends. An update must not break a turn, so a restart that turns outlast is called off, unless it
is forced:

1. No new turn starts from then on. `session/prompt`, `_gorynych/send_message` and `_gorynych/spawn`
   are refused with `-32603` and `data: {"gorynych/restarting": true, "gorynych/restart": <n>}`,
   the number of the restart in this run: not carried out, so they may go again. A client's
   prompt already on its way is refused too, when it gets to its turn: one that waited for the
   turn before it, or for its session to open, starts no turn that the exit could cut off.
   Everything else is served.
2. Every client gets `_gorynych/restarting {restart: <n>}`, and so does a client that connects
   later.
3. The service waits for the running turns: a client's, a service turn, one of the agent's own,
   and a prompt on its way to one. It waits five minutes at most; `--timeout <minutes>` sets
   another limit, and `--no-wait` (`wait: false`) is a limit of 0.
4. When none is left, it answers `{restarted: true, processId, waitedSeconds, cancelledTurns: 0}`
   and exits. The journals are written as each update comes; the overlay is written at the exit.
5. When some are left, the restart is **called off**: new turns start again, every client gets
   `_gorynych/restart_aborted {restart: <n>}`, and the answer is `{restarted: false, processId,
   waitedSeconds, running: [{sessionId, agent, title}]}`. The command lists them and exits with
   4. The service runs on as before, and a later restart drains afresh. So `--no-wait` alone
   restarts only a service with nothing running.
6. With `--force` (`force: true`) it cancels what still runs instead (`session/cancel` to the
   agent), gives it 5 seconds to end, answers `{restarted: true, …, cancelledTurns}`, and exits.
   A cancel that fails is logged and keeps nothing back. `--no-wait --force` restarts at once.

A drain that fails on its way ends as one called off: the service is never left refusing turns.
A second restart while one drains waits for the same drain and gets its answer.

The next service is started by the next bridge that needs it, or by the logon task. An update
of a running install therefore goes so ([getting-started.md](getting-started.md#update)):
rename the running `Gorynych.Service.exe` aside (Windows allows a rename, not an overwrite),
copy the new one in its place, and run `Gorynych.Service.exe restart`. The bridges keep running
their old code until their client restarts them, and they start the executable at the path they
were started from, where the new one now is. A service without restart (an older version)
answers method not found, and the command asks it to exit instead.

**The bridge** (`acp`) keeps one connection for its client across all of this, through
`ResumableLink` in `Gorynych.Acp`:

- It passes every message through, in order, under IDs of its own toward each side, so the IDs
  of an earlier connection never meet those of the next one.
- It adds `gorynych/link: 1` to the client's `initialize` `_meta`. It resumes only a service
  that advertises the link: with an older one, a dropped connection ends the bridge, as before.
- It follows the sessions the client has open (`session/new`, `session/load` and
  `session/resume` open one; `session/close` and `session/delete` end it) and the last position
  of each.
- When the connection drops it connects again, after 0.2, 0.5 and 1 seconds and then every 2
  seconds, starting the service when its pipe is missing, as at its own start
  ([Endpoint](#endpoint)). It sends the client's `initialize` again, whose answer the client
  never sees, and resumes every open session after its position. What came meanwhile reaches the
  client once, and nothing it had already.
- The client's requests that were on their way: `session/list`, `session/close`,
  `session/delete`, `session/set_mode`, `session/set_config_option`, `session/set_model`,
  `authenticate`, `logout`, `_gorynych/status`, `_gorynych/read`, `_gorynych/peers` and
  `_gorynych/archive` go again. A `session/load` or `session/resume` goes again as a resume
  from where its replay had got to. A `session/prompt` stays open (below). Anything else
  (`session/new`, `_gorynych/send_message`, …) ends with an error that says it may or may not have
  been carried out.
- Only the service can refuse work for a restart. It strips `gorynych/restarting`
  and `gorynych/restart` from adapter and host error data, preserving other
  error details. An adapter error can follow an actual execution.
- A request refused with `-32603` and `gorynych/restarting` goes again as it is: to the next service, or at
  once to the same one if it has called that restart off (`_gorynych/restart_aborted` with the
  same number), whether its notice came before the refusal or after.
- What the client sends while there is no connection waits, in order. After
  `_gorynych/restarting` a new prompt waits, and so does what follows it in its session; anything
  else goes on to the draining service, which serves it (order matters only within a session),
  so a new thread opens and lists come during a drain. When the restart is called off, what
  waited goes to the same service. A `session/cancel` ends a prompt that waits to go out with
  `cancelled` there, and goes at once to the service for a running turn, or to the next service
  after the resume when there is no connection.
- A prompt that was on its way stays open. If the mark of its end came before the connection
  went, it is answered so at once. Otherwise, when its session is resumed, the link waits for the
  mark if `gorynych/prompts` lists its ID, and answers with its stop reason or error; it answers
  the same way when the mark came in the replay; otherwise the prompt runs nowhere (it went with
  the service before, or never reached it), and it ends `cancelled`. A `session/cancel` sent
  meanwhile goes to the service that runs it.
- A question the client still shows that the service asks again (the same method, session and
  tool call) is not shown twice: the link joins the two. The client's answer is kept until the
  turn's prompt is answered, so the service that asks again gets it, also an answer given while
  there was no connection, or one written to a connection on its way out. A question that has no
  turn left once its session is resumed is withdrawn from the client with `$/cancel_request`;
  whether Zed handles that for an agent's request is not confirmed.
- A session's position only moves on: a resume's answer read after a live update that followed
  it does not take the link back.
- The link keeps what its client was told last of each session's interactivity (the answers of its
  loads and resumes, and the `session_info_update`s that say it), and its resume after a
  reconnect says it in its `_meta` (`gorynych/interactivity`, with the reason and holder while
  read-only): the service then notices the client only of a change. When the answer says another
  value, the link gives its client the `session_info_update` it missed
  ([Read-only sessions](#read-only-sessions)).
- The link's own traffic stays with it: `_gorynych/restarting`, `_gorynych/restart_aborted`, the marks of prompts' ends, and
  the text of its client's own prompts where the client never had it live: in the replay of the
  link's own resume, and from a held prompt that runs only now. A `session/load` the client asks
  for shows its prompts, as any history.
- When no service is back within 60 seconds, it fails what waits with an error, says so on
  stderr, and exits with 1. A failure of the link itself ends it the same way.

**Not covered yet.** A draft opened before a restart resumes only where its agent can take it:
Kimi keeps its drafts, and the Claude adapter opens one afresh under its ID (`gorynych/draft`,
[adapter-contract.md](adapter-contract.md#3-new-sessions-the-list-and-discovery)); a Codex
thread never prompted fails at its first prompt after a restart. Without
[adapter hosts](#adapter-hosts) (`--hosts off`, the default on macOS), a restart
still stops the agents with their running turns, which is why it waits for them and is called off
when they outlast the wait.

## Adapter hosts

With hosts (`--hosts on`, the default on Windows and Linux), each adapter runs in a process of its own,
an *adapter host*, and a restart of the service leaves the hosts running with their agents
([design.md](design.md#updating-without-losing-work)). So a turn goes on through a restart, and
its answer arrives whole.

- **The process.** The host is the same executable:
  `Gorynych.Service host --adapter <name> --pipe <pipe> --data <dir> [adapter options]`. The
  service starts it, detached from its own process as `DetachedProcess` starts the service, with
  the service's adapter options (`--claude-*`, `--no-channel`, `--no-peers`), on the first use of
  the adapter. One host runs per adapter and pipe, by a named mutex
  (`Gorynych.Host.<pipe>.<adapter>`, current user, all logon sessions). It logs to
  `logs/host-<adapter>-<date>.log`.
- **In the logon task's job.** A service the logon task started runs in Task Scheduler's job
  object, which lets no process break away, so its hosts stay in that job (the service logs it).
  That job does not kill its processes when it closes: when the service exits for a restart, the
  task goes from Running to Ready, the hosts run on and connect to the next service, and the next
  `schtasks /Run` (a bridge's) starts that service as usual. Ending the task by hand (End in Task
  Scheduler, `schtasks /End`) stops the service alone: its hosts, those it started in that job
  too, wait for the next one (probed on Windows 11 on 11 November 2026, a test task on a pipe of
  its own). Only a job that kills its processes on close (a client's, when the bridge could not
  break away) stops the hosts with the service: then the log warns.
- **What moves into it.** Everything that lives with an agent: the adapter, its agents, and the
  adapter's listeners (the Claude TUI's http hooks and channel, a headless Claude's reply route,
  Codex's lock watcher). The agents' `gorynych` MCP servers are the agents' children, so they live
  in the host's tree too; the outside server's ancestry walk takes the host for the service, as it
  is the same executable ([Hiding from sessions inside Gorynych](#hiding-from-sessions-inside-gorynych)).
- **What stays in the conductor:** the journals, the catalog and overlay, the routing, the
  approval policy, the clients and the requests of the peers servers.

Between the conductor and a host is ACP: the host is the agent's end, the conductor the
client's, and the host passes the lines through in order, under IDs of its own toward the agent.
The rest is on the **host pipe**, `<pipe>.hosts`, made like the service's
([Endpoint](#endpoint)).

**Handshake.**

1. The host connects and sends `_gorynych/host_hello {token, hostId, adapter, link, pid, version}`
   first. `token` is the content of `host.token` in the data folder, which the service writes
   (32 random bytes), and the conductor compares it in constant time. `hostId` is new in every run
   of a host. The conductor closes a connection that sends no hello within 10 seconds, or one whose
   fields are not strings where they should be. It refuses a wrong token, an adapter it does not
   have, no `hostId`, or a link version it does not take, and so does a service without hosts: it
   stops such a host (`_gorynych/host_stop`) and closes the connection, so that the host does not
   try again until it is an orphan, holding the adapter's mutex meanwhile.
   - **Who can pass for a host.** Only the user can read the token file, whatever the data folder
     lets others do: on Windows its DACL allows the user alone and inherits nothing from the
     folder, and elsewhere it is created with mode 0600. The service gives a token file an
     earlier version wrote these rights at its start. So another user, or another account the
     folder is open to (a sandbox's), cannot connect as a host. A process of the same user can
     read the token, as it can the user's other files, and so pass for a host.
2. The conductor sends `initialize` as to any adapter. The first conductor's goes to the agent;
   for a later one the host answers from the agent's first answer, with
   `_meta["gorynych/host"] = {hostId, link, reattached: true}`, so the agent is initialized once.
3. A host that comes back (`reattached`) is asked `_gorynych/host_state`: the sessions open in
   its agent, the prompts running there (with the host's number for each, `turn`, and the client's
   `gorynych/promptId`), the sessions with retained frames (`buffered`), how many of the
   agent's questions are open, and its last number. A host may also report checks for
   unloaded sessions after full eviction (below). Neither list reopens a session.
   `sessionStates` maps open session IDs
   to the configuration last reported by the agent (`configOptions`, `modes`, `models`), including
   successful setting responses and configuration notifications. A missing field counts as empty.
4. The conductor **takes the running turns back**: each holds its session as a turn of its own
   would, so a new prompt waits for it, a client that resumes the session is told it is running
   (`gorynych/turn`, its ID in `gorynych/prompts`), and its end is marked when the host reports it.
5. `_gorynych/host_replay {after: {"<sessionId>": n}}` gives the host each session's **cursor**
   from the journal and overlay (see **Numbers** below). A pending report may force a replay
   from zero. The host sends what it kept after each cursor, then a
   `_gorynych/host_state {sessionStates}` notification with the current
   configuration, then the agent's open questions again under new IDs, and answers
   `{replayed, trimmed}`. From then on it sends everything to this conductor. The host retains
   up to 16384 notifications within a 32 MB budget. `trimmed` lists sessions whose last eviction
   is newer than the supplied cursor. A missing cursor counts as zero. Reconnecting cannot
   clear an existing gap marker.

**Idle unload and complete eviction.** After a successful close a session can disappear
from both `sessions` and `buffered` even though its host still knows the last evicted
sequence. Omitting its cursor would mark a gap on every restart. A receipt alone cannot
show that the file survived the restart.

A supporting host advertises `unloadDigest: true` in the private `_meta["gorynych/host"]`
of its initialize result. At idle unload the conductor can add `{through, sha256}` under
that key on `session/close`. The host strips the key before forwarding. `through` is the
last sequence taken for this session on that host. `sha256` is the uppercase hex SHA-256
of one byte (1 for ordinary prefix retention, otherwise 0) followed by the primary
journal as rendered from the loaded rows, including the UTF-8 preamble and final LF.
The host keeps the pair in memory only after success and forgets it on reopen or delete.

If the entire buffer for the session has since been evicted through exactly that number,
`_gorynych/host_state` reports the pair under `_meta["gorynych/host"].unloaded[sessionId]`.
The conductor supplies that cursor only with a matching host receipt and matching
primary bytes and retention state under the journal lease. Pending report recovery
still takes priority. A missing check, a changed or inaccessible file, or either
older peer leaves the ordinary gap decision in place. The host checks for further
eviction when replay starts. The comparison covers the handoff of this local file.
It cannot establish native completeness, recover a damaged journal or protect
against modifications after the check.

The configuration snapshot is sent under the host's send gate, after replay and before live
notifications can follow it. The conductor restores it before the replay response completes
and the host becomes available to clients. It is not conversation history and is not journaled.
Thus old replayed option or mode notifications cannot overwrite newer setting responses,
even when the notification buffer has dropped those updates. A closed or deleted session is
removed from the host's configuration cache. Older hosts omit this snapshot; their settings
become available when the adapter next opens the session or reports its options.

Then requests for the adapter go to the host, and the conductor serves it as it served the
adapter in its own process. Until then nothing sees the host: a client that resumes one of its
sessions meanwhile waits for it, by the host the overlay names for the session (`hostOf`), which
stays named until the host is taken.

A question of an agent's counts from the moment the conductor reads it off the connection, before
it is handled, and until its answer is written back: the questions a host asks again come before the
answer to its replay, so they count before any of its sessions can move, and one that went with its
host counts no more.

**Numbers.** The host numbers what its agent sends for a session, each `session/update` and each
`_gorynych/turn_ended`, with `gorynych/hostSeq` `"<hostId>/<n>"`: in the update's own `_meta`, and
in the params' `_meta` of a `_gorynych/turn_ended`. The journal keeps it with the update (a
merged chunk keeps the newest within one host stream, never across hosts), and the conductor takes each number once: what comes at or before
the session's cursor is dropped. Some updates it takes without journaling them with their number:
the agent's own history that a catch-up collects, a repeated title, the list of commands. So at
exit the service also keeps, in the overlay, the newest number it took for each session and host
(`hostSeen` for the latest host, `otherHostSeen` for earlier ones that may still replay buffered
updates after a move). Each host uses the newer of its journal and overlay positions.
Clients never see the host numbers. Replay across a clean restart assumes that the journal
and overlay stayed together. A receipt can outlive a [lost or rolled-back journal](host-journal-loss.md)
and suppress retransmission even when the host still holds the updates. An old client position
can also name a different boundary in a rebuilt file. After a crash of the service, which keeps
nothing at exit, a catch-up's updates may come once more.
An [isolated checkpoint experiment](host-journal-loss.md#checking-a-clean-handoff-in-isolation)
checks the primary file against the saved handoff and retires old positions on a verified
rebuild. A separate [direct history experiment](native-history-open.md) opens a fresh ACP v2
replay from the start without using or replacing the old file. It accepts no prior local
position. Its [subscription extension](native-session-integration.md) shares one native
replay and a live tail. A further test option accepts tools, terminals, compactions
and child sessions with explicit replay boundaries on the same connection.
Separate options allow adapter-confirmed unkeyed text on the new opening
or on one selected existing root. The host advertises `guardPrompt` inside
`_meta["gorynych/nativeRead"]` on a private page. The conductor returns the
root, connection and position under that key for the host to check at the
upstream write gate. The cursor stays private to this exchange. For one
newly created opening a further [test option](native-session-keys.md)
forwards the client's key unchanged. The host binds that creation to the
conductor connection and issues a single-use permission per attempt through
`_gorynych/host_state`. The response carries the adapter's message ID and
generates no host turn end. Reconnecting to the same host grants no new
permission. The default service retains its own receipts and still assumes
both stores stayed together.

In the opt-in [native sessions mode](native-sessions.md), the bridge selects
one local ACP v2 provider. The service forwards one catalog page per call,
including the exact continuation cursor. It reports an explicit
`_meta["gorynych/archived"]` value and honors the existing archive and
sessions-changed extensions. The status response includes
`_meta["gorynych/nativeSessions"]` with archive availability, peer service
state and counts of openings, queued, in-flight, held, uncertain and
rejected work. These are diagnostic fields. The host checks a fresh
position before closing a session for maintenance.

**The end of a turn.** Before it answers a `session/prompt`, the host reports how it ended:
`_gorynych/turn_ended {sessionId, turn, promptId?, result | error}`, numbered. The conductor marks
the end of the turn from it, with its number ([The resumable link](#the-resumable-link)), and the
answer that follows marks nothing again. A conductor that goes before it read the answer (a
restart, a crash) leaves the end to the next one, which finds the report after its cursor. So a
turn that ends while no conductor is there is marked once, by the next one, and a client on the
link gets its prompt's answer from the mark.

**The insertion of a plain v2 prompt.** The conductor selects a live route
that negotiated v2 and advertises `gorynych/promptAcceptance`. It rechecks
that route before sending the request and accepting the result. The host
projection strips the local attempt ID and the private flag before forwarding
the prompt. Only a response for that RPC with a nonempty `messageId`
produces the numbered `user_message_chunk`. The update's private prompt ID
correlates the local turn. The message ID comes directly from the adapter.
The private projection rejects a simultaneous `idempotencyKey` before
dispatch. An adapter may answer a retry with a retained ID without
starting a turn. In that case the retry body cannot be published as a
new message and there may be no new terminal state to wait for.

Updates can precede the response. The projection holds up to 512 early
updates and 1 MiB per pending prompt across the root and its children.
A complete early single text block for the returned ID takes precedence
over the submitted text. Otherwise the live view uses the submitted block.
The adapter's retained content is authoritative on native reopen. The
foreground tracker and permission requests continue while the response
is pending. Overflow marks the cache incomplete and reports a terminal
error to the live reader. An idle with no evidence tying the completed
work to the response cannot be credited to that prompt.

During a restart the returning host can replay the numbered acceptance
to a new conductor without a waiting caller. The mark at the end of the
turn reports its outcome separately. Failure to write the local history
after acceptance leaves the ID valid. A full v2 replay refuses a known
hole before sending any frames. Normal bounded retention keeps its
existing semantics. A full history replacement or deletion clears the
hole marker. Failure to persist the marker protects only the current
process. An ACK alone does not guarantee durable native history.

**The acceptance of a steer.** A `_session/steering` result the agent accepted (`injected`, or a
contract-violating `startedNewTurn` despite the opt-in) is kept before its answer: the host writes
`_gorynych/steer_accepted {sessionId, messageId, promptId?, origin, prompt, outcome}`, numbered
like an update, into the same bounded replay buffer, and only then answers. The conductor that
reads it journals the content once, under the service's `messageId` and `gorynych/steered: true`,
before the end marker of the turn it joined; a record and a response for the same acceptance are
deduplicated by that ID. A conductor that goes between native acceptance and journaling leaves the
record after its cursor, so the next conductor journals it from the replay. If the buffer let it
go, or the host died after native acceptance, the outcome can still be unknown: this is internal
recovery, not an exactly-once guarantee across a host/agent crash, and the client's request is not
automatically retried.

If a terminal prompt response or an agent-owned turn-end update arrives while earlier steers
are unresolved, the host defers that terminal record until their outcomes arrive. Only then is
it numbered, after the acceptances. This ordering belongs to the host's replay stream as well
as the live conductor; otherwise a restart could replay an end before its accepted input.
The deferred terminal buffer is bounded by the host's configured entry/byte limits. It does not
block the adapter read loop, which must still receive steering answers.

**Questions.** The agent's requests (approvals, forms) reach the conductor under IDs of the
host's connection. One still open when the conductor goes is asked of the next one again, and a
client's link joins it to the one its client shows ([The resumable link](#the-resumable-link)).
A conductor that exits for a restart withdraws nothing from its clients. `$/cancel_request`
is mapped both ways.

**Restart with hosts.** `_gorynych/restart` waits for no turn:

1. As without hosts, no new turn starts, and every client gets `_gorynych/restarting`.
2. A prompt waiting for the turn before it is refused with `gorynych/restarting`, and goes whole
   to the next service, where it waits for the turn taken back. The service waits only for the
   prompts on their way to their agent, 10 seconds at most.
3. It answers `{restarted: true, processId, waitedSeconds, cancelledTurns: 0, turnsInHosts}` and
   exits, and leaves its hosts running. A prompt that goes on in its host gets no answer from this
   service: its client takes the exit for a lost connection, and the bridge resumes. A host in the
   middle of its handshake as the service exits ends it first (5 seconds at most), and is let go
   with the others; one that connects then, or takes longer, is not taken. So each goes on to the
   next service, and none stays connected to one that is gone.
4. The next service takes the hosts back as they connect, after 0.2 and 0.5 seconds and then every
   second.

`--timeout`, the call-off and `--force` are for a service without hosts. `shutdown` stops the
hosts with the service (`_gorynych/host_stop`), and so their agents, and a host that connects as
it exits too.

**What a restart still cuts**, because it lives in the conductor:

- a `spawn_session` waiting for the person's approval: the agent is told it may or may not have
  started;
- a child's report for a turn taken back: it carries the final text that came after the restart;
- the idle timers of the sessions, which start afresh;
- a client's request on its way other than a prompt, as [The resumable link](#the-resumable-link)
  says; a steer whose host accepted it is journaled by the next service from the host's record,
  and one with no record is resolved from the correlated replay or reported with uncertainty,
  never resent.

**The peers server** waits for a restarting service. Durable mailbox requests use stable request IDs for recovery; see [messaging.md](messaging.md).

**A host with no conductor** (an orphan: the service crashed, or was uninstalled, or the next one
does not start) keeps trying to connect. With nothing running (no prompt, no open question,
no agent-initiated foreground work, and no retained background hold) it exits after 2 minutes, with code
2, and only after 60 seconds of quiet since its last work or agent output. With a turn or
background work running it waits up to 10 minutes; at 10 minutes it cancels what still runs (`session/cancel`), gives it 10
seconds, and exits. What its agent did meanwhile reaches no journal; it is in the agent's own
history, where the [native catch-up](#history-made-outside-gorynych) finds it. The next service
ends its turns cancelled, as a dead host's.

**A host that dies** (a crash, a kill): its connection closes, so its prompts in flight end
`cancelled`, and so do the turns the conductor took back from it, with their marks; the next
request starts a new host. So does a host that goes in the middle of its handshake, with the
turns it brought back; but not one whose handshake the service's own exit cut off, which lives on
with its turns for the next service. A host whose link broke while it lived is stopped when it
comes back (`_gorynych/host_stop`): its turns were ended already, or are as soon as the conductor
reads the end of that link, since a host has one connection at a time. A host that dies while no
service runs takes the ends of its turns with it: so a service keeps in the overlay, at its exit,
the prompts that reached its hosts and have no end in the journal, with those it was left and
could not settle (`hostPrompts`), and the next one, once the adapter's host is taken, ends
cancelled each of them that host does not run and whose end is not in the journal.

**One end per prompt.** A prompt's end is marked once, whatever reports it: its answer, its host's
`_gorynych/turn_ended`, a host taken for gone. A report that comes after the mark marks nothing.

**A host that cannot be had.** A request waits up to 30 seconds for the adapter's host to
connect. One that ran and runs no more before it connected fails the request at once. Either way
the requests of the next 10 seconds fail at once with the same words, rather than each wait, and
the while doubles with each failure up to 5 minutes; a host that connects ends it. A host that runs
but never connects (it hangs) keeps the adapter's mutex, so no other is started until its
process is stopped or it exits as an orphan; the error says so.

**Limits.** A host keeps the latest 16384 session notifications, 32 MB at most, for the next
conductor, and up to 1000 of the agent's questions; one more question is refused to the agent
with an error. A conductor that connects while an earlier one's `initialize` is on its way waits
60 seconds for the agent's answer, then gets an error.

**The host pipe.** A service with hosts that cannot open `<pipe>.hosts` says so in its log and on
stderr and exits with 1, rather than leave every request waiting for a host that cannot connect.

**Options.** A host runs with the adapter options of the service that started it
(`--claude-*`, `--no-channel`, `--no-peers`) until it exits. They are part of its generation: a
service restarted with other options takes its hosts for stale, and their sessions move to hosts
with the new options as an update's do ([Updating adapters](#updating-adapters)).

**Versions.** The host link has a version of its own, `link` in the hello and in
`gorynych/host`. There is only version 1 yet, and a conductor takes 1 to 1. From the next version
of the link on, a conductor keeps taking at least the one before, so the hosts a previous version
left running come back to it; until then a host of another Gorynych version comes back as long as
it speaks link 1. The executable's version is in the hello (`version`).

**Granularity.** Codex, Kimi and DSH run one host for the adapter (per generation, while an update
is under way). Claude, which runs a process per session, runs each open session in a host of its
own, and one more host for what no session has open (the list, deleting a session that is not
open); a session's host starts as the session opens and stops as it closes (idle unload, delete).
Numbers and cursors are per host.

On Unix, service and host locks persist inside the protected data folder. See [Endpoint](#endpoint) for the socket probe and its race limit.

**Platforms.** Hosts build everywhere, and are on by default on Windows and Linux. On Linux they
were tried on 11 November 2026 in WSL (Ubuntu 24.04) with real host processes and a stand-in Kimi
whose turn is slow, as no agent is installed there: a restart in the middle of the turn left the
host running, the turn's answer arrived whole and once through the bridge, and the next prompts ran
on the next services. A host is the service's child there, and outlives it, as a process does on
Linux; a systemd unit (planned) will need `KillMode=process`, or its restart would stop the hosts
with the service. On macOS they are off by default, as nobody could try them there; `--hosts on`
turns them on.

## Updating adapters

An update renames the running executable aside, copies the new one in its place and runs
`restart` ([getting-started.md](getting-started.md#update)). With hosts, the new service takes back
the hosts of the old one, and moves their sessions over to hosts of the new build one session at a
time, as each goes idle; nothing waits for the whole machine, no turn breaks, and a client sees at
most a pause while a session opens in its new host
([design.md](design.md#updating-without-losing-work)).

**Generations.** What a host runs is its *generation*: its build and its adapter's options.

- `build`: the version and the start of the SHA-256 of what the process runs, read at its start,
  before an update can rename its executable aside: the Native AOT executable, or with the runtime
  the executable and every Gorynych assembly next to it. Two builds of the same version differ.
- `options`: the service options of its adapter (Claude: `--claude-model`, `--claude-transport`,
  `--claude-channels`, `--no-channel`; DSH: `--no-peers`; each upstream ACP adapter:
  its executable override and its own ACP v2 selection). Claude, Codex and Claude ACP in v2 also
  receive `--no-peer-turn-replies` when peer turn replies are disabled.
- The hello carries both, and `slot`: which host of its adapter it is. The adapter-wide host of a
  generation has as slot a short fingerprint of the generation (12 hex digits of a SHA-256 of
  both); a Claude session's host has that fingerprint, a dot and a random part. Each host holds a
  mutex for its slot (`Gorynych.Host.<pipe>.<adapter>.<slot>`), so no two hosts of one slot run.
- The conductor knows the generation it would start now, for each adapter. A host of that one is
  *current*; any other is *stale*, and so is a host that says no generation (of an earlier version,
  with the empty slot and the mutex `Gorynych.Host.<pipe>.<adapter>`).

**Where a session goes.** The conductor knows which host each session is open in, and sends the
session's requests there. A new session, and one that opens, go to a host of the current
generation: the adapter-wide one, or for Claude a new host of the session's own. A stale host takes
no new session and takes new turns only in the cases below.

**Moving a session.** A session open in a stale host moves when it is idle there: no turn runs or
waits in it, and its agent asks nothing in it (an approval, a form; a question counts from the
moment the conductor reads it until its answer is written back, so a move never overtakes it).
An open question without a running agent turn keeps the session there, but a new prompt runs in
that host instead of waiting for the answer. This preserves questions that outlive their turn.
Observed background work also keeps the session in its current host, including a
retained hold whose latest snapshot is unknown. This applies both to closing one
session and to stopping a whole host. New foreground prompts may still run in that
old host while background work prevents migration; `status` explains the hold.
Once background completion is confirmed, migration waits for at least 60 seconds of
uninterrupted quiet. A new turn, native activity, background work or agent output
restarts that interval. The same rule applies before stopping a stale host with sessions.

1. Under the session's gates, the conductor closes it in the stale host (`session/close`). Codex
   answers once its app-server let go of the thread (`thread/closed`), so its writer lock is free.
2. The session is then open nowhere. Its next use opens it in a host of the current generation as
   any session that is not loaded opens: `session/resume` with the catch-up after the journal's
   mark ([History made outside Gorynych](#history-made-outside-gorynych)), so the journal gets
   neither a double nor a gap.
3. A prompt, or anything else, that comes meanwhile waits for the session's gates, and then goes
   to the new host.

**A draft** (a session with no turn yet) moves as any idle session does: Kimi keeps a draft, DSH
writes one at once, and the Claude adapter opens one afresh under its ID (`gorynych/draft` on the
resume, also for a draft whose first prompt is on its way). Codex cannot: a thread with no turn
lives only in the app-server that made it (`gorynych/draftsNotDurable`). A Codex draft stays in its
stale host until its first turn has run there, then moves; or it goes when its client lets go of it
(the draft is dropped, [Drafts and deletion](#drafts-and-deletion)). Zed makes a draft whenever its
agent panel opens, so an open, empty Codex panel keeps its stale host, and `status` says so.

**A close that fails** (an error, or no answer within 30 seconds; Codex fails one whose app-server
did not unload the thread within 10 seconds) does not count as a move: the agent there may still
have the session open, and Codex's app-server its writer lock. The session opens in that host again
at its next use, and moves once a close succeeds; if that host exits meanwhile (it is stopped once it
has no other session), the session opens elsewhere only once its process has gone. In the new host,
Codex waits up to 10 seconds for an earlier Gorynych host of Codex to let go of a thread before it
refuses it as open elsewhere.

It moves:

- when a stale host connects, every idle session of it;
- when a session goes idle (its turn ends, its agent's question is answered, a use of it ends);
- when a prompt comes for it, before its turn starts: also a prompt that waited behind a turn,
  except when background work or an open question retains the old host. A prompt that finds the agent
  running a turn of its own waits for that turn to end; a question still open then keeps the session
  in the old host and the prompt runs there;
- and every 30 seconds, every idle session of a stale host, should a moment have been missed.

A stale host left with no session is stopped (`_gorynych/host_stop`) and exits. So is a Claude
session's host when its session closes. An adapter that could not close one session (none today)
has its stale host stopped as a whole once none of its sessions is busy: the host is marked
stopping, so nothing new goes to it; each session's gates are taken, without waiting (a busy one
calls the stop off until a later idle moment); the host is stopped, and its sessions are open
nowhere before the gates let go, so a prompt that came meanwhile opens its session in a host of the
current generation. Its drafts go with it as any draft moves.

**A stale host takes no new turn**, but for these: a Codex draft's first turn (above); a session
with an open question or retained background work; a session whose close failed there, until a close succeeds; and, for an adapter that cannot close one
session, a prompt that comes while another session of the host is busy.

**No drain.** A stale host empties once its sessions can move. Open questions and background work
can retain it beyond the turns it runs. A turn that never ends keeps its host, and the old
executable, until it is cancelled from the client; `restart` with hosts never cancels a turn.

**Across a restart.** At its exit the service keeps in the overlay the host each session is open in
(`hostOf`, `hostSlot`). The next one waits up to 30 seconds for that host to come back before it
opens the session anywhere else, and for a host of an earlier version that ran the whole adapter,
so a session is never open in two hosts. The host stays named until it is taken, past the settling
of its turns. One whose host does not run any more is opened afresh.

**Builds and their cost.** The service and each host read their build first thing at their start
(about 25 ms for the 27 MB Native AOT executable), before an update can rename the executable aside.
A host reads its own files rather than take the build from the service: a service on its way out of
an update starts the executable now in place, which is the new one. A file that cannot be read is
tried again a few times; one that still cannot makes the build one of that process's own, which no
other host or service has (logged), so sessions move rather than two builds look alike.

**Starting hosts that fail.** A host that cannot be had (it exits before it connects, or does not
connect in time) makes the requests for that kind of host fail at once for a while (10 seconds,
doubling up to 5 minutes): the host of that slot, and for Claude every session's host of that
generation. The adapter-wide host, and the hosts of another generation, start as before.

**Updates in a row.** Hosts of several earlier generations may run at once; each empties and exits
on its own, the same way.

**What the agent and the client see.** Nothing of the move but, at the session's next use, the
pause of its opening. A session open in a stale host is not shown as open in another app
(`gorynych/openElsewhere`), though the new host's agent sees the old one hold it.

**Several instances of an adapter.** During an update an adapter runs in two hosts or more at once,
and Claude always runs one per session, all on the same data folder: the adapter keeps its files
there safe for several processes ([adapter-contract.md](adapter-contract.md#1-building-and-starting-an-adapter)).

**Seeing it.** `_gorynych/status` lists each adapter's hosts with their generation, sessions and
running turns, and for a stale host what keeps each of its sessions there (`waiting`: session →
reason: a turn runs, the agent asks something, a draft its agent cannot open elsewhere, a close that
failed). `Gorynych.Service status` prints them, a line per waiting session, and whether anything
still waits; `restart` prints the hosts that keep running. The executable an update renamed aside
(`Gorynych.Service.*.old.exe`) is free once `status` says nothing waits.

## Overlay

`gorynych.db` holds the session overlay in SQLite, per session: the owning adapter, `cwd`, `title` and its source
(`agent` when the harness gave it, `prompt` for the provisional first-prompt title, `spawn`
for a name given to `spawn_session`), `autoTitleAttempted` once the service has asked an
adapter for a generated title, `createdAt`, `updatedAt`, `parentSessionId` and
`reportToParent` for a spawned session, and `draft`, `deleted` or `archived` when set. Native state wins:
a title or `updatedAt` from the harness replaces the overlay's, except a `spawn` name, which
no harness can store yet. The one-attempt flag is kept so a restart does not ask again, and
a title that never arrives leaves the provisional one.

The service imports the former `sessions.json` in one SQLite transaction and renames it
`sessions.json.migrated` after commit. A missing clean-shutdown marker or a surviving old host
holding a candidate slot prevents startup while the legacy overlay needs import. The service
consumes the marker after import and writes it only after the overlay is flushed on a clean
shutdown. New hosts read SQLite. [Storage](storage.md#per-domain-cutover) describes recovery.

Session updates write affected records and assignment receipts in transactions. A failed ordinary
write stays in memory for the next write; durable spawn changes commit before they are visible. A
commit with an unverifiable outcome blocks further session operations until restart, rather than
repeating a potentially committed claim. A
streaming activity stamp is coalesced to at most one write per second and does not wait for SQLite.
Flush persists pending changes. A removed session is not recreated by a late update, and an activity
stamp never creates a record. The list of commands is no activity and stamps nothing.

## Live session activity

The service reports aggregate running, waiting, and idle state through the optional
[ACP v1 session activity extension](session-activity.md), including work started by
other clients or the service and activity in sessions a client has not opened.

## Session attributes and UI groups

The service advertises `gorynych/sessionAttributes` and `gorynych/groups` in
`agentCapabilities._meta`. A `session/list` row carries the complete object in
`_meta["gorynych/attributes"]`, including `{}`. An attribute edit sends the same full
snapshot in `session_info_update._meta` to attached clients and `_gorynych/sessions_changed`
to clients listing the session. These changes do not update conversation activity time.

`_gorynych/session_attributes/get {sessionId}` returns `{attributes}`.
`_gorynych/session_attributes/patch {sessionId, patch}` returns `{attributes}` and applies
[RFC 7396 JSON Merge Patch](https://www.rfc-editor.org/rfc/rfc7396): the patch root is an
object, null removes a key, objects merge recursively, and scalars and arrays replace values.
`session/new` accepts the initial complete object in `_meta["gorynych/attributes"]`;
it is persisted before the answer and is not sent to the adapter. Attributes are service
metadata, survive archive and restart, and can be edited without loading a native session.

The service advertises `agentCapabilities._meta["gorynych/serviceGroups"] = true` on ACP v1
and `capabilities._meta["gorynych/serviceGroups"] = true` on ACP v2. Clients
opt in with `clientCapabilities._meta["gorynych/serviceGroups"] = true` on ACP v1, or
`capabilities._meta["gorynych/serviceGroups"] = true` on ACP v2. The opt-in is per connection. The following
contract applies to opted-in clients; the catalog belongs to the service identity and is
shared across agent scopes and projects. `_gorynych/groups/list {}` returns
`{groups: [{groupId, name, instanceId, order}]}` in ascending order. `instanceId` is an
immutable instance token; `groupId` is client-chosen and unique within this service.
`_gorynych/groups/set {groupId, name}` creates or renames, and returns `{group: {groupId, name}}`;
`_gorynych/groups/delete {groupId}` returns `{}`. A supplied `projectKey` is ignored.
`_gorynych/groups/move {groupId, direction}` moves one position `up` or `down` under the
service's catalog lock and returns `{}`. Moving at a boundary is a no-op; retries are not
idempotent and can move a group twice. A change sends `_gorynych/groups_changed {}` to
opted-in initialized clients. The optional attribute `gorynych/group` is `{groupId}` and
must reference an existing group.

Clients without the opt-in use the legacy `{projectKey, groupId}` form and a project-keyed
catalog view. Their list, set, delete and membership writes resolve through instance-bound
legacy aliases, never by the bare ID. A new legacy set creates an alias and a separate group
if the ID is already in use. Legacy clients receive `_gorynych/groups_changed {projectKey}`
for each affected alias project. Attributes are projected back to a deterministic
legacy alias where one exists; a service group with no legacy alias is omitted from the
legacy attribute view. A stale alias cannot attach to a deleted and recreated group.
An alias for a deleted legacy group is retained as a tombstone; a legacy `set` cannot
reuse that project/ID pair. Choose a new ID, or use the service-wide interface.

Removing a group atomically clears memberships from all sessions, including drafts and
archived sessions, without changing unrelated attributes. The catalog, aliases and attributes
are stored together in `gorynych.db`. On first startup, `.v2` takes precedence over the old
`ui-metadata.json`; a v1 source is converted using the existing collision and membership
rules. The source files become `*.migrated` backups after the import transaction. A failed
or invalid import stops startup without replacing the source. Downgrade after cutover is
unsupported; the migrated files are manual backups. Write failure leaves the prior in-memory
state and emits no change notice. Individual attribute objects are limited to 64 KiB, fields
to 1024 characters, and the imported document to 16 MiB.


### Host report capture (iteration 2, B1)

A host with an explicitly configured internal report store advertises
`_meta["gorynych/reportCapture"] = {"supported": true}` on initialize. The trusted conductor may
put an existing report ID in prompt `_meta["gorynych/reportId"]` alongside its service prompt ID.
The host checks the reserved child and prompt identity and exclusively opens a fresh capture before
forwarding; an existing spool requires reconciliation and cannot cause another native dispatch.
The internal report ID is removed before forwarding to the agent. Running host-state turns and
`_gorynych/turn_ended` carry the ID in `_meta`. The terminal and prompt result or error carry
`_meta["gorynych/reportCapture"]["failure"]`, null only when host capture and seal succeeded.
A capture failure does not cancel native work; an unsealed or corrupt spool must be reconciled as
incomplete, never as a complete result. Native error text is bounded with an explicit truncation
marker. Ordered live text chunks and tool calls enter the producer spool, not bounded replay.

The conductor and newly launched production hosts configure the same service-data report store.
For an eligible child prompt the conductor verifies the actual routed host's capability, reserves
before native dispatch, then imports and ACKs its sealed capture before recording the terminal
cursor or returning a successful controlled response. It strips client-supplied report and
assignment provenance and derives cause/correlation from service admission. Storage errors are
reported separately from host loss, without replaying native work. Restart reconciliation and
report delivery use the durable outbox independently of bounded replay. Old/default hosts
advertise no capture capability. Neither a sealed capture nor a producer terminal notification
means a report was delivered or an assignment completed.

For one session, a captured prompt and `session/load`, `session/resume`, or
`_gorynych/catch_up` cannot overlap: the host refuses the later request before native dispatch.
A second prompt also cannot overlap an active captured prompt. Other sessions and hosts without
capture keep their existing behavior. On host stop or agent EOF the host releases outstanding
producer leases; a spool without a native terminal remains unsealed and must be reconciled as
unknown/incomplete. Neither cleanup nor replay invents a successful outcome.

A host refusal proven to precede native dispatch returns error `data` containing
`gorynych/reportRefused` with the report, session and prompt IDs. Native error data has that
reserved key removed before forwarding. A failed capture open is not proof of an unstarted turn:
it may indicate another producer or a pre-existing spool, so the host supplies no such receipt.
The conductor abandons a reservation only when this admission created it and receives its matching
host receipt, or a local failure occurred before beginning `StartRequestAsync`. Existing
reservations and uncertain dispatch failures remain for reconciliation; an absent spool alone
is never proof. Failure to persist abandonment is surfaced and leaves the reservation retained.


B3 adds producer host identity and durable seal/failure evidence to report reservations. New host
state turns include `_meta["gorynych/hostTurnKind"]` and, when available,
`_meta["gorynych/reportId"]`. Reattach and startup inventory do not depend on host replay retaining
the terminal. Report-only adoption is excluded from recursive reporting. When capture evidence or
producer liveness is uncertain, the service retains that uncertainty rather than synthesizing a
native cancellation. Legacy hosts are not restarted: observed child turns are recorded with a
bounded observed prefix and explicit incompleteness; a pre-existing turn of unknown provenance is
reported as an observation gap. Journal end evidence is recorded only after import, producer ACK
and durable journal append. MCP retrieval, queued outbox delivery and receipt-aware live delivery are described below.

If a verified-dead host sealed a valid spool but exited before writing producer evidence, recovery
keeps the spool's exact retained text, presence flag and native outcome/error while marking capture
completeness uncertain. Existing incompleteness reasons are preserved alongside a separate
capture-confidence reason. A live or unverified producer is not finalized in that interval.
Delivery remains independently pending until C supplies confirmed delivery semantics.

A legacy capture's incompleteness does not change a known native stop reason: nonstandard or
limit stops are retained as bounded `stopped: <reason>` outcomes with an explicit truncation
fallback. Native error detail remains separate from both completeness and delivery state.


### Managed immutable report retrieval (iteration 2, C1)

Managed peers expose MCP `read_report {report_id, cursor?, limit?}` and `list_reports {cursor?, limit?}`.
They call `_gorynych/read_report` (`reportId`) and `_gorynych/list_reports` using the service-issued
peer token in `_meta`, and initialize advertises `_meta["gorynych/reportRetrieval"] = true`. The
service verifies the actual session, denies deleted or invalid principals, and authorizes only the
producing child and its immutable intended parent, including archived sessions. Client-provided
principal fields are rejected. Outside tools do not expose these methods.

A read returns `reportId`, trusted `identity`, exact `text`, `nextCursor`, `totalBytes`, `hasText`,
`outcome`, `error`, `incompleteReason`, `captureConfidenceReason`, `deliveryStatus` and
`deliveryReason`. Read pages default to 4096 UTF-8 bytes, accept 4..16384, end on scalar boundaries
and use report-bound cursors. List returns metadata only, at most 100 items, with caller-scoped
cursors. Missing or expired results fail explicitly; empty text, absent text and incomplete capture
remain distinct. The durable result represents one turn and does not imply assignment completion.

The queued delivery envelope includes the report ID, completeness and truncation, and a
scalar-safe preview of at most 2000 UTF-16 units with `read_report` guidance. Status
`_meta["gorynych/reportDelivery"]` supplies bounded aggregate dispositions and unavailable
recipient counts (the legacy `recipientArchived` count stays zero), pending receipt ACKs and receipt conflicts.

### Headless Claude report-note receipts (iteration 2, C2)

A headless Claude adapter with its live-note route configured advertises
`initialize._meta["gorynych/reportNoteReceipt"] = true`; a TUI or adapter without that route
advertises false and refuses the methods before native handoff. AdapterHost forwards the actual
adapter initialize and these custom methods, so a conductor must negotiate per host generation.
The service's external ACP client boundary refuses both methods before session lookup or forwarding;
only the trusted conductor-to-host route can use them. This boundary is not a substitute for C3's
report/recipient authorization and durable attempt validation.
`_gorynych/report_note` takes `{sessionId, text, _meta: {"gorynych/reportNote":
{reportId, attemptId}}}`; both IDs are 32-digit GUIDs, normalized to lowercase. The envelope
must be valid Unicode and at most 16384 UTF-8 bytes. `_gorynych/report_note_status` takes the
same session and ID metadata but no text. It never writes to the native input or starts a turn.
Both methods return `_meta["gorynych/reportNote"]` with reportId, attemptId, nativeMessageId,
state, writeStarted, writeCompleted, taken, cancelRequested, cancelReceiptPending, cycleResult, nativeError, nativeSubtype,
nativeStopReason, nativeTerminalReason, nativeCancelled, contradiction, dropReason and uncertainty. Unknown attempts return
state `unknown` and the supplied IDs. A retry of an existing ID with a different report,
session or content is refused. Identical retained retries return the same native UUID and facts,
without a second stdin write. A status query with text is invalid.

`writing` means the adapter entered the native write boundary; `written` only means its stdin
write and flush returned. `taken` is the native user replay of this exact UUID. `cycle_result`
means a native result was observed in the same cycle whose taken set contained that UUID; the
bounded native subtype, stop and terminal fields remain separate. Its `cycleResult` is `ended`,
`failed` or `cancelled`; `cancelled` means the native cycle was cancellation-requested and
the native result reported an error, including a turn started by a report note with no client
prompt. A successful native result remains `ended` even if a cancel was requested; the separate
`cancelRequested` flag preserves that observation. This describes
the native cycle, not assignment completion or the
quality of the work. `dropped` means native interrupt explicitly listed that UUID in
`cancelled[]`. Stall timeout, write/flush failure or process loss gives `uncertain`; these are
not proof that the native process did not take the note. A late matching echo and result refine
uncertainty without another write. If replay and `cancelled[]` both name the same UUID, both facts
remain visible, disposition is `uncertain` even if a matching cycle result is observed, and the
entry is pinned for reconciliation rather than allowing a fallback. Once recorded, the first matching
cycle result and native error are immutable even if a later duplicate echo or result arrives. Receipts touched by an
in-flight interrupt are also pinned and uncertain until a valid `cancelled[]` response arrives;
a missing or malformed response leaves them uncertain, even if the cycle result has arrived. A raw
`{}` legacy note response is not a receipt, and no uncertain write should be blindly retried.

Receipts are process-local and bounded: 256 entries per live session by default and 4096 per
adapter. The ledger keeps IDs, digest and bounded native facts, not a second envelope body.
Untracked resolved entries can be evicted; host-tracked entries stay pinned until a durable
settlement and explicit receipt ACK. Unresolved entries remain pinned, including after session
close, and full capacity refuses a new note before input write. Once an old resolved tombstone is
evicted or the adapter process is lost, its adapter status can be `unknown`; the host's durable
claim still prevents duplicate native input. The live host retains adapter memory across conductor
reconnect and stores host-tracked facts in the bounded shared report manifest. Existing report note behavior remains unchanged.


### Queued report outbox (iteration 2, C3a)

Published reports and their pending intents are inventoried at startup and after import; restore
and writable/available transitions schedule another bounded pass. A worker uses the immutable
intended parent, waits for its turn gate, persists a claim and stable message/prompt/attempt IDs,
then persists a dispatch-start marker before calling the native prompt. A parent terminal result
can complete the delivery; native error or cancelled turn is a delivery failure. A connection
loss after the start marker, including a crash before a response, is uncertain and is never
automatically replayed. A definitely unstarted claim can return to pending using the same IDs.
The global native-delivery limit is acquired only after the recipient turn gate, so reports to a
busy session do not occupy slots needed by another session. For a started unresolved claim, host
reattachment requests retained replay from the beginning for that recipient; the matching terminal
is correlated independently of the ordinary journal cursor, including when later events advanced
it. An older terminal must match the unresolved started delivery's parent, prompt, host, report and
attempt; it settles only that delivery, without changing the newer turn's mark or adopted state.
Other replayed updates retain their usual deduplication. If the bounded host buffer has already
evicted that terminal, disposition remains uncertain and the prompt is not resent.
The pump restores archived recipients automatically.
Deleted recipients get durable failed disposition; unavailable/read-only/maintenance recipients
remain pending with a bounded reason. Delivery prompts carry `gorynych/origin: report` and
`gorynych/reportDelivery` correlation, never producer `gorynych/reportId`. Their preview is at
most 2000 UTF-16 units without splitting a scalar; the full retained body is read via read_report.

For a running `codex` or `codex-acp` parent advertising steering, a fresh report uses
route `steer` with `idleBehavior: "promptRequired"`. The journal records the report's
message ID, origin, sender, delivery attempt and steered flag in the existing turn.
Completion records adapter acceptance. It does not imply the parent acted on the report.
The conductor attempts to settle the started delivery in the report store before
publishing the transcript, both for a numbered host acceptance and for an accepted
RPC response. Completion can precede the visible row and survives a missing journal,
a lost response or a later publication failure. A numbered acceptance must match
the producing host of the attempt. Duplicate confirmations are idempotent.
If the report store write fails, publication still proceeds so that recovery can
use a matching journal entry, including one written by an older service. A replayed
host acceptance can resolve an uncertain attempt. Without durable evidence an
ambiguous handoff stays uncertain without automatic resend. A definite
refusal or idle response allows a queued report turn. Explicit mailbox delivery options
do not change this policy.

The service uses a live report note for a receipt-capable headless Claude host. Other
routes use queued report turns. A no-input proof from the original attempt permits queued fallback. An
ambiguous note handoff remains uncertain and is never replayed blindly.
In-process and unsupported legacy hosts capture only the bounded text actually observed and mark
it explicitly incomplete. If a spawned session's first prompt is proven never dispatched, its
result records `not_started` and the bounded start error, not a fabricated native turn outcome.
The proven-unstarted failure facts are committed with the initial reservation, so a failed result
publication can be reconciled after restart even when no service prompt ID was ever created.
A report is a per-turn result, not assignment completion.


### Host-tracked report note evidence (C3b checkpoint)

A host with the shared report store, a known generation and an adapter advertising the C2 receipt
capability advertises `initialize._meta["gorynych/hostReportNoteReceipt"].supported`. Live routing
also requires its `durableRouting` flag, set only when the actual adapter advertises
`_meta["gorynych/reportNoteAck"]`. Older receipt-only hosts therefore use queued delivery. The private
`_gorynych/host_report_note` request carries `sessionId`, `text`, and `_meta["gorynych/reportNote"]`
with `reportId` and `attemptId`. The host verifies the immutable recipient, started note-route
claim, host/generation and SHA-256 digest of the supplied text against the shared store, then
commits a host-handoff marker before forwarding to the native adapter. Reusing the same attempt
returns retained facts and never forwards another native input. A crash after the marker can leave
the handoff uncertain even if the input never started. A claim/receipt verification error does not
prove that an earlier handoff did not occur and must not trigger a blind retry or fallback; this
the host accepts a structured no-input proof only from that exact forwarded attempt, matching its
session, report, attempt and digest. It persists `native_not_running` or `receipt_capacity` before
allowing a new queued attempt. External ACP clients cannot call the method.

The adapter emits private `_gorynych/host_report_note_receipt` notifications for host-tracked
attempts; the host stores bounded UUID, revision and native facts in the same COW manifest as
the report claim. Emission is coalesced to one in-flight notification per tracked attempt; tracked
entries are pinned in the adapter ledger, bounded by its per-session and global limits, until a
revision-checked durable settlement and explicit ACK. Capacity exhaustion refuses new inputs before native write.
Snapshots do not go through the bounded host replay buffer. The UUID and revision
are bound to the actual host/claim; stale revisions cannot erase later facts. Flags preserve taken,
write, cancellation and contradiction observations, and the first matching native cycle result is
immutable. Host receipt text fields are capped at 64 UTF-8 bytes with explicit truncation; result
body and envelope text are not copied into receipt metadata. Receipt persistence failures are
visible through host state and report recovery health; the native turn is not cancelled.

Private `_gorynych/host_report_note_status` carries session and IDs, no text. It asks the still
live adapter for its current facts and saves a known response before returning; `unknown` is not
proof of non-delivery. The dispatcher reconciles durable facts on host events, startup and reattach;
it settles only an exact revision with matching native cycle result, no pending cancellation and no
contradiction. A host state hint is emitted only after a receipt, proof or ACK is durable. A failed
receipt publication also emits a correlated failure hint; an explicit service status request gives
reconciliation another bounded opportunity after storage heals. Hints contain IDs, not report body,
and are advisory: the report store remains the source of truth. A completed or failed result remains pinned until `_gorynych/host_report_note_ack`
confirms the same UUID and revision. `_gorynych/host_report_note_ack` carries `sessionId` and
`_meta["gorynych/reportNote"]` with `reportId`, `attemptId`, `nativeMessageId` and `revision`;
the host verifies the durable settlement before forwarding `_gorynych/report_note_ack` and
records the matching positive ACK before replying. The methods accept no text. Both host and
adapter ACK methods are private and idempotent; a stale revision cannot release the active ledger.
If a bounded retired receipt was evicted before its ACK publication, this private ACK may instead return
an identity-bound `ledgerNotRetained` fact. The host commits a distinct `ledger_not_retained` release
only against the current settled revision; ordinary `unknown` status is never this proof. Neither release
permits resending or changes the immutable result or terminal outcome. The adapter retains a bounded global set of
retired receipt tombstones for duplicate ACK and late native facts; unresolved tombstones are pinned,
and eviction of a resolved old tombstone does not prove any later native event did not occur. A host
or adapter loss can therefore leave an ACK or handoff uncertain; it never authorizes native input
replay. If the exact host process from the original claim is independently confirmed exited after
settlement, the service records `confirmed_host_exit` as a separate ledger-release reason, never as
an adapter ACK or new delivery evidence. A live or uninspectable process and legacy claims without
process identity remain unresolved. `read_report`, `list_reports` and status expose pending ACK and
conflict metadata without a body.


### Assignment outcomes (managed sessions)

ACP `agentCapabilities._meta["gorynych/assignments"]` advertises
`_gorynych/list_assignments`, `_gorynych/read_assignment` and `_gorynych/update_assignment`.
Each request requires the existing peer token in `_meta`; an ACP client connection by itself
is not a trusted user identity. List accepts `cursor?`, `limit?` (1..100). The wire read uses `source` and `assignmentId`; the managed shim also resolves a child `session_id` or an unambiguous ID. The managed update fills missing generation, revision and operation ID; wire update requires generation and operation ID. Update requires `outcome` and, except for `open`, `summary`; optional
`reportId` is allowed only for `completed`. Records expose source, assignmentId, parent,
child, immutable generation, status, revision, independent delivery, summary and outcomeReportId. No proof,
operation history or peer token is returned. Participant-scoped keyset cursors remain usable
after an earlier record is evicted.

A report reference is accepted only while the immutable report is published and readable,
and its stored cause, assignment ID, generation, parent and child match. Historical
reports without an assignment generation cannot be attached; a summary remains sufficient. Validation and the assignment
commit hold the report retention lock together. A retained operation receipt is checked before
report availability, so an exact retry still succeeds after later report eviction. Assignment
records and operation histories have bounded retention; expired report references can no
longer be read, while the explicit outcome and summary remain until assignment eviction.
The service does not synthesize an outcome from native turn results and does not schedule a
model turn on an outcome update. MCP Tasks informs the lifecycle design; these methods do
not implement the `tasks/*` protocol.

### Host background evidence checkpoint

For the headless Claude adapter, a supporting host advertises `gorynych/hostBackgroundEvidenceCapability` in its initialization `_meta`. It derives `gorynych/hostBackgroundEvidence` only from a complete, valid live Claude background snapshot outside a history operation. The compact observation contains the host ID, the adapter's per-native-process stream ID, the host sequence, and at most 256 unique bounded native task IDs. It omits task descriptions and is retained in the host's current session activity independently of bounded replay. It is not a durable store across host-process loss.

During reattach the conductor accepts bounded evidence from the exact authenticated, capable pending host link for up to 1024 sessions, before route publication; a concurrent live observation can therefore supersede the reattach snapshot. Pending evidence cannot authorize a read or prompt. A read selects the admitted route under the same lock as route changes and requires the matching host ID and connection. Removing, pinning or replacing a route invalidates that exact link's evidence while retaining its revision high-water; reopening the session on the same link requires a newer complete observation. Foreign, rejected, superseded or closed links cannot replace evidence from the admitted route. Legacy or unsupported hosts, absent or malformed snapshots, partial-only observations, process exit, connection loss, and history imports provide no evidence of a named task's completion. Stream replacement produces a different identity; observation revisions are comparable only within the same host and stream. An item disappearing from a newer complete snapshot says only that it is no longer listed, not that it succeeded. Managed `list_background_tasks` and registration of background continuations have been removed. Existing observations and older records remain. This adds no wake or change to idle holds.

### Passive assignment diagnostics

`diagnostic.sessionActivity.continuation` is a session-only observation at
read time. Report reads and listings can carry the earlier observation in
`delivery.continuation`. Its `state` is `pending` for an observed eligible
queued message, `armed` for a Claude ACP schedule, or `unknown` without
sufficient evidence. `mailbox` can independently be `none`, `pending` or
`unknown`. Only the eligible queue is covered. `restriction` can be `held`,
`stopped`, `requires_action` or null. A restriction prevents a positive
session prediction. The boolean fields `backgroundObserved`,
`scheduleObserved` and `ompAsyncObserved` describe positive evidence only.
See [continuation semantics](continuation-semantics.md#implemented-scope).

`_gorynych/read_assignment` and `_gorynych/list_assignments` expose participant-scoped `diagnostic`. ACP advertises `gorynych/assignmentDiagnostics` in `_meta`. `reasonCode` is `terminal_completed`, `terminal_failed`, `terminal_cancelled`, `explicit_blocked`, `assignment_status_unknown`, `assignment_queued`, `assignment_handoff_unconfirmed`, `assignment_delivery_failed`, `assignment_delivery_unknown` or `no_correlated_execution`.

`execution` is `unknown`: no current evidence here correlates an active native turn with the exact assignment source, ID and generation. `sessionActivity` is a separate, unverified session-only observation; it is not assignment execution. Missing routes and an unconfirmed idle default report unknown. This projection neither asserts abandonment nor authorizes wake-up. No timer, polling loop, native input or assignment transition is added.

For an exact hosted delegation with a durably delivered initial prompt, `diagnostic.initialTurn` is `terminal_observed` only after an ordinary matching `end_turn` response and terminal journal mark on the same uninterrupted route. The bounded per-session fact is ephemeral: restart, route removal/replacement, and a later observed assignment can make it `unknown`. It is available with `report:false`; it is not an execution, idle, assignment outcome, or scheduling claim. All other paths return `unknown`. Mutation responses do not include `diagnostic`.

`diagnostic.foregroundIdle` is a separate, ephemeral observation. For the exact currently retained hosted delegation terminal, `loaded_idle_observed` requires live Codex idle evidence for a loaded thread on the same uninterrupted admitted host route. This can come from an `IdleThreadStatus` after the terminal or the guarded early-idle confirmation described below. Both paths require no subsequent prompt, native activity or permission request and no currently pending foreground work. Replay, history, generic idle, not-loaded, errors, closed or replaced routes and other adapters cannot establish it. A new activity invalidates this correlation even if another idle arrives later. Otherwise it is `unknown`.

The exact response arrival samples an in-memory activity fence synchronously before the RPC response task completes. Activity or permission intervention before terminal publication invalidates later idle correlation even if it has already ended; the independently observed terminal can still be retained. Codex notLoaded, thread/closed, systemError and unknown lifecycle status revoke this correlation for the old terminal, including during history import. A later idle on the same connection cannot restore it; a new exact terminal is needed.

Early-idle confirmation is passive evidence as of its ordered guarded publication point. A matching revocation received before or after terminal publication prevents that evidence from being used; the consumer does not infer a result from the private frame alone. This checkpoint uses internal test opt-ins only and is not production negotiation.
