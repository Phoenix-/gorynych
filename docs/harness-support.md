# Harness support

See also [background continuations](background-continuations.md) for the
per-feature evidence behind idle cleanup and automatic follow-up.

What Gorynych needs from a coding-agent harness, why, and how well each supported harness
provides it. The features are defined independently of any harness and grouped into tiers;
each harness is then checked against every feature, and a tier's light follows from those
checks by a fixed rule. A new harness, or a new version of a supported one, is judged the
same way.

How an adapter implements a feature is in [adapter-contract.md](adapter-contract.md); what is
particular to each adapter is in [adapters.md](adapters.md). This document says *what* is needed
and *whether* it is there, and links to the contract for *how*.

> **Status: first audit, 2 December 2026.** Installed: Claude Code 2.1.332, Codex 0.173.0,
> Kimi Code 2.8.1, DSH 0.2.2-rc.5 (updated from rc.1 during the audit; 0.2.3-alpha.3, `alpha`,
> probed in isolation). Claude and Codex cells come from the as-built documentation and daily use on
> those versions; the live smoke suite was not re-run. Kimi and DSH cells were re-probed where
> §5 says so. Unchanged cells keep the as-built versions (Kimi 2.5.2, DSH 0.2.2-rc.1).

## Contents

1. [Tiers and the traffic light](#1-tiers-and-the-traffic-light)
2. [Features](#2-features)
3. [Matrix](#3-matrix)
4. [Summary](#4-summary)
5. [Checking a harness or a new version](#5-checking-a-harness-or-a-new-version)
6. [Candidates](#6-candidates)

## 1. Tiers and the traffic light

Each tier is a promise to the person using Gorynych.

| Tier | Promise |
| --- | --- |
| **Core** | A person can work with the harness in a Gorynych client as in its own UI: start and continue sessions, see the work as it happens, approve, cancel, choose a model, find the sessions again after a restart. |
| **Peer** | The harness is a full member of the multi-agent mesh: other sessions can ask it, message it, delegate to it, and it reliably answers and reports, without the person relaying. |
| **Parity** | It matches the best supported harnesses: the person can steer a running turn, work done outside Gorynych shows up, names and deletes are native. |

Every feature belongs to one tier and is either **required** or **recommended** for it.

Each cell of the matrix has one state:

| State | Meaning |
| --- | --- |
| ✅ | Provided, and verified (test or probe) |
| 🟡 | Provided in part, or through a documented fallback that loses something |
| ❌ | Not provided |
| ❔ | Not established: no probe yet, or the evidence is incomplete. Counts as ❌ for the light |
| — | Does not apply to this harness |

A ❌ or 🟡 cell also names whose move it is: **upstream** (the harness lacks a surface for it),
**ours** (the harness has what is needed and Gorynych has not built it), or **design** (left out
on purpose).

The light of a tier:

- 🟢 every required feature ✅ (or —);
- 🟡 every required feature at least 🟡;
- 🔴 a required feature ❌ or ❔.

Recommended features do not change the light; they are listed so the gaps stay visible. A
harness's **support level** is the highest tier that is 🟢 together with every tier below it.

## 2. Features

Each feature: its ID, tier, required (R) or recommended (r), why Gorynych needs it, where the
contract specifies it, and how to check it.

### Core

| ID | Feature | | Why | Contract | Check |
| --- | --- | --- | --- | --- | --- |
| C1 | Unmodified harness, native configuration, integration per launch only | R | Ground rule: the harness keeps working outside Gorynych exactly as before, and the user's login and settings stay theirs. | [§1](adapter-contract.md#1-building-and-starting-an-adapter) | review of the launch line |
| C2 | Agent and its MCP servers run inside the service's process tree | R | Isolation of `gorynych-outside`, and clean stop/update: nothing outlives its host. | [§1](adapter-contract.md#1-building-and-starting-an-adapter) | process-tree probe |
| C3 | New session, prompt of several text blocks, turn ends with a `stopReason` | R | The basic turn; a spawned child's first prompt has two blocks. | [§3](adapter-contract.md#3-new-sessions-the-list-and-discovery), [§5](adapter-contract.md#5-prompts-and-turns) | live smoke |
| C4 | Cancel stops the turn, also before the harness named it | R | The person must be able to stop work; close and unload rely on it. | [§5](adapter-contract.md#5-prompts-and-turns), [§7](adapter-contract.md#7-closing-and-unloading) | contract test + live |
| C5 | Streamed feed: answers, thoughts, tool calls with titles and input | R | The person sees the work as it happens; a report carries the final answer after the last tool call. | [§5](adapter-contract.md#5-prompts-and-turns) | live smoke |
| C6 | Approvals as ACP permission requests the person answers; nothing persisted beyond the session | R | Safety: the person decides, and no answer rewrites the harness's own configuration. | [§8](adapter-contract.md#8-approvals-and-forms) | live smoke (an approval) |
| C7 | Reopen any listed session after a restart (`session/resume` or `session/load`) | R | Sessions outlive the service, its updates and idle unloads. | [§4](adapter-contract.md#4-opening-a-session-that-is-not-loaded) | live smoke (a reload) |
| C8 | Session list by folder, with title and time, paged | r | Discovery of sessions, including ones made outside Gorynych. | [§3](adapter-contract.md#3-new-sessions-the-list-and-discovery) | `initialize` + live |
| C9 | Close frees the harness's resources; the session stays listed | R | Idle unload: a handful of sessions per machine must not hold a process each forever. | [§7](adapter-contract.md#7-closing-and-unloading) | contract test + live |
| C10 | Model, effort and mode as ACP config options | R | Choosing the model in the client, and the service's default configuration for new and spawned sessions. | [§3](adapter-contract.md#3-new-sessions-the-list-and-discovery) | `session/new` answer |
| C11 | Native errors relayed unchanged (authentication included) | R | Ground rule: authentication is the harness's; the person must see its own message. | [§2](adapter-contract.md#2-initialization) | live (logged out) |
| C12 | No empty session left behind by a client's eager `session/new` | r | Clients create sessions eagerly; drafts must not litter the harness's own list. | [§3](adapter-contract.md#3-new-sessions-the-list-and-discovery) | contract test |

### Peer

| ID | Feature | | Why | Contract | Check |
| --- | --- | --- | --- | --- | --- |
| P1 | The `gorynych` MCP server given to exactly that session, on every launch and resume | R | The only way the agent reaches its peers. | [§6.2](adapter-contract.md#62-the-gorynych-mcp-server) | live smoke |
| P2 | The `gorynych` tools run without asking; the person's own deny rules stay | R | A peer exchange that stops at an approval card is not autonomous. | [§6.2](adapter-contract.md#62-the-gorynych-mcp-server) | live smoke |
| P3 | Full-access mode marked `gorynych/fullAccess` | r | The service asks the person before a session not in full access asks one that is. Unmarked counts as not full access: safe, but such a session can never be treated as one. | [§6.2](adapter-contract.md#62-the-gorynych-mcp-server) | `session/new` answer |
| P4 | Peer instructions at system level (`systemPrompt` append, or per launch) | r | Agents follow the peer rules (read-only opinions, reply) more reliably from the system prompt than from MCP instructions. | [§6.2](adapter-contract.md#62-the-gorynych-mcp-server) | `initialize` |
| P5 | Woken for a service turn when not loaded, unloaded again after | R | Messages and reports reach a session nobody has open. | [§6.1](adapter-contract.md#61-waking-a-session-and-closing-it-again) | `WakeTests` + live |
| P6 | Messages and reports delivered as turns | R | The baseline delivery path every harness must take. | [§6](adapter-contract.md#6-service-turns-opinions-and-reports) | live smoke |
| P7 | Turn-bound peer results: the turn's answer goes back to the sender automatically, and an explicit `reply_message` is proven from native evidence | R | Without it a sender waits for an answer that comes only if the agent remembers to reply; with a reply, the sender must not get it twice. | [peer-turn results](delegation-and-task-lifecycle.md#peer-turn-results) | live test with an accepted reply, an automatic result and a refusal |
| P8 | Message IDs from the harness | r | Stable identity of messages across replay; the service's fallback groups chunks by kind. | [§5](adapter-contract.md#5-prompts-and-turns) | live |
| P9 | Native titles read and sent as `session_info_update` and in the list | r | Sessions are told apart by name in `list_agents` and in clients. | [§9](adapter-contract.md#9-titles) | live smoke |

### Parity

| ID | Feature | | Why | Contract | Check |
| --- | --- | --- | --- | --- | --- |
| F1 | Steering: a message into the running turn | R | The person corrects course without cancelling the work done so far. | [§5.1](adapter-contract.md#51-steering), [steering.md](steering.md) | `initialize` (`steering.supported`) + live |
| F2 | Live-note path: a report or question reaches a running agent without a turn | r | A parent hears from its child while it works, not after its turn. | [§6.4](adapter-contract.md#64-the-live-note-path) | contract test |
| F3 | History made outside Gorynych caught up (`gorynych/replayFrom`, or an aligned `session/load` replay) | R | Native state is the source of truth: a turn taken in the harness's own UI must show in Gorynych. | [§4](adapter-contract.md#4-opening-a-session-that-is-not-loaded) | live (a turn outside, then reopen) |
| F4 | Native title set by the service (`gorynych/setTitle`) | r | A `spawn_session` name or a rename shows in the harness's own UI too. | [§9](adapter-contract.md#9-titles) | `initialize` |
| F5 | Generated titles (native generator or `gorynych/autoTitle`) | r | Sessions get meaningful names without the person. | [§9](adapter-contract.md#9-titles) | live |
| F6 | Native delete | r | A delete in Gorynych deletes in the harness, not only hides it. | [§10](adapter-contract.md#10-delete) | `initialize` |
| F7 | Questions as forms (`elicitation/create`) | r | The agent can ask the person a structured question. | [§8](adapter-contract.md#8-approvals-and-forms) | live |
| F8 | Native checklist as ACP `plan` | r | The person sees the agent's plan and progress. | [§5](adapter-contract.md#5-prompts-and-turns) | live |
| F9 | Images in prompts | r | Screenshots and diagrams as input. | [§5](adapter-contract.md#5-prompts-and-turns) | `initialize` (`promptCapabilities.image`) + live |
| F10 | Turns of the harness's own and background work marked | r | The service does not unload a session that is still working. | [§7](adapter-contract.md#7-closing-and-unloading), [session-activity.md](session-activity.md) | native smoke |
| F11 | A session held by another app opened read-only, its holder named | r | A session open in the harness's own UI is shown, not broken or forked. | [§4](adapter-contract.md#4-opening-a-session-that-is-not-loaded) | live (hold it elsewhere) |
| F12 | Runs on Linux and macOS, hidden from `gorynych-outside` there | r | The service must build for all three; machines other than Windows. | [§1](adapter-contract.md#1-building-and-starting-an-adapter) | live on each OS |

Not a feature: **archive**. Gorynych's archive is its own overlay by design
([§11](adapter-contract.md#11-archive)) and asks nothing of a harness.

## 3. Matrix

Claude TUI is Claude Code's fallback transport (`--claude-transport tui`), checked as a harness of
its own since its surface differs.

| ID | Claude headless | Claude TUI | Codex | Kimi | DSH | Oh My Pi 19.7.0 |
| --- | --- | --- | --- | --- | --- | --- |
| C1 | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ per-launch flags and overlay |
| C2 | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ native process-tree probe; shared MCP disabled |
| C3 | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ live via service: two blocks seen, `end_turn` |
| C4 | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ live via service: immediate cancel, next prompt succeeds |
| C5 | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ adapter smoke: streamed tool call and answer |
| C6 | ✅ | ✅ | ✅ | ✅ | 🟡 design: a shell escalation is refused, not asked; file writes ask | 🟡 upstream: native gate plus form elicitations; default bash approval checked |
| C7 | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ adapter smoke: resume in a fresh adapter |
| C8 | 🟡 ours: only sessions it started; others by `gorynych-adopt-claude` | 🟡 as headless | ✅ | 🟡 upstream: `cursor` ignored | 🟡 upstream: no title or time | 🟡 upstream: native list paged; ACP title generation off |
| C9 | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ adapter smoke: close and resume |
| C10 | ✅ | ❌ upstream: no surface in the TUI | ✅ | ✅ | ✅ (mode: one process per mode) | ✅ native model and thinking; per-process permission selector |
| C11 | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ 19.4.9: network failure is -32603 with provider and model, and an agent message |
| C12 | ✅ | ✅ | ✅ | ✅ native delete | 🟡 upstream: durable at once, no delete: tombstone | 🟡 upstream: durable draft; no delete, tombstone |
| P1 | ✅ | ✅ | ✅ | ❌ upstream, regression in 2.8.1: the server is started and listed, but its tools never reach the model (§5) | ✅ | ✅ live via installed service after resume in a new omp process |
| P2 | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ list_agents unasked in default smoke; policies not overridden |
| P3 | ✅ | ❔ | ✅ | ❌ ours: Kimi has `yolo` ("Auto-approve everything"), nothing marks it | ✅ | ✅ full-access marked; router fake test |
| P4 | ✅ | ✅ | ✅ kept from creation | ❌ upstream: no `systemPrompt` (2.8.1 too) | 🟡 per launch (`personaSuffix`) | 🟡 upstream: per launch; no ACP systemPrompt |
| P5 | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ live via service: an unloaded session woke for a message, recalled its history and replied; re-checked on 19.4.9: a session resumed in a new omp process and answered with `reply_message` |
| P6 | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ live via service: a peer message became a turn, and its `reply_message` reached the sender; re-checked on 19.4.9: a session resumed in a new omp process and answered with `reply_message` |
| P7 | ✅ | ❔ hook updates not proven turn-bound | ✅ | ❌ ours: the evidence is in its updates (§5); not built; blocked by P1 on 2.8.1 | ❌ ours: the evidence is in its updates, live on rc.5 (§5); not built; subagent calls to tell apart | ✅ 19.7.0+: live hosted automatic and explicit replies; refusal fails closed in fake tests |
| P8 | ✅ | ✅ | ✅ | ❌ upstream: none sent (2.8.1 too) | ✅ | 🟡 live IDs differ from replay; each replay generates new IDs |
| P9 | ✅ | ✅ | ✅ | 🟡 upstream: the first prompt, cut | ✅ | ❌ upstream: ACP title generation disabled |
| F1 | ✅ | ❌ design: typed input stays queued | ✅ | ❌ upstream: engine has it, `kimi acp` not (2.8.1 too; kimi-code#2374 open) | ❌ upstream: engine has it, ACP bridge not | 🟡 ours: native steering probed; adapter normalization fake-tested |
| F2 | ✅ stdin | ✅ channel | ❌ ours: `turn/steer` could carry it | ❌ upstream | ❌ upstream | ❌ no live-note path |
| F3 | ✅ | ✅ | ✅ | 🟡 whole replay aligned by text | ❌ ours/upstream: ACP replays nothing; native log is zstd JSONL | 🟡 whole replay aligned by text, as Kimi: omp's message IDs change on every replay; live on 19.4.9, an outside turn was appended once, in order |
| F4 | ✅ | ❌ needs the terminal | ✅ | ❌ upstream | ❌ upstream | ❌ no native title setter |
| F5 | ✅ | 🟡 native `ai-title` only | ✅ | ❌ upstream | ✅ native generator | ❌ ACP title generation disabled |
| F6 | ❌ upstream: tombstone | ❌ upstream: tombstone | ✅ | ✅ | ❌ upstream: tombstone | 🟡 upstream: native command only; no ACP delete |
| F7 | ✅ | 🟡 MCP elicitations only in the terminal | ✅ | ❔ 2.8.1 has an `AskUserQuestion` tool; its ACP form not checked | ❌ upstream: no ask tool in the acp profile | ✅ live via service: `ask` form reached client |
| F8 | ✅ | ✅ through hooks | ✅ `turn/plan/updated` | ✅ native `plan` updates | ❔ none seen in journals | ✅ live via service: `todo` emitted `plan` |
| F9 | ✅ live: a screenshot attached in Zed reached Claude through the service (4 December 2026) | ❌ ours: not advertised | ✅ live: a screenshot pasted in Zed reached Codex through the service and was described (4 December 2026) | ❔ scoped service declares checked `image: true`; not tried | 🟡 image-capable route only; `image: false` in rc.5 and alpha.3 | ✅ live 19.4.9: image read through native ACP; scoped service forwards image capability |
| F10 | ✅ | ✅ | ✅ | — runs no turns of its own | ❌ falls back to idle since the last update | ✅ live 19.4.9: async bash and model follow-up finish before end_turn; next prompt clean |
| F11 | ❌ a double resume forks silently | ❌ | ✅ | ❔ | 🟡 refused while held, not read-only | 🟡 held session named and refused; native load creates a continuation fork, so no read-only open |
| F12 | 🟡 not tried | ❌ ConPTY only | 🟡 hidden per thread; not tried | 🟡 not hidden off Windows | 🟡 not hidden off Windows | ❔ cross-platform live checks not done |

The upstream previews are scored separately in the [service preview matrix](#upstream-acp-previews-in-gorynych).

## 4. Summary

| Harness | Status | Core | Peer | Parity | Level |
| --- | --- | --- | --- | --- | --- |
| Claude Code (headless) | supported | 🟢 | 🟢 | 🟢 | Parity |
| Codex | supported | 🟢 | 🟢 | 🟢 | Parity |
| Claude Code (TUI fallback) | fallback | 🔴 C10 | 🔴 P7 | 🔴 F1 | — |
| Oh My Pi 19.7.0 | preview | 🟡 C6 | 🟢 | 🟡 F3, F11 | — |
| Kimi Code 2.8.1 | frozen | 🟢 | 🔴 P1, P7 | 🔴 F1 | Core |
| DeepSeek Harness | frozen | 🟡 C6 | 🔴 P7 | 🔴 F1, F3 | — |

**Status** (decided 2 December 2026): *supported* harnesses get new work; *frozen* ones are still
built, tested and runnable, but get none, and may be removed once Oh My Pi has proven itself:
it fronts the same DeepSeek models and the user's other providers through one native ACP
adapter, and has upstream the steering Kimi and DSH lack. Oh My Pi is in *preview*: the adapter works (`--agent omp`) with a first live smoke; unchecked evidence is marked ❔ in the matrix, and P7 is verified through the service on 19.7.0 (see §6).

What would move each up:

- **Kimi → Peer:** P1 first: on 2.8.1 a Kimi session in Gorynych has no peer tools at all, so
  messages to it are answered only by the turn's text. That is upstream (report it), unless a
  per-launch setting turns the dynamic tool loading off. Then P7 and P3, both ours.
  **→ Parity:** steering in `kimi acp` (upstream; kimi-code#2374).
- **DSH → Core:** C6 is by design (a read-only shell keeps DSH's Windows sandbox off the folder's
  ACL); accept it as 🟡 or revisit. **→ Peer:** P7, ours. **→ Parity:** steering in its ACP bridge
  (upstream; not in 0.2.3-alpha.3 either), and F3 (zstd log, or an upstream replay).
- **Claude TUI** stays a separate column: a fallback, not in use now; listed so its gaps are
  known.

## 5. Checking a harness or a new version

1. **Capabilities.** Record the harness's `initialize` answer and a `session/new` answer, and
   diff them against the previous version's. Most features above show there first
   (`sessionCapabilities`, `promptCapabilities`, `_meta.steering`, config options, modes).
2. **Live checks.** Run the live smoke tests (`GORYNYCH_LIVE=1`, `LiveSmokeTests`) and the
   feature's own check from §2.
3. **Update the matrix** and the summary, with the version and date, and the README's one-line summary (both `README.md` and `README.ru.md`).

### Capability probe

The opt-in probe records only `initialize` and `session/new` through each adapter it can
start, including omp, Kimi and DSH, and Claude and Codex when their native executables are
available. It sends no prompt or model turn. It starts each adapter with a temporary data
directory and creates the session in a temporary working folder. DSH uses the adapter's own
per-launch patch. Missing executables and unavailable native shims are reported as skipped;
startup or ACP failures are reported without preventing the other probes from running.

`session/close` is attempted for each created session. Kimi is then asked to delete it; a failed delete is reported as a failure. Codex drafts are
not durable before a first turn; a successful close frees this unprompted thread, and a delete
is attempted if close fails. omp and DSH have no ACP delete, so their
probe sessions remain in their native stores. Claude's unprompted draft stays in the temporary
adapter state. If `session/new` times out, a session may have been created without a returned
ID and cannot be cleaned up. Nothing edits the harness configuration or credentials.

In PowerShell, from the repository root:

```powershell
$env:GORYNYCH_LIVE='1'
$env:GORYNYCH_CAPABILITY_PROBE='1'
dotnet test tests/Gorynych.Tests/Gorynych.Tests.csproj --filter 'FullyQualifiedName~HarnessProbeTests.CaptureInstalledHarnesses' --nologo --output Detailed
```

Each successful probe writes a timestamped JSON file to `docs/harness-probes/<harness>/`
with the harness version, UTC timestamp, normalized answers and separate close and delete outcomes.
Absolute local paths are replaced, Codex platform details are masked, and model catalogues and
selected model values are replaced by SHA-256 fingerprints. A separate capability field keeps
whether model options are grouped, flat, empty, mixed or unknown. Cleanup records retain status
and error code/type only; full errors go to the console. Older records did not separately record
close outcomes; their `close` is `not-recorded`, with the original status in `legacy`.
The structural diff ignores timestamp, cleanup and session ID, and prints ACP capability changes
separately from version and catalog/environment fingerprints. This is capability discovery only:
it does not replace the live turn checks in step 2 or automatically change the matrix.

### Audit of 2 December 2026

Probed with a minimal ACP client and a stand-in `gorynych` MCP server whose `reply_message`
returns the accepted receipt (`{"status":"accepted","messageId":…}`), in a scratch folder; every
Kimi session made was deleted again.

**Kimi Code 2.8.1** (updated itself from 2.7.3 on 30 November).

- `initialize`: `loadSession`; `sessionCapabilities` list, resume, close, delete, fork,
  additionalDirectories; `promptCapabilities` image, embeddedContext; `mcpCapabilities` http,
  sse; `auth.logout`. No `systemPrompt`, no `_meta.steering`. Chunks still carry no `messageId`.
- `session/new`: config options model, thinking (`thought_level`), mode (`default`, `plan`,
  `auto`, `yolo`).
- **P1 regression.** The `mcpServers` of `session/new` reach Kimi's engine
  (`acpMcpServersToConfigRecord`), which starts the server and calls `tools/list`. But the
  model is told "No tools are currently available for dynamic loading in this session" and
  answers that no `gorynych` server is connected; a second prompt in the same session changes
  nothing. Every model the subscription offers has the `dynamically_loaded_tools` capability; the
  one without it (K2.7 Highspeed) is not in the plan, so the older path could not be tried. In the
  code, loadable tools pass `toolPolicy.isToolActive(name, source)`; why the session's MCP tools
  fail it was not traced. No Kimi turn has run in Gorynych since the update, so it went unnoticed.
- **P7 evidence.** Journals of Kimi 2.5.x sessions in Gorynych show what its updates carry for a
  `gorynych` call: `title` `mcp__gorynych__<tool>`, the complete `rawInput`, and a `completed`
  update with the tool's result text in `content` and `rawOutput`. That is the same evidence the
  Codex adapter takes from `McpToolCallThreadItem`.
- `AskUserQuestion` and `TodoList` tools are in 2.8.1's set; Kimi sends native `plan` updates.

**DeepSeek Harness 0.2.2-rc.5 and 0.2.3-alpha.3**, first each in its own `DSH_HOME` with
Gorynych's own `--patch`.

- Both: `initialize` the same: `sessionCapabilities` close, list, resume; `mcpCapabilities` http;
  no image, no `loadSession`, no `delete`, no `systemPrompt`, no `_meta.steering`; `agentInfo`
  `deepseek-harness-acp` 0.0.1. `session/new`: model and `reasoning_effort`.
- An isolated home cannot prompt: the DeepSeek API key is in DSH's credential service under
  `~/.dsh`, and Gorynych does not copy credentials. So the global install was updated to rc.5
  (`npm install -g`, with the install scripts of `koffi`, `node-pty`, `protobufjs` and
  `@deepseek-ai/dsh-subprocess-local` allowed; the DSH adapter stopped with `stop --agent dsh`
  first and started again after). Gorynych logs that rc.5 is not in the adapter's
  `CheckedVersions` (rc.1 only).
- **P7 evidence, live on rc.5:** `tool_call` titled `mcp__gorynych__reply_message` with the
  complete `rawInput`, then a `completed` update whose `content` text is the exact receipt
  (`{"status": "accepted", "messageId": …}`); no `rawOutput`. A refusal (empty `text`) ends
  `failed`, its text `Error: ` followed by the exact versioned refusal JSON. Chunks carry
  `messageId`. The rc.1 journals in Gorynych show the same shape. DSH runs subagents inside the
  prompt, so the adapter must tell their calls from the main agent's before taking one as the
  turn's reply.

## 6. Candidates

A harness under consideration is checked against §2 before an adapter is written: the probe of
§5 step 1, then the features that need a live check, filling a column of §3.

### Oh My Pi

Additional live checks on 8 December 2026 used 19.4.9; the matrix records their scope.

`omp --mode acp` (native ACP), checked on 2 December 2026: the installed 19.3.0 live (with the
minimal client of §5 and the stand-in `gorynych` server; turns on `openai-codex/gpt-6.1-terra`
and `litellm/deepseek-v4-pro`),
and the 19.4.1 source from npm (`src/modes/acp/`). The native audit below predates the adapter; the matrix records adapter-level evidence.

In 19.7.0, ordinary tool approvals use `session/request_permission`; a direct `always-ask`
probe observed `allow_once`, `allow_always` and `reject_once`. The older split approval paths in
the audit below describe 19.3–19.4.9.

P7 uses the message ID of the last live `agent_message_chunk` in the prompt as `nativeUuid` provenance.
It must be a lowercase D-format UUID; absent or malformed IDs produce no proof. Omp may generate
different IDs when replaying history, but this evidence is collected only from the live prompt and
is not compared with replay. The ordered response barrier was added in 19.7.0; older versions do
not negotiate P7.

Per-launch surface, all without touching `~/.omp`: `--config <overlay.yml>` (any setting, for
this run), `--append-system-prompt`, `--approval-mode always-ask|always-ask-cached|write|yolo`,
`--profile` (isolated auth, sessions and settings), `--no-title`. ACP authentication is
`agent`: the credentials already under `~/.omp`.

| ID | Oh My Pi 19.3 / 19.4.1 / 19.4.9 |
| --- | --- |
| C1 | ✅ per-launch flags and a `--config` overlay |
| C2 | ✅ live: the stand-in server ran as omp's descendant both with `mcp.shared: false` and with the default. omp gives a handshake-era server a process per instance; a stateless (MCP 2026-07-28) server would go to its shared daemon, so an adapter sets `mcp.shared: false` in its overlay all the same |
| C3 | ✅ live |
| C4 | ✅ live: `session/cancel` during a shell command ended the turn `cancelled` at once |
| C5 | ✅ live: messages, tool calls with `rawInput`/`rawOutput` |
| C6 | 🟡 upstream, split in two paths. (1) `bash`, `edit`, `delete`, `move` go through omp's ACP permission gate: a proper `session/request_permission` with the tool call's `toolCallId`, `rawInput`, `kind`, and the four standard option kinds; "always" answers are kept in memory for the session only (live: `sleep 60`). It asks for `bash` even in the default `yolo`, unless yolo is chosen explicitly. (2) Every other approval its approval mode raises (`write`, MCP tools, under `always-ask`) is an `elicitation/create` form: message `Allow tool: write`, `Path: …`, one enum field `Approve` / `Approve <tool> for this session` / `Deny` (live). Gorynych relays such a form (Zed renders it; a client without forms gets the field as a permission request plus `Skip`), but as a question, not an approval: no tool call it belongs to, no option kinds, so the service cannot tell allow from deny or pre-allow the gorynych tools by it. The fix belongs upstream: route path (2) through the gate of path (1). The approval mode is per process (`--approval-mode`), not a session mode; `always-ask-cached` can remember approvals across sessions, so an adapter must not use it |
| C7 | ✅ live: `session/resume` in a new process 0.5 s, no replay; `session/load` 0.5 s with the replay |
| C8 | ✅ list with title, `updatedAt` (code) |
| C9 | ✅ `close` |
| C10 | ✅ live: mode (`default`, `plan`), model (the user's providers), `thinking` |
| C11 | ✅ 19.4.9 live: a network failure returns JSON-RPC -32603 "Provider request failed" with data {provider, model}, plus an agent message chunk with omp's text; in 19.3 it was a refusal |
| C12 | 🟡 upstream: live, `session/new` is durable at once and listed with no title and `_meta.messageCount: 0`, so a draft is provably empty, but there is no `session/delete`: a tombstone, as DSH |
| P1 | ✅ live, also after `session/resume` in a new process; omp exposes MCP tools as commands inside its `bash` tool (`mcp__gorynych_reply_message --message-id … --text …`), not as tools of their own; re-checked on 19.4.9 via the installed service: a session resumed in a new omp process called `reply_message` |
| P2 | ✅ adapter smoke: list_agents ran unasked under implicit default. The overlay never sets tools.approval; omp deep-merges records, but a same-key overlay could override a user deny. Under always-ask the call asks, so that mode is not offered |
| P3 | ✅ adapter: one process per permission mode; explicit yolo is marked full access |
| P4 | 🟡 per launch (`--append-system-prompt`); no ACP `systemPrompt` |
| P5, P6 | ✅ live: a native resume and prompt in a new process; through the service, a peer message became a turn of a loaded session, and an unloaded ("saved") session woke for one, recalled its earlier history and answered with `reply_message`; re-checked on 19.4.9 via the installed service: a session resumed in a new omp process answered with `reply_message` |
| P7 | ✅ 19.7.0+ negotiated for hosted peer turns: the prompt response follows its updates; the router checks terminal `rawOutput.details.toolCommands[]` receipts and fails closed on incomplete or ambiguous evidence. An isolated service with DeepSeek Flash delivered one automatic answer and one explicit `reply_message`, each exactly once; a standalone successful `--help` is ignored as non-executing. Refusal is covered by fake tests. Older and unknown versions remain off |
| P8 | 🟡 19.4.9: live message IDs differ from replay; each replay generates new IDs. The adapter omits replay chunk IDs so the service can align by text |
| P9 | ❌ upstream: ACP mode forces `PI_NO_TITLE`, so no title is generated; `session_info_update` carries only `updatedAt` |
| F1 | ✅ live: `_session/steering` during a turn `injected` (no `user_message_chunk` echo), while idle `promptRequired`; never `startedNewTurn`. Differs from the shared shape: no `reason` on `promptRequired`, an extra `failed` outcome, an omp-only `_meta.steering.queue`. On replay the steer is part of its turn's user message |
| F2 | ❌ |
| F3 | 🟡 live on 19.4.9 via the installed service: omp gives every message a new ID on each replay, so the adapter drops the IDs of `session/load` replay chunks and the whole replay is aligned by text, as Kimi's. With that, a turn made by a separate omp process while the session was unloaded was appended to the journal once, in order ("2 updates of its own history added"); before it, the same check went through the rewritten-history fallback. Stable IDs need an upstream change |
| F4 | ❔ |
| F5 | ❌ upstream: off in ACP mode (above) |
| F6 | 🟡 only the `/session delete` command; no `session/delete` |
| F7 | ✅ its `ask` tool as form elicitation (code, changelog) |
| F8 | ✅ its todo list as ACP `plan` (code) |
| F9 | ✅ 19.4.9 live: an image prompt was read through native ACP; the scoped service forwards image: true |
| F10 | ✅ 19.4.9 live: an async bash job and model follow-up finish before session/prompt ends; the next prompt is clean and no updates follow end_turn |
| F11 | 🟡 lease identifies held sessions; the adapter names the holder and refuses load/resume. Native load of a held session creates a continuation fork, so it cannot open read-only |
| F12 | ❔ runs on Bun, cross-platform |

### Installed service live checks, 3 December 2026

The installed `7e158c0` service was exercised through `Gorynych.Service.exe acp --agent omp`
in `D:\tmp\hprobe\ws`, using `litellm/deepseek-v4-pro`. Protocol logs are local probe
artifacts, not committed. These are service-level observations, separate from the native audit:

- **C3:** two prompt text blocks requested the words `CERULEAN` and `MAPLE`; the model
  answered `CERULEAN MAPLE` and `session/prompt` returned `end_turn`.
- **C4:** `session/cancel` was sent immediately after `session/prompt`, before any update;
  the response was `cancelled`, and the following two-block prompt completed.
- **P1:** after `session/close` and a new ACP bridge, `session/load` restored the session;
  `$ mcp__gorynych_list_agents` completed without a permission request. The adapter host was
  not restarted, so this does not prove a fresh adapter process.
- **F3:** the load replayed user messages, tool calls, plan and answers from the prior client.
  A turn outside Gorynych was not made, so external-history catch-up remains unverified.
- **F7/F8:** `ask` reached the client as `elicitation/create` with the fruit choices; the
  client declined it. The `todo` call produced ACP `plan` updates.
- **F9:** service `initialize` reported `promptCapabilities.image: false`. An image prompt
  returned `end_turn`, but the model said it could not see the image and did not support image
  input. The service answers `initialize` with a fixed `image: false` for every agent, so a
  client does not offer images even where the adapter accepts them; that is a service gap,
  separate from this model's limitation.
- **P6:** a peer message sent with `send_message` to the loaded session became a turn; its
  `reply_message` reached the sender. **P5:** after the session was unloaded ("saved"),
  another message woke it; the answer quoted a code word from its first turn. **F10/F11:** not checked in this pass.

The native audit found gaps in approval forms, provider errors as refusals in 19.3, native delete and title generation in ACP. Steering already exists upstream. The matrix and summary now distinguish native evidence from adapter-level verification.

The probes left a few sessions in omp's own store (folder `D:\tmp\hprobe\ws`).

### Upstream ACP adapters for Claude and Codex

Our Claude and Codex adapters drive `claude -p` (stream-json) and `codex app-server` themselves.
The ACP project maintains adapters that wrap the same native protocols:
[`claude-agent-acp`](https://github.com/agentclientprotocol/claude-agent-acp) (Claude Agent SDK,
`CLAUDE_CODE_EXECUTABLE` runs the installed CLI, 2.1.328 or newer) and
[`codex-acp`](https://github.com/agentclientprotocol/codex-acp) (TypeScript over `codex app-server`,
`CODEX_PATH` runs the installed binary; without it, its own bundled `@openai/codex`). Both serve
ACP v1 and v2 ([acp-v2.md](acp-v2.md)). This audit asks whether Gorynych could run them as
external adapters instead of keeping its own.

Checked on 5 December 2026: `claude-agent-acp` 0.115.0 with Claude Code 2.1.332, `codex-acp`
2.13.0 with Codex 0.173.0, both pointed at the installed binaries, with the minimal client of
§5 and the stand-in `gorynych` server, in a scratch folder. Cheap models (Haiku, `gpt-6-luna`).
Every probe session was deleted through ACP afterwards. Not run through the service: what the
conductor would have to add is marked *conductor*.

**F3 replay IDs, 6 December 2026.** In a separate two-turn probe for each adapter, two
`session/load` calls in fresh adapter processes returned the same user and agent message IDs;
the agent message IDs also matched live. Live output had different chunk boundaries, and no
live user message chunks were observed. A separate MCP tool-call turn on each adapter showed
the same durable tool call IDs in live output and both replays (two calls for Claude, one for
Codex). Codex also emitted a `guardian_assessment` tool call live which neither replay
contained. All four probe sessions were deleted through `session/delete`. This establishes
neither stability for every kind of update nor service-level F3 integration.

| ID | `claude-agent-acp` | `codex-acp` | Compared with ours |
| --- | --- | --- | --- |
| C1 | ✅ installed CLI; `settingSources` user, project, local | ✅ with `CODEX_PATH` (must be set); per-session config marks the cwd `trusted` | same, if the binary is always given |
| C2 | ✅ MCP server under `claude.exe` under the adapter | ✅ under `codex app-server` | same |
| C3, C5 | ✅ two blocks, `end_turn`; tool calls with titles, input and output | ✅ | same |
| C4 | ✅ 0.3 s before the turn and mid-tool (38 ms); next prompt answers | ✅ (0.4 s, 39 ms) | same |
| C6 | 🟡 asks in Manual mode; but `allow_always` adds a rule to `<cwd>/.claude/settings.local.json` (`permissions/effects.js`): *conductor* must not offer it | 🟡 MCP tools ask in read-only; a shell write is refused by the sandbox without a request; `allow_always` offered twice, not traced | Claude worse unless filtered |
| C7 | ✅ `session/load` and `session/resume` in a fresh process; the model reverts to the default on resume (*conductor* re-applies) | ✅ (a model-mismatch warning on resume) | same |
| C8 | ✅ native list of the folder, titles and times | ✅ | Claude better: ours lists only sessions it started |
| C9 | ✅ `claude.exe` exits on close | ✅ threads unload; one `app-server` stays | same |
| C10 | ✅ model, effort, speed, mode | ✅ model, effort, speed, mode, collaboration mode | same |
| C12 | ✅ an unprompted session is not listed | ✅ | same |
| P1 | ✅ per session `mcpServers` | ✅ | same |
| P2 | ✅ with `_meta.claudeCode.options.allowedTools` (live: no request), or *conductor* pre-allow | *conductor* pre-allow | titles are `gorynych: <tool>`; the pre-allow matcher (`Conductor.PreAllowed`, `SessionReader.PeerTool`) must learn them |
| P3 | *conductor*: `bypassPermissions` | *conductor*: `agent-full-access` | small |
| P4 | ✅ ACP `systemPrompt` append; override is additionally advertised | ✅ ACP `systemPrompt` append | same standard append path |
| P7 | evidence ✅: result in `content`/`rawOutput`, `_meta.claudeCode.toolName`; deferred tool hooks prevent establishing a complete terminal barrier | evidence ✅: `rawOutput.result.content`, `rawInput.server/tool`; notification handler errors are swallowed | both remain off; see the peer-turn evidence boundaries in [adapters.md](adapters.md#claude-acp-preview) |
| P8 | ✅ every chunk | ✅ (5 of 6 in a replay) | same |
| P9, F5 | ✅ generated title in `session_info_update` and the list | ✅ | same |
| F1 | ✅ `_session/steering` → `injected`, honoured | ✅ | same |
| F2 | *conductor* through steering | *conductor* through steering | Codex better than ours (❌) |
| F3 | 🟡 a turn made with `claude -p --resume` appears on `session/load`; whole replay only (v2 `replayFrom` has only `start`) | 🟡 same with `codex exec resume` | worse: ours catches up from a mark; *conductor* aligns a whole replay, as for Kimi |
| F4, F6 | ✅ `session/set_title` (Preview), `session/delete` | ✅ | Claude better: ours tombstones |
| F8, F9 | images advertised; plans in source, not live | same | not checked live |
| F10 | v1 AIR `asyncTasks` for reported tasks; `session/status` does not report background | v1 AIR `asyncTasks` for background terminals | v2 `state_update.background` is the standard snapshot for both |
| F11 | ❌ two processes resume and both write (the known silent fork) | 🟡 refused: `thread_active_writer`, "in use by another Codex client", holder not named | Codex worse: ours opens read-only and names the holder |

Neither covers the Claude TUI transport, our fallback in case `-p` is restricted on plans.
Both release often (`claude-agent-acp` 0.113 to 0.115 in eight days), so an adapter host would
pin and check versions as the omp adapter does. Running them needs Node.js or their standalone
builds.

**Reading.** Core is met by both except Claude's persistent `allow_always`, which the conductor
can filter. Peer needs conductor work that omp already needed (peer-tool titles, P3, P7
parsing). Both use ACP `systemPrompt` append. Parity loses two things ours has:
catch-up from a mark (F3) and Codex's read-only open of a held thread (F11); it gains Claude's
native list and delete, the Codex live-note path through steering, and v2 with no work of ours.
Candidates for upstream PRs: a read-only open in `codex-acp`, and an incremental cursor in
ACP itself (the Session Cursors RFD is a draft).

Our adapters are about 8,400 lines (Claude, with the TUI transport) and 4,200 (Codex, plus
6,300 generated).

### Upstream ACP previews in Gorynych

The service shares one session owner between `claude` and `claude-acp`, and between
`codex` and `codex-acp`. A client scoped to the other adapter can take over an idle session
after the current adapter closes it. If the session is busy, attached, or otherwise cannot
move, the client attaches to the current adapter. An explicit request to change adapters
still returns an error when the transfer is blocked. An idle transfer carries over model
and reasoning choices that the new adapter advertises in the same ACP category. Lists
show each adapter's native catalog without changing ownership. The guard applies to the
service's own adapters.

The standalone upstream audit below does not establish service integration. Both preview
adapters have a stdio launch path and a bounded version warning; their remaining matrix is
unchecked until the service matrix is run. Live checks through the installed service on 6 December 2026
(build 5d2f668, `claude-agent-acp` 0.115.0, `codex-acp` 2.13.0, spawned children on Haiku and
`gpt-6-luna`) are marked below; a Gorynych update in between moved an idle `claude-acp` session to
the new host with its history and peer instructions. C4, C6 and F1 were checked in Zed on 7 December 2026; F7, F9 and C11 still
need a client. Persistent permission choices are filtered, while
known turn- and session-scoped choices remain available.

| Feature | Claude ACP preview | Codex ACP preview |
| --- | --- | --- |
| C1 | ✅ installed `claude`/`codex` passed per launch (`CLAUDE_CODE_EXECUTABLE`, `CODEX_PATH`); nothing written to the harness configuration | ✅ installed `claude`/`codex` passed per launch (`CLAUDE_CODE_EXECUTABLE`, `CODEX_PATH`); nothing written to the harness configuration |
| C2 | ❔ | ❔ |
| C3 | ✅ live via service: a spawned child's two-block first prompt ended `end_turn` | ✅ live via service: a spawned child's two-block first prompt ended `end_turn` |
| C4 | ✅ live in Zed (7 December 2026): stopping a turn mid-work cancelled it; the next prompt ran, as with our adapter | ✅ live in Zed (7 December 2026): stopping a turn mid-work cancelled it; the next prompt ran, as with our adapter |
| C5 | ❔ | ❔ |
| C6 | ✅ live in Zed (7 December 2026): a shell command asked in Manual mode with only Yes / No; the persistent choice was not offered | ✅ live in Zed (7 December 2026): a shell command asked with only "Yes, proceed" / "No, and tell Codex what to do differently"; the persistent choice was not offered |
| C7 | ❔ | ❔ |
| C8 | ❔ | ❔ |
| C9 | ❔ | ❔ |
| C10 | ✅ live via service: spawn set and confirmed the model (and Codex effort) | ✅ live via service: spawn set and confirmed the model (and Codex effort) |
| C11 | ❔ | ❔ |
| C12 | ❔ | ❔ |
| P1 | ✅ live via service, also after an unload and an update | ✅ live via service, also after an unload and an update |
| P2 | ✅ live via service: `list_agents` and `reply_message` ran without an approval | ✅ live via service: `list_agents` and `reply_message` ran without an approval |
| P3 | ❔ | ❔ |
| P4 | ✅ live via service: ACP `systemPrompt` append; the peer text and Claude Code's own prompt both present | ✅ live via service: ACP `systemPrompt` append |
| P5 | ✅ live via service: an unloaded child woke for a message and quoted its earlier turn | ✅ live via service: an unloaded child woke for a message and quoted its earlier turn |
| P6 | ✅ live via service: messages became turns; `reply_message` reached the sender, then the turn report (P7 off) | ✅ live via service: messages became turns; `reply_message` reached the sender, then the turn report (P7 off) |
| P7 | ❌ ordered, complete terminal barrier not established; negotiation stays off | ❌ notification handler failures are swallowed; negotiation stays off |
| P8 | ❔ | ❔ |
| P9 | ✅ 0.117.1 v1: isolated conductor live probe adopted a later native `session/set_title` and listed it; `/rename` also observed in a direct probe | ✅ 2.15.0 v2: isolated conductor live probe adopted a later native `session/set_title` and listed it |
| F1 | ✅ live in Zed (7 December 2026): a message sent during a turn steered it, as with our adapter | ✅ live in Zed (7 December 2026): a message sent during a turn steered it, as with our adapter |
| F2 | ❔ | ❔ |
| F3 | ✅ live via service: a turn made with the native CLI while unloaded was imported once, in order, on the next wake (full replay aligned by ID) | ✅ live via service: a turn made with the native CLI while unloaded was imported once, in order, on the next wake (full replay aligned by ID) |
| F4 | 🟡 spawn name through ACP `session/set_title`, confirmed in native and service lists in a v1 live probe; no incoming GUI rename | 🟡 spawn name through ACP `session/set_title`, confirmed in native and service lists in a v2 live probe; no incoming GUI rename |
| F5 | 🟡 native generated title observed in earlier standalone live audit; a spawn name and later rename stayed stable in the live probe | 🟡 native generated title observed in earlier standalone live audit; a spawn name and later rename stayed stable in the live probe |
| F6 | ❔ | ✅ v2 native delete (`thread/delete`), available since [2.14.0](https://github.com/agentclientprotocol/codex-acp/blob/v2.14.0/CHANGELOG.md). Live via the service on 2.15.0: the deleted thread disappeared from both active and archived lists. The previous v2 AIR declaration made `session/delete` archive the thread |
| F7 | ❔ | ❔ |
| F8 | ❔ | ❔ |
| F9 | ❔ | ❔ |
| F10 | ✅ opt-in v2 snapshot: live Bash terminal appears after the prompt and clears on exit. V1 AIR mapped to known work, fake tested | ✅ codex-acp 2.15.0 v2: raw live snapshots list the terminal during the turn and after `end_turn`, then clear on exit. The service retains the hold from the upstream snapshot; its v2 client face filters display terminals and may omit `background`. V1 AIR is mapped to known work (fake tested) |
| F11 | 🟡 0.117.1 v1: held open falls back to cursor-based read-only replay. Release is detected through Claude's live registry. Headless `claude -p` has no registry record. Fake tests cover invalidation, and a live service probe verified follow and retake. | 🟡 2.15.0 v2: held open falls back to cursor-based read-only replay. Windows release detection uses the native writer lock. Fake tests cover invalidation, and a live service probe verified follow and retake. |
| F12 | ❔ | ❔ |

On Claude ACP 0.117.1, a busy v2 `session/prompt` steers natively. `steeringPriority` selects
`next` at the next tool boundary, `later` while a permission or elicitation is open, and
`now` only for interrupt commands. V1 `_session/steering` uses the same priority, so normal
steers no longer abort generation. An idle v2 prompt starts a turn, and the v2 router exposes
neither `_session/steering` nor `_meta.steering` in that version. The bundled
0.120.1-gorynych.1 fork advertises the extension on v2 and supports insert-only
steering (`idleBehavior: "promptRequired"`). The native runtime also requires
`gorynych/steeringMessageId` to match the insertion with its echo.

In a live v1 probe of Claude Agent ACP 0.117.1, a second adapter process held the session
through `session/load`. With `sessionWriterGuard` declared, the open returned `-32600`,
`data.reason: "thread_active_writer"`, the session ID, and
`data.held: {"entrypoint":"sdk-ts","status":"idle"}`. An interactive Claude Code terminal
and the SDK write records in `~/.claude/sessions`. Headless `claude -p`, including the
service's native headless Claude adapter, leaves no registry record for this guard to detect.
The service paths for Claude v1 and Codex v2 are covered by fake upstream tests. In a separate
live Windows probe, a second upstream ACP connection held each session. The service opened it
read-only and replayed the initial turn, followed a new turn from the cursor, and signaled full
interactivity after the holder closed. The next service prompt retook the writer. This probe
used a wire client. The earlier standalone audit records the older versions and their results.

Spawn names use the standard ACP `session/set_title` when advertised. On 14 December 2026,
an isolated test process running the branch's conductor with real Claude ACP 0.117.1 (v1,
Haiku) and Codex ACP 2.15.0 (v2, `gpt-6-luna`) spawned named sessions. Both native and service
lists showed the spawn name; a second `session/set_title` on the adapter connection changed both
lists, and the changed name remained for 15 seconds. This does not force an automatic generation
to remain in flight. Codex's probe was deleted through the service. Claude v1 AIR archived its
probes on delete, so they were subsequently deleted through a separate ACP v2 connection; the
native lists were empty afterwards. The installed service was not used. An incoming GUI rename
operation is not implemented. Pinned ACP schemas v1.35.0 and v2.0.0-beta.5 omit the title
capability, so compatibility partials supplement the generated types.

On v1 the service opts into AIR `asyncTasks` for both previews. The installed Claude ACP
0.115.0 runtime emits AIR tasks for background Bash, workflows, and Monitor when the SDK
reports them. Claude can also emit synthetic tasks for autonomous turns. The service uses
Claude's `loadReplayEnd` marker to ignore history. Codex ACP 2.13.0 reports background
terminals from app-server and re-announces active terminals on load. See the upstream
[Claude AIR contract](https://github.com/agentclientprotocol/claude-agent-acp/blob/v0.115.0/docs/air-extensions.md#async-tasks)
and [Codex AIR contract](https://github.com/agentclientprotocol/codex-acp/blob/v2.13.0/docs/air-extensions.md#async-tasks).

For Claude ACP autonomous turns, the host sends AIR `_session/async_task/stop` after a
session cancel. A refusal, error or missing terminal update within ten seconds produces a
cancelled end and a host log entry. A quiet autonomous turn alone cannot retain a stale host
after 30 minutes: the service requests this stop before moving the session. These paths are
covered by fake adapter tests; they have not been verified against a live adapter.
An already running host from a build predating this fix cannot stop its AIR turn this way:
the stuck Claude process must still be ended manually to release that old host.
After a synthesised end, the adapter may still consider the task open and suppress a later
autonomous-turn announcement until its own task ends ([claude-agent-acp#1856](https://github.com/agentclientprotocol/claude-agent-acp/issues/1856)).
On resume Claude Code 2.1.332 can enqueue an `__orphan_summary__` task-notification for
background tasks that died with the previous process without running a model cycle for it.

The complete list of observed AIR tasks goes into `backgroundKnown`. It keeps the session
and host alive during cleanup and rotation until the tasks end. An empty AIR list clears
its own hold; other work remains unknown. The service consumes the vendor events before
client delivery and retains the current list in host state, independently of journal replay.
Each adapter selected by `upstreamAcpV2` (default: `codex-acp`) that negotiates v2 reports the complete live
`background` snapshot in the existing v1 session state. Terminal, tool call, and child
session references come from the snapshot. Null or omission reports unknown while keeping
any existing hold. A concrete empty snapshot releases it. Confirmed live with background
Bash on Claude ACP 0.115.0 and with a background terminal on Codex ACP 2.13.0.

### Model and effort across a reopen, 12 December 2026

ACP does not say whether config option values survive `session/load` or `session/resume`:
[session setup](https://agentclientprotocol.com/protocol/session-setup) lets the answer
include them, and [session config options](https://agentclientprotocol.com/protocol/session-config-options)
says nothing about persistence. Each harness decides. Probed directly, without the service, on
`claude` 2.1.332, `claude-agent-acp` 0.115.0, `codex-cli` 0.173.0, `codex-acp` 2.13.0 and `omp`
19.4.9: a session was made on a model and effort other than the configured default, then reopened
without flags.

| Harness | Model kept | Effort kept | Where it is lost | Upstream issue |
| --- | --- | --- | --- | --- |
| Claude (CLI `--resume`, `claude-agent-acp` `session/load`) | ✅ from the transcript | ❌ settings or the default; the transcript records `perTurnEffort` but resume does not read it | Claude Code | [anthropics/claude-code#66005](https://github.com/anthropics/claude-code/issues/66005) |
| Codex app-server `thread/resume` (our `codex` adapter) | ✅ | ✅ | — | — |
| `codex-acp` `session/load` | ❌ `config.toml` | ❌ `config.toml` | `codex-acp` always sends `modelProvider` to `thread/resume`; that override alone makes app-server take `config.toml` values **and write them into the thread** (`state_5.sqlite`), so Codex itself then reports the default too | [codex-acp#343](https://github.com/agentclientprotocol/codex-acp/issues/343) |
| `omp` (`--resume`, ACP `session/load`) | ✅ | ✅ also a `session/set_config_option` without a later turn | — | — |

Our `claude` adapter keeps the headless session's model, effort and mode in its own state
(`ClaudeState`) and passes them on every launch. For `claude-acp` and `codex-acp` the service
reapplies the last values it observed on a reopen ([adapters.md](adapters.md)). It persists
confirmed model-related selections across a complete restart, checks them against the current
options and skips unavailable values; permission modes are not restored from disk. The service's
own copy is a workaround for the two upstream bugs above:
**revisit when [anthropics/claude-code#66005](https://github.com/anthropics/claude-code/issues/66005)
or [codex-acp#343](https://github.com/agentclientprotocol/codex-acp/issues/343) is fixed**, and
drop it for that adapter once the native value survives a reopen.
