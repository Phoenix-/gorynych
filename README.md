# Gorynych

One body, many heads. Gorynych is one cockpit for several AI coding agents. Each agent runs
as its own unmodified program, with your existing native configuration; Gorynych brings their
conversations, approvals and session lists into one place, and lets the sessions ask each
other for opinions and start child sessions.

**Status: work in progress, early.** Expect missing pieces and breaking changes.

## The idea

- **Native agents.** Claude Code runs headless (`claude -p` with stream-json) with your native
  configuration, driven only by per-launch flags; its interactive TUI in a pseudo console is the
  fallback (`--claude-transport tui`). Kimi Code runs through
  `kimi acp`, Codex through `codex app-server`, DeepSeek Harness through `dsh --profile acp`
  with a per-launch patch. Gorynych never edits an agent's own configuration.
  Authentication, provider selection and billing belong to each harness.
- **ACP everywhere.** A per-machine service speaks the
  [Agent Client Protocol](https://agentclientprotocol.com) v1 to its clients and to its
  adapters: to a client it is one ACP agent with many sessions, to the agents an ACP client.
  Its own additions go only through ACP's extension points (`_meta`, `_`-prefixed methods).
- **Sessions that talk to each other.** Every session gets a `gorynych` MCP server: it can list
  the others, exchange messages (`send_message`, `reply_message`), and spawn a child session, which reports
  each finished turn to its parent.
- **Zed as the GUI.** Any ACP client can use the service through a stdio bridge. Stage one uses
  [Zed](https://zed.dev): stock Zed works today; a [Zed fork](https://github.com/Phoenix-/zed) that picks up sessions
  the agents start and shows them as a tree is in progress, with a Windows build of every change
  on its [nightly](https://github.com/Phoenix-/zed/releases/tag/nightly) prerelease.

```mermaid
flowchart LR
  zed[Zed] -- ACP over stdio --> bridge[bridge]
  bridge -- ACP over a named pipe --> svc[Gorynych service]
  svc --> claude["claude -p (or its TUI)"]
  svc --> kimi[kimi acp]
  svc --> codex[codex app-server]
  svc --> dsh[dsh --profile acp]
  outside[agents outside Gorynych] -- MCP --> shim[gorynych-outside] --> svc
```

The design, its decisions and the probes behind them: [docs/design.md](docs/design.md).

## What works today

How well each harness is supported, by tier ([criteria and details](docs/harness-support.md)):

| Harness | Status | Core | Peer | Parity |
| --- | --- | --- | --- | --- |
| Claude Code (headless) | supported | 🟢 | 🟢 | 🟢 |
| Codex | supported | 🟢 | 🟢 | 🟢 |
| Claude Code (TUI fallback) | fallback | 🔴 | 🔴 | 🔴 |
| Oh My Pi | adapter in progress | 🟡 | 🔴 | 🟡 |
| Kimi Code 2.8.1 | frozen | 🟢 | 🔴 | 🔴 |
| DeepSeek Harness | frozen | 🟡 | 🔴 | 🔴 |

Core: work with it as in its own UI. Peer: other sessions can ask, message and delegate to it,
and its answers come back. Parity: steering, history made outside Gorynych, native names.
Frozen: still built and runnable, but no new work; Oh My Pi is to take their place, DeepSeek
models included.

- **Claude Code**: streamed answers and thoughts, approvals, questions as forms, model, effort
  and mode selectors, names, resume after a restart, images in prompts; the TUI fallback
  (Windows) with the same feed through hooks.
- **Kimi Code** through `kimi acp` (frozen, see above).
- **Codex** through `codex app-server`: feed, approvals and questions, Codex's permission modes
  (including its automatic reviewer, "Approve for me"), model and effort, names, resume.
- **DeepSeek Harness** (frozen, see above) through `dsh --profile acp` (a developer preview, on your own DeepSeek
  API key): feed, model and effort, resume. Its shell is read-only in Gorynych, and every file
  write asks you, so DSH's Windows sandbox never changes a folder's ACL.
- **Peers:** `list_agents`, asynchronous `send_message`/`reply_message` with automatic wake,
  `spawn_session` with reports to the
  parent, archive and restore.
- **Outside access:** the `gorynych-outside` MCP server lets agents outside Gorynych (Claude Code
  in a terminal or Claude Desktop, Codex, Kimi Code) list Gorynych's sessions, read them and ask
  exchange messages using an explicit pull mailbox, including bounded blocking reception.
  See [messaging](docs/messaging.md).
- **Idle unload:** a session nobody uses is unloaded from its agent after 10 minutes
  (`--unload-after`) and woken again when a client, a question or a report needs it.
- **Zed** through the bridge, `Gorynych.Service acp --agent claude|kimi|codex|dsh`.
- **Management:** `status --tree`/`--json` with owned and external processes, safe
  `stop --agent …|--all` / `start` that never cancels a turn, and `update` from a local archive or
  URL with staging, platform checks, readiness verification and rollback.

Headless Claude gets other agents' questions on its input. In the TUI fallback they go through
development channels, a Claude Code research preview: Gorynych asks you once before it starts
Claude with them; without them the questions arrive as ordinary turns.

## Planned

- Trying headless Claude on Linux and macOS (it uses nothing Windows-only).
- One GUI over several machines: remote services over `ssh -T`, questions between machines.
- The [Zed fork](https://github.com/Phoenix-/zed) (in progress): automatic pickup of sessions and the session tree.

## Getting started

On Windows 10 1809 or later:

1. Install and configure the agents you want using their native tools: Claude Code, Kimi Code,
   Codex CLI, DeepSeek Harness (`npm install -g @deepseek-ai/dsh`). Verify that each works on
   its own with your chosen login or API configuration.
2. Unzip Gorynych's [nightly build](https://github.com/Phoenix-/gorynych/releases/tag/nightly)
   into `%LOCALAPPDATA%\Programs`.
3. Get Zed, the [fork's nightly](https://github.com/Phoenix-/zed/releases/tag/nightly) or stock
   Zed, and add the `Gorynych: …` agents to its settings.
4. Open a folder in Zed and start a "Gorynych: Claude" (or Kimi, Codex or DeepSeek) thread.

The details, building from source, updating and troubleshooting:
[docs/getting-started.md](docs/getting-started.md).

## Build and test

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download); a Native AOT publish also
needs the C++ build tools ([getting started](docs/getting-started.md#or-build-from-source)).

```
dotnet build Gorynych.slnx
dotnet test --project tests/Gorynych.Tests                   # contract tests, no live agent
GORYNYCH_LIVE=1 dotnet test --project tests/Gorynych.Tests   # also runs Claude (haiku) and Kimi
```

`tools/Gorynych.TestClient` (`gorynych-test`) is a console client that starts the service if it
is not running:

```
gorynych-test new --agent claude --cwd <folder> --wait-title 20 "first prompt"
gorynych-test list
gorynych-test prompt <session> "next prompt"
gorynych-test load <session> [--follow]
gorynych-test opinion --to <session> "a question from another agent"
gorynych-test status | shutdown
```

`tools/Gorynych.AdoptClaude` (`gorynych-adopt-claude`) manually registers an existing terminal
Claude conversation, without changing the service or GUI. List saved sessions, then close the
original Claude process before registering the chosen session:

```
dotnet run --project tools/Gorynych.AdoptClaude -- --list
dotnet run --project tools/Gorynych.AdoptClaude -- --list --cwd <folder> --limit 100
dotnet run --project tools/Gorynych.AdoptClaude -- <session-id> --cwd <folder>
```

The service and other agents can keep running. Refresh the GUI session list/import dialog or
reopen the GUI to discover it. See [manual adoption](docs/getting-started.md#bring-a-terminal-claude-session-into-gorynych).

## Your native configuration

Gorynych is a tool for one person and their own machines:

- Each agent uses your native configuration on each machine. Gorynych never copies credentials
  between machines.
- It runs the unmodified agent binaries, through their own options and protocols.
- Authentication, providers and billing are managed outside Gorynych. No account metadata
  checks or subscription/API restrictions are added by the adapters.
- It does not serve other people: do not use it to share your subscriptions.

## Documentation

[Getting started](docs/getting-started.md) · [design](docs/design.md) · [service protocol](docs/service-protocol.md) ·
[adapter contract](docs/adapter-contract.md) · [adapters](docs/adapters.md) ·
[ACP types](docs/acp-types.md) · [external clients](docs/external-clients.md) ·
[probes](research/probes/README.md)

## License

[MIT](LICENSE)
