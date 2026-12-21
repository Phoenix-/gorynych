# Similar solutions

Other projects that run several coding agents from one place, how they differ from Gorynych, and
why Gorynych makes its choices. The last section collects ideas worth borrowing.

Surveyed on 21 December 2026 from each project's README, its documentation and, where noted, its
source. These projects change weekly, so check a claim before relying on it.

## Gorynych in brief

What matters for comparison (the reasons are in [design.md](design.md#decisions)):

- **A conductor, not an app.** A per-user service on each machine owns the agent processes.
  Clients speak **ACP** to it (Zed, through a fork for the session tree) or **AHP** (the VS Code
  Agents window). Gorynych has no GUI of its own.
- **Native harnesses over their structured protocols:** `claude -p` stream-json or `claude-acp`,
  `codex app-server` or `codex-acp`, and ACP for the rest. It never reads a screen.
- **Native state is the source of truth.** Titles, archive and transcripts stay in the harness.
  The service keeps only an overlay and bounded journals.
- **Harness authentication is out of scope.** Gorynych has no logins, no accounts and no
  credentials.
- **Agents talk to each other:** messages, promptable child sessions across vendors, and turn
  results back to the sender. Each machine keeps its own service, and messages cross machines
  over an ssh link.
- **Windows first**, with a Native AOT .NET service that also builds for Linux and macOS.

## At a glance

| | Gorynych | T3 Code | herder | Orca | herdr |
|---|---|---|---|---|---|
| Shape | service plus any ACP/AHP client | server plus own web, desktop and mobile clients | daemon per machine, optional hub, own TUI and apps | desktop app with a PTY daemon | terminal multiplexer |
| Client protocol | ACP v1 (v2 opt-in), AHP | own typed RPC | own WebSocket protocol | inside the app | CLI and socket API |
| Driving agents | structured protocols | structured protocols, plus ACP | structured protocols, plus ACP | terminals, plus a structured chat mode | terminals |
| Source of truth | the harness | own event store | own event journal | own state | the terminals |
| Logins | out of scope | managed in the app | per-account config dirs, failover | per-account launch | out of scope |
| Agent to agent | messages, child sessions | `delegate_task`, MCP for outside agents | MCP task tools | Orca CLI, coordinator agents | CLI: prompt, wait |
| Windows | first | yes | no | yes | beta |
| License | MIT | MIT | Apache-2.0 | MIT | Apache-2.0 |

## T3 Code

[pingdotgg/t3code](https://github.com/pingdotgg/t3code), TypeScript on Effect, since February 2026.
It calls itself a "bring-your-own-subscription" alternative to Claude Desktop, the Codex app and
Conductor.

- **Shape.** A Node server (`t3`) with web, Electron desktop and Expo mobile clients over its own
  authenticated, typed RPC
  ([architecture](https://github.com/pingdotgg/t3code/blob/main/docs/internals/01_architecture.md)).
  Remote access goes over LAN, Tailscale, SSH or its own relay, T3 Connect. Execution stays on
  the machine that owns the workspace.
- **Agents.** It has its own adapters (`packages/provider-*`): Claude through the Claude Agent
  SDK, Codex through `codex app-server`, plus Grok, OpenCode, Pi, Antigravity and others. It is
  also an ACP client for any registry agent: it negotiates ACP v2 preview and falls back to v1
  ([ACP providers](https://github.com/pingdotgg/t3code/blob/main/docs/user/providers-acp.md)).
- **State.** Orchestration is event-sourced: events, projections, command receipts and outbox
  effects commit in one transaction, and the projections are the source of truth. Native
  sessions can be imported.
- **Agent to agent.** `delegate_task` starts a child thread with another provider or model, in
  a separate worktree or on a linked machine. The child can be prompted, stopping the parent
  stops it, and its permissions never exceed the parent's
  ([subagents](https://github.com/pingdotgg/t3code/blob/main/docs/user/subagents.md)). Outside
  agents and bots connect over MCP (`t3_thread_launch`, `t3_thread_wait`, `t3_thread_read`, …)
  and can follow events by polling, streaming or webhooks
  ([outside agents](https://github.com/pingdotgg/t3code/blob/main/docs/user/outside-agents.md)).
- **Beyond that:** a worktree per thread, checkpoints as hidden git refs, diff, commit and PR,
  a built-in browser, workflows, sign-in, secrets and 1Password, mobile widgets and voice.

**Against Gorynych:** the agent-to-agent model is nearly the same: cross-vendor children you can
prompt, permissions capped by the parent, and an MCP surface for outside agents. The difference
is the layer. T3 Code is a closed product: its server speaks only to its own clients, keeps its
own copy of every thread, and manages logins. ACP is only one of the ways it reaches a provider.

## herder

[herder-sh/herder](https://github.com/herder-sh/herder) ([herder.sh](https://herder.sh/)), Rust,
since October 2026, early. It is not the same project as herdr below.

- **Shape.** A daemon on each machine (a systemd user service or a launchd agent) with a
  WebSocket server. An optional hub keeps sessions durable, so another machine can take over a
  task. Clients are a ratatui TUI and native macOS, iOS and Linux (GTK) apps on a shared Rust
  client core. It also reaches Slack and Telegram, and has userspace WireGuard tunnels.
- **Agents.** Technically the closest to Gorynych (from `crates/herder-adapters`):
  - Claude is `claude -p` with stream-json and the Agent SDK's control protocol
    (`can_use_tool`, `interrupt`, `set_model`);
  - Codex is `codex app-server`, one process per session;
  - a generic ACP adapter without `session/load`, where continuity comes from a seed transcript.

  Tests replay recorded fixtures.
- **State.** An append-only SQLite event journal with projections.
- **Accounts.** Each account runs under its own config dir (`CLAUDE_CONFIG_DIR`, `CODEX_HOME`).
  When a session hits a limit, herder moves it to another account of that provider with room
  left, or waits for the reset. It never reads login tokens.
- **Agent to agent.** MCP task tools: an agent starts sub-agents, prompts them, waits for them
  and answers their questions. Each sub-agent is a session of its own that the person can open,
  steer or stop.
- **Platforms:** Linux and Apple silicon Macs, with no Windows.

**Against Gorynych:** the same bet on structured protocols and unmodified CLIs. The differences
are the client protocol (its own, not ACP), its own journal as the record, account management
with failover, and a hub. Its rule "never read tokens, only drive the CLI under a config dir"
is narrower than ours. Gorynych does not pick or rotate accounts at all.

## Orca

[stablyai/orca](https://github.com/stablyai/orca) ([orca.dev](https://orca.dev)), TypeScript and
Electron. It calls itself an "agent development environment".

- **Shape.** A desktop app: a worktree per task, a GPU-rendered terminal with splits, and a
  browser. Agents run in PTYs hosted by a daemon (`orcad`, with a Rust PTY host), so they keep
  running while the window is closed. "Any CLI agent" works, with 27 named.
- **Chat mode.** Next to the terminal there is a structured chat. From the source, it uses
  Claude's stream-json, `codex app-server` and ACP from the registry, and a conversation moves
  between the CLI and the chat.
- **Agent to agent.** The Orca CLI lets agents do anything the app does: create worktrees,
  start workers, drive the browser, schedule automations. A coordinator agent splits the work
  and collects the results.
- **Beyond that:** SSH hosts and a remote Orca server, a mobile companion that pings you when
  an agent needs you, and bots that take jobs from Slack, Linear and GitHub.

**Against Gorynych:** an IDE around terminals. Gorynych is the layer an IDE could sit on.

## herdr

[herdrdev/herdr](https://github.com/herdrdev/herdr), Rust. The runtime "your coding agents live
on": it "doesn't wrap or replace them; it owns their terminals".

- A tmux-like multiplexer with a background server. Terminals survive a closed client or a lost
  SSH connection, but not a restart; supported agents are resumed.
- Each pane is marked working, blocked or idle. The state is read from the screen; integrations
  for Claude and Codex add session identity.
- Through the CLI and a socket API, agents spawn panes, prompt other agents and wait until
  another agent is blocked. SSH machines appear in one combined list. A desktop app has been
  added.

**Against Gorynych:** the terminal is the interface. Gorynych keeps a terminal only as Claude's
fallback transport, for typing and the few dialogs that need a key.

## Earlier and adjacent

- **Zerus** ([ufna/zerus](https://github.com/ufna/zerus)) is where Gorynych started (November
  2026). Its ideas were kept: native harnesses, one feed, agents asking each other and several
  machines. Its means were not: on every launch it wrote hooks into the agents' global
  configuration and parsed their screens.
- **ACP clients and daemons.** The ACP client list has about 190 entries (surveyed 7 November
  2026). Hydra-acp, a multi-client ACP session daemon, is architecturally the nearest. Codeg is
  a multi-agent workbench. None offered a tree of child sessions the user can prompt, which is
  why Gorynych forks Zed.
- **Zed and the VS Code Agents window** are not alternatives but Gorynych's faces
  ([external-clients.md](external-clients.md), [ahp-face.md](ahp-face.md)).

## Why Gorynych differs

Each difference is a choice with a price.

1. **A standard protocol to the client, not our own RPC.**
   - Why: the expensive part of an agent GUI is rendering a thread (text, images, tool calls,
     forms, diffs). Zed and VS Code already do it, and every ACP or AHP client is a potential
     face. Building our own frontends for web, desktop and mobile would be the bulk of the
     product, as it is in T3 Code, Orca and herder.
   - The price: what ACP lacks (the session tree, archive, mail) lives in `_meta` and `_`
     methods that plain clients do not show, hence the Zed fork.
2. **Native state, not our own event store.**
   - Why: a session started in Gorynych stays an ordinary Claude or Codex session. It resumes
     in the harness's own UI, needs no import or migration, and nothing is lost when Gorynych
     is removed. Titles and archive agree everywhere.
   - The price: every harness quirk becomes ours (probes, upstream fixes). We also cannot
     rebuild or rewrite history the way an event store can.
3. **No logins, no accounts.**
   - Why: credentials never pass through Gorynych, nothing needs validating or rotating, and
     there is no grey zone in a vendor's terms, as there is with account failover.
   - The price: no failover and no in-app sign-in. The harness's own errors are relayed as is.
4. **A service per machine with messages between them, not a hub or a relay.**
   - Why: each machine's agents, folders and logins stay there, and no third-party relay is
     involved. A hub was built and removed on 12 November 2026
     ([design.md](design.md#several-machines)).
   - The price: no single merged list across machines. Remote work goes through Zed's remote
     projects.
5. **Structured protocols, not terminals.**
   - Why: one feed, one approval card and one session list, without reading screens.
     Terminal-based tools (herdr, Orca's main mode, Zerus) guess the state from the screen.
   - The price: only harnesses with a structured protocol fit. Claude keeps a TUI fallback.
6. **Windows first, one AOT binary.** The user's machines are Windows. herder has no Windows
   build, and Electron or Node apps pull in a runtime.
7. **Narrow scope.** Worktrees, diffs, PRs, a browser, voice and a phone app belong to the
   client or the harness. Gorynych adds what none of them has: agents of different vendors
   working together under one person.

What the others confirm: T3 Code and herder arrived on their own at children the user can
prompt, cross-vendor delegation, and an MCP surface for agents. That is the same model as Gorynych's
[delegation](delegation-and-task-lifecycle.md) and [messaging](messaging.md).

## Ideas worth borrowing

These are candidates, not commitments; each needs its own decision.

- **Checkpoints as hidden git refs** (T3 Code). Snapshot the workspace per turn without commits
  on the user's branch. Refuse a revert when the harness cannot roll back its conversation.
- **Recorded fixtures with deterministic ids** (herder). Replay real harness sessions in tests
  instead of fakes that match prompt keywords.
- **Wait for a limit reset** (herder). When a known reset time is reported, hold the session
  and resume it. This is compatible with our authentication rule: no account switching, only
  waiting.
- **A "wait until blocked" primitive** (herdr). A parent waits for a child to need input, not
  only for its turn to end.
- **Events for outside agents** (T3 Code). Outside agents and bots follow turns, approvals and
  workflow events by streaming or webhook, not only by asking.
- **Notify when an agent needs you** (Orca, T3 Code, herder). This is a pressing need. In
  Gorynych it belongs to a client or a small notifier on the service's events.
- **A worktree per child** (T3 Code, Orca). An optional worktree at spawn time, so parallel
  coders do not collide.
