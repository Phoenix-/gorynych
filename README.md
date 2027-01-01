<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/brand/logo-on-dark.svg">
    <img src="docs/assets/brand/logo-on-light.svg" alt="Gorynych" width="520">
  </picture>
</p>

# Gorynych

**English** · [Русский](README.ru.md)

A lightweight way to let coding agents from different providers work together.

**Status: ready for day-to-day use** on Windows. Some rough edges remain, but they are things to
polish, not things that get in the way of work.

## What is it

Gorynych is one cockpit for several AI coding agents: Claude Code, Codex and others. Each agent
runs as its own unmodified program, with your existing login and configuration. Gorynych brings
their conversations, approvals and session lists into one place, and gives every session the
means to talk to the others: ask for an opinion, send a message, start a child session and get
its results back.

It has two parts: a small **service** on each machine, which runs the agents and keeps their
sessions, and a **GUI**, any client of the [Agent Client Protocol](https://agentclientprotocol.com).
We use a [fork of Zed](https://github.com/Phoenix-/zed) that shows the sessions the agents start
as a tree.

```mermaid
flowchart LR
  zed[Zed] -- ACP --> svc[Gorynych service]
  svc --> claude[Claude Code]
  svc --> codex[Codex]
  svc --> more[Oh My Pi, Kimi, DeepSeek Harness]
  outside[agents outside Gorynych] -- MCP --> svc
  svc <-- ssh --> other[Gorynych on another machine]
```

## Why

- **Agent teams across providers.** Every session gets a `gorynych` MCP server: it lists the
  other sessions, messages them and spawns children, which report each finished turn to their
  parent. One agent coordinates, another writes the code, a third from another provider reviews
  it, with no person relaying in between. See [messaging](docs/messaging.md).
- **Native harnesses.** Writing a good agent harness is a hard problem, and the providers solve
  it well already. Gorynych runs Claude Code, Codex and the rest as they are, with their own
  tools, prompts and updates.
- **Orchestration over instances, not features.** Coordination works between whole sessions,
  through a common protocol, so it does not depend on any harness's own subagent or team
  features, and an agent that speaks ACP joins the team with little extra work.
- **No lock-in.** Each harness's own storage stays the source of truth: history, names and
  archive live where the harness keeps them. Sessions you started in a terminal show up in
  Gorynych, and a session started in Gorynych can be continued with plain `claude --resume`
  or in Codex. Moving in, and out, takes nothing.
- **Your subscriptions, as they are.** Each agent uses its native login and configuration on
  each machine. Gorynych never edits them, never copies credentials and never sits between you
  and your provider.
- **Service and UI apart.** The agents run in the service, not in the window. Close Zed and the
  work goes on; open it again and the threads are where you left them.
- **Built for continuous work.** Agents can run around the clock, and nothing should interrupt
  them. Gorynych updates itself without stopping a running turn: on Windows each agent lives
  in a host process of its own that a restart of the service leaves running. Sessions nobody
  uses are unloaded after a while and woken when needed.
- **A standard protocol, almost.** Gorynych is in effect an ACP multiplexer: ACP in, ACP out
  (a *conductor*, in the terms of ACP's [proxy-chains RFD](https://agentclientprotocol.com/rfds/proxy-chains)).
  To Zed or any other ACP client it is one agent with many sessions; to the agents' adapters it
  is an ACP client. So it reuses the adapters, clients and tooling others build, and our few
  additions go only through ACP's own extension points.
- **Several machines.** Sessions on two machines exchange messages over one ssh link, and Zed
  can work with another machine's agents in a remote project.
- **Agents outside Gorynych too.** Claude Code in a terminal or Claude Desktop, Codex or Kimi
  Code can join through the `gorynych-outside` MCP server: list the sessions, read them and
  exchange messages ([external clients](docs/external-clients.md#agents-outside-gorynych)).

Claude Code and Codex are fully supported; Oh My Pi is in preview; Kimi Code and DeepSeek
Harness still work but get no new features ([harness support](docs/harness-support.md)).

## Getting started

On Windows 10 1809 or later, x64:

1. **The agents.** Install
   [Claude Code](https://docs.claude.com/en/docs/claude-code/setup) and/or
   [Codex CLI](https://developers.openai.com/codex/cli). Log in and check that each works on its
   own.
2. **Gorynych.** In PowerShell:
   ```powershell
   irm https://github.com/Phoenix-/gorynych/releases/download/nightly/install.ps1 | iex
   ```
   The Windows archive includes a private Node.js runtime and the
   [Claude](https://github.com/Phoenix-/claude-agent-acp) and
   [Codex](https://github.com/Phoenix-/codex-acp) ACP forks. They need no global npm install.
   The installer puts Gorynych in `%LOCALAPPDATA%\Programs\Gorynych` and offers to
   - register a logon task that starts the service;
   - download the [Zed fork](https://github.com/Phoenix-/zed/releases/tag/nightly), add the
     `Gorynych: …` agents to its settings, and enable ACP v2 for all ACP agents in the fork
     if the flag is absent.
3. **First session.** Open a folder in Zed and start a "Gorynych: Claude ACP" or "Gorynych:
   Codex ACP" thread from the Agent Panel.

`Gorynych.Service.exe doctor` checks the setup at any time, and `Gorynych.Service.exe update`
updates Gorynych in place. Each step by hand, the other agents, updating, another machine and
troubleshooting: [getting started](docs/getting-started.md).

**Linux and macOS.** The service builds for both, but neither has been tried in real work yet,
and there is no installer for them. If you are ready to be the first, open an issue: we will be
glad to help.

## Documentation

- [Getting started](docs/getting-started.md): install, update, troubleshooting.
- [Harness support](docs/harness-support.md) and [adapters](docs/adapters.md): what works with
  each agent.
- [Messaging](docs/messaging.md): how sessions talk to each other.
- [External clients](docs/external-clients.md): Zed, another machine, agents outside Gorynych.
- [Native sessions](docs/native-sessions.md) covers the opt-in local ACP v2 mode for
  Codex and Claude, including adapter history and optional peer messaging.
- [Design](docs/design.md): the architecture, its decisions and the probes behind them.
- [Similar solutions](docs/similar-solutions.md): T3 Code, herder, Orca, herdr and others, and
  why Gorynych differs.
- [Service protocol](docs/service-protocol.md), [adapter contract](docs/adapter-contract.md),
  [ACP types](docs/acp-types.md), [probes](research/probes/README.md).
- [Development](docs/development.md): building, tests and console tools.

## License

[MIT](LICENSE)
