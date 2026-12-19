# Agent instructions

Gorynych is a cockpit for several native AI coding agents: a per-machine **service**
plus a **GUI** that talk ACP. The design (decisions, probe results, protocol mapping,
stage one scope) lives in [docs/design.md](docs/design.md); read it before changing the
architecture. Keep this file short: it is loaded into every agent session.

## Ground rules

- **Standards first.** Before inventing a format or protocol, name the closest standard
  and conform to it or extend it through its documented extension points. Check the
  standard's current version on the web, not from memory.
  - GUI <-> service is ACP v1. Own fields go only in `_meta`, own methods are
    `_`-prefixed, as ACP's extensibility rules say.
  - The service is an ACP conductor (see the proxy-chains RFD).
  - Adapters are ACP agents.
- **Never edit an agent's own configuration** (`~/.claude`, `~/.codex`, `~/.kimi-code`, `~/.dsh`).
  - Claude is integrated only through per-launch flags (`--settings`, `--mcp-config`,
    `--append-system-prompt`, …) and its own protocols: headless `claude -p` with stream-json by
    for the opt-in native adapter; the TUI in a PTY, with http hooks and channels, as the fallback
    (`--claude-transport tui`). The default offered Claude adapter is `claude-acp`.
  - Codex is integrated through `codex app-server`, Kimi through `kimi acp`, DeepSeek Harness
    through `dsh --profile acp` with a `--patch` file in Gorynych's data dir.
- **Harness authentication is out of scope.** Run the unmodified binaries with the user's
  native configuration on each machine. Do not manage login/logout, validate accounts or
  subscriptions, restrict providers/billing, or filter authentication settings and environment.
  Relay native errors. Never copy credentials between machines or serve other people.
- **Native state is the source of truth.** Where a harness has a native attribute
  (title, archive), read and write it there; keep only the rest in the service's own
  overlay.
- **Scale.** Expect a handful of interactive sessions per machine, not thousands.
  Still page lists and bound journals.

## Code

- Specifications live in `docs/` (design, service protocol, the adapter contract, harness support, adapters,
  ACP types, the AHP face, steering); keep them in step with the code. A new adapter is checked against
  `docs/adapter-contract.md`. ACP types are generated: change `tools/Gorynych.AcpGen`, not `Acp.g.cs`;
  Codex's app-server types likewise: `tools/Gorynych.CodexGen`, not `Codex.g.cs`. AHP's types and
  reducers are Microsoft's NuGet package, pinned (`docs/ahp-face.md`).

- C# on .NET 10. A build-time assembly per adapter; no runtime assembly loading, so the
  service stays Native AOT compatible.
- Windows first; the service must also build for Linux and macOS.
- Repository text is English, except `README.ru.md`, a Russian copy of `README.md`: change both
  together. Commits use the author name Mikhail Kazakov and the GitHub
  noreply address configured in this clone.
