# ACP v2: assessment and plan

Status: a plan, agreed in principle on 5 December 2026 and reordered on 7 December around the
upstream agents; steps 0 and 1 implemented. ACP v2 is not
urgent for Gorynych, but it is the more complete protocol, and several of our `_meta`
extensions are v2 features under other names. So we move towards it in small steps, each
useful on its own. The client face and Codex ACP upstream now use v2 by default; Claude ACP remains v1 pending ACP #1261.

## Where v2 stands

Checked on 5 December 2026 against ACP main 69b215b.

- **Preview since 20 November 2026.** The [v2 proposal](https://github.com/agentclientprotocol/agent-client-protocol/blob/main/docs/rfds/v2/overview.mdx)
  and the fifteen RFDs with breaking changes it tracks moved to Preview; Subagent Sessions moved
  to Completed and is baseline in v2, without a capability. Preview means "ready to build on
  and not frozen": the RFD suggests Clients keep requesting v2 an opt-in for users while
  feedback comes in.
- **Schema.** The client face uses `schema-v2.0.0-beta.5` (7 December). The pinned stable
  schema is `schema-v1.35.0`. Both versions are published with every release
  (`schema/v1`, `schema/v2`).
- **Negotiation per connection.** `initialize` decides the version. An Agent can serve v2 to the
  Clients that ask for it and v1 to the rest; a Client asking for a version the Agent cannot
  serve gets `-32022` with the supported versions. The schema ships no conversion between
  versions: SDKs route each connection to a v1 or a v2 implementation.
- **Implementations.** The Rust SDK (`unstable_protocol_v2`), the TypeScript SDK
  (`experimental/v2`), `claude-agent-acp` (serves v2 natively since #1560, 10 November) and
  `codex-acp` (v2 Preview since #787, 21 November). Zed has a v2 Client behind its `acp-beta`
  flag. There is still no .NET SDK, so our types stay generated ([acp-types.md](acp-types.md)).

The breaking changes that matter most to us:

- the prompt lifecycle: `session/prompt` answers on insertion with the user message's
  `messageId`, a prompt sent during work is inserted or held in order rather than refused, and a
  `state_update` (`running`, `idle`, `requires_action`, `unknown`) carries the stop reason;
- `session/load` is gone: `session/resume` with an optional `replayFrom` cursor, ended by
  `replay_complete`;
- upserts: one `tool_call_update` keyed by `toolCallId`, whole-message updates keyed by
  `messageId` next to the chunks, item-based `plan_update`, diffs as `git_patch` plus file
  operations, and a top-level `_meta` on an upsert applied as a patch by key;
- `messageId` required on chunks; an optional `idempotencyKey` on `session/prompt`;
- background work (`paused`, `tool_call/cancel`, `terminal/cancel`, a `background` list), and
  display-only Agent-owned terminals; Client `fs/*` and `terminal/*` are removed;
- session modes removed in favour of config options;
- permissions carry a `title` and an optional `subject` (`tool_call` or `command` with its cwd);
- capability cleanup: one `capabilities` field, `info` instead of `clientInfo`/`agentInfo`,
  object support markers, `session.mcp.stdio`, `auth/login` and `auth/logout`.

## Where ACP runs in Gorynych

| Link | Our role | What v2 means there |
| --- | --- | --- |
| Zed, `gorynych-test`, other ACP clients → service (through the bridge or the pipe) | Agent | The main face for v2: negotiate per connection, serve v2 when asked |
| conductor → `claude-agent-acp`, `codex-acp` (`claude-acp`, `codex-acp`) | Client | Both serve v2 already; the first place the conductor takes v2 |
| conductor → our Claude and Codex adapters (in process) | Client | Internal; stay v1 while they are kept |
| conductor → external harness (`omp --mode acp`; Kimi, DSH frozen) | Client | Whatever the harness speaks; v1 for the foreseeable future |
| AHP face | — | Not ACP; it reads the conductor's model, so it follows the internal changes |
| machine peers, `gorynych-outside` | — | Our own protocol and MCP; not affected |

## Harness support

Our Claude and Codex adapters do not use `claude-agent-acp` or `codex-acp`: they drive
`claude -p` (stream-json) and `codex app-server` directly and speak ACP only to the
conductor. The upstream adapters' v2 support therefore changes nothing for us directly; it is a
reference for how the native events map to v2 (steering, background work, idempotency keys,
terminal output). Whether to run them instead of ours was audited on 5 December 2026
([harness-support.md](harness-support.md#upstream-acp-adapters-for-claude-and-codex)); their v2
was checked live then: `session/prompt` answered on insertion with a `messageId`, `state_update`
went `running` to `idle` with the stop reason, and `session/resume` with `replayFrom: {type:
"start"}` replayed the history and ended with `replay_complete`.

Since 7 December 2026 they are the agents in use: the service runs them as `claude-acp` and
`codex-acp`, a session switches between them and our adapters by owner
([service-protocol.md](service-protocol.md)), and the user's Zed shows only them. What still
keeps our adapters is P7 (the ordered, complete end of a turn that peer turn results need) and
Codex's read-only open of a held thread ([harness-support.md](harness-support.md#upstream-acp-previews-in-gorynych)).
v2's prompt lifecycle (`messageId` on insertion, `state_update` with the stop reason) is the
natural barrier for P7, so the plan below takes v2 from them before it offers v2 to clients,
and no longer moves our own adapters to v2.

| Harness | ACP as it reaches the conductor | v2 status |
| --- | --- | --- |
| Claude | `claude-agent-acp` (`claude-acp`); our adapter kept for P7 and the TUI | v2 served (checked live 5 December 2026) |
| Codex | `codex-acp`; our adapter kept for P7 and read-only open | v2 Preview served (checked live 5 December 2026) |
| Oh My Pi 19.x | `omp --mode acp`, own hand-written ACP library (`packages/utils/src/acp`, `PROTOCOL_VERSION = 1`) | **v1 only.** Upstream closed its Background Work request ([can1357/oh-my-pi#19354](https://github.com/can1357/oh-my-pi/issues/19354), 27 November) to revisit "when the protocol stabilizes"; [#21729](https://github.com/can1357/oh-my-pi/issues/21729) (subagent details, cancelling async jobs) is open and points at v2's `background` list |
| Kimi, DSH | — | not assessed: both are frozen |

So the conductor stays a v1 Client towards omp for the foreseeable future, and must keep a v1
ingest path in any design.

## What v2 replaces among our extensions

| Ours | v2 |
| --- | --- |
| `session/load` with the journal's replay; `_meta["gorynych/replayFrom"]` on `session/resume`, `_gorynych/catch_up` | `session/resume` with `replayFrom`, `replay_complete` |
| `gorynych/promptId`, `_gorynych/steer_accepted`, `_gorynych/turn_ended`, insertion as acceptance for peer messages | prompt lifecycle: `messageId` on insertion, prompts held or inserted during work, `state_update` |
| `_gorynych/status` / `gorynych/status` (running, waiting) | `state_update` |
| retries of peer messages | `idempotencyKey` |
| `gorynych/backgroundWork` (already v2-shaped) | `background` on state snapshots, `paused`, `tool_call/cancel` |
| our message IDs on chunks | required `messageId` |
| shell approvals titled by their command | permission `subject: command` with cwd; display terminals ([adapters.md](adapters.md#command-tool-display-and-acp-alignment)) |

These stay ours whatever the version: archive (`session-archive` RFD still a draft),
`session/status` (draft), `sessions_changed`, session interactivity
([proposal](proposals/acp-session-interactivity.md)), the peer tools (opinions, messages,
reports, assignments), the managed-session parent link, host restarts. `session/set_title` reached Preview on 3 December and is
additive in both versions, so it does not wait for v2.

## Decisions

1. **The conductor's model of a session is v2-shaped.** Updates are upserts keyed by
   `toolCallId`, `messageId` and `planId`; the turn is a `state_update` stream; `_meta` on an
   upsert is a patch. v2 carries more than v1, so v1 is produced from it by a per-connection
   down-conversion that remembers which tool calls a client has seen (first upsert →
   `tool_call`, later → `tool_call_update`; `plan_update` → `plan`; the idle state's stop reason
   → the `session/prompt` result). Ingest from a v1 harness up-converts with the conductor's
   own state, which it already keeps: the turn it started, the chunk IDs it assigns.
2. **Deploy the dual-format journal reader before enabling the v2 writer.** Stage 2a.2
   upgrades unmarked v1 rows in memory and reads versioned v2 rows. It writes the same v1
   bytes as before. Release #232 (2005ebf) is the rollback floor for the default
   v2 writer. Install that reader before upgrading. After any v2 write, roll back
   only to a compatible reader, leaving the journal in place.
   Existing rows retain their format during ordinary append. The journal keeps its
   media budget and positions (`gorynych/position`).
3. **Version is chosen per client connection.** The service answers `initialize` with the
   highest version both sides support. Historically a v2 answer needed a service flag
   (`--acp-v2`); without it the service answered v1. The client face is now enabled by default; `"acpV2": false` opts out. The bridge passes the version through
   unchanged.
4. **No second set of extensions.** On a v2 connection, a `gorynych/*` key or `_gorynych/*`
   method that v2 replaces (the table above) is not sent. The rest keep their names.
5. **External harnesses negotiate too.** The conductor asks a harness for v2 when it has the v2
   ingest for it, and falls back to v1 on `-32022` or a v1 answer. Until omp ships v2 this is v1.

## Plan

Each step is a separate PR, mergeable alone, and leaves v1 clients unchanged.

0. **Done — v1 to a stable release.** Generate from `schema-v1.35.0` instead of `main-7441d10` plus the
   subagent overlay: `systemPrompt` and subagents are in the stable schema now. Useful without
   v2, and it puts both versions on the same release.
1. **Done — v2 types.** `tools/Gorynych.AcpGen` also generates the v2 schema of the same release into its
   own namespace (`Gorynych.Acp.V2`), pinned to `schema-v2.0.0-beta.4`. No behaviour change; an
   AOT publish proves the size and trimming are fine.
2. **v2-shaped model and journal** (decisions 1 and 2). Split in two:
   - 2a: tool calls, messages and plans as upserts; the v1 down-conversion; journal records
     with a dual-format reader and the read-time upgrade. Exit: the existing suites pass, and a
     round-trip test (v1 in, v2 model, v1 out) reproduces today's replays.
     Stage 2a.1 adds the [update converters](#update-converters) and replay fixtures.
     Stage 2a.2 uses v2 updates in memory and keeps the v1 writer for rollback.
     Stage 2a.3 moves live delivery to the shared model.
   - 2b: foreground turns, insertion acknowledgement, held prompts, idempotency keys and
     background work in the model, projected to the current v1 face.
     **2b.1 implemented:** the journal model represents recorded turn boundaries as
     `state_update` with `running` and `idle` (including the stop reason when known).
     `AgentStepAfter` uses that state and still requires a completed P7 boundary.
     **2b.2 implemented:** the journal model records insertions (message ID, idempotency key
     when present, and how the acknowledgement was seen). Held prompts and background work
     move into step 3: they are modelled
     against the live v2 stream of `claude-acp` rather than from the schema alone (reordered
     7 December 2026, after 2b.2 showed that model shapes guessed ahead of real v2 data go unused).
3. **v2 ingest from the upstream agents.** The conductor asks `claude-acp` and `codex-acp` for v2
   (decision 5) and maps their stream into the model of step 2: insertion acknowledgements,
   `state_update` as the turn's end. Its `background` snapshot replaces the v1 AIR async-task
   projection into `backgroundKnown` for these connections. P7 for them rests on the terminal
   state: a turn is complete when its
   `idle` state arrives after the updates it ordered. Checked live through the service, then
   P7 negotiated on for `claude-acp`; for `codex-acp` also after
   [codex-acp#849](https://github.com/agentclientprotocol/codex-acp/issues/849). Steered mail
   ([messaging.md](messaging.md)) gets its full semantics for these hosts here: the conductor's
   `InsertMessageAsync` uses v2 `session/prompt` insertion (with `delivery` once ACP PR #1261
   lands), an inserted message is bound to the turn in whose `running`…`idle` span its user
   message (by `messageId`) appears, not to the time of its acknowledgement, and the turn report
   lists it; a message inserted but followed by no agent step before `idle` is treated as unread
   and delivered as an ordinary turn. Until then the upstream v1 routes use insertion-as-acceptance
   and the opt-in Claude v2 route queues mail.
   Split so that each stage can be switched off by a flag:
   - 3a: negotiate v2 with `claude-acp` behind a service flag and ingest its stream into the
     model; v1 clients see the same as before. Held prompts enter the model here, as the stream
     shows them. Versioned v2 journal writes may be enabled from here on (decision 2).
     **3a.1 implemented:** the upstream handshake offers v2 with v1 compatibility fields.
     A v1 answer completes the handshake on that connection; `-32022` retries with the
     original v1 request. Fake upstream tests exercise both outcomes and a native v2 reply.
     A stdio initialize check against claude-agent-acp 0.115.0 selected v1 and v2 on
     separate connections.
     **3a.2 adds opt-in upstream ACP v2 for `claude-acp`.** Select it with
     `--upstream-acp-v2 claude-acp`. The selection is part of the Claude upstream host
     generation. A host keeps its negotiated version when a conductor reconnects, and idle
     sessions move through the usual generation handoff. The compatibility link maps native
     message IDs, tool and plan updates,
     permissions, config options, and history into the existing model and v1 face.
     Permissions from declared native subagents go to the owning v1 session. Git patches
     without full before-and-after files appear as patch text, and terminal frames are
     published as output arrives. A v2 prompt's acknowledgement supplies the native
     message ID. The v1 prompt response uses the idle state after foreground work began.
     Held submissions are tracked as awaiting acknowledgement until the upstream
     exposes them. If cancellation refuses a mailbox prompt before insertion with
     `-32800`, its correlated mailbox entries fail definitively with a notice to the sender.
     An inserted prompt remains part of the cancelled turn. The on-disk writer stays v1.

     **Steering follows the negotiated capability.** The bundled Claude ACP
     0.119.2-gorynych.2 advertises `_meta.steering.supported` on v2. The service
     forwards `_session/steering` with `idleBehavior: "promptRequired"` so a late
     steer cannot start a turn. On connections without this extension (including
     Claude ACP 0.115.0 on v2), steering stays unavailable and mail uses the queue.
   - 3b (implemented): Hosted `claude-acp` negotiates P7 on ACP v2 when peer-turn replies
     are enabled. The bound foreground `idle` follows projected updates and seals the
     turn. Report text comes from the bound prompt's foreground updates. Reply receipts
     are matched to the originating mail, including receipts from known subagents
     active during that prompt after a launch or a resume. Ambiguous evidence settles
     unknown. V1 and v1 fallback keep P7 off.
     Steered mail still queues on v2. Its turn binding, report listing, and unread check
     wait for upstream insert-only delivery.
   - 3c (implemented): negotiated v2 `claude-acp` uses the full `state_update.background`
     snapshot. The v1 face carries it as `background` in the session state metadata and
     notifications. V1 and v1 fallbacks still report AIR observations as `backgroundKnown`.
     Null or omission reports unknown and retains the hold. On reopen, a confirmed
     inventory from the new process replaces the old hold in either protocol, including
     when negotiation changes versions. An empty inventory releases it. V2 reopen applies
     the current snapshot after `replay_complete`. Host reattachment restores the snapshot
     and hold from host activity. The observations are transient and the journal writer
     stays v1. A live background Bash terminal appeared after foreground completion and
     cleared when it exited.
   - 3d (implemented): `--upstream-acp-v2 codex-acp` selects Codex alone.
     `--upstream-acp-v2 claude-acp,codex-acp` and bare `--upstream-acp-v2` select both.
     Omit the option for v1 on both. Each upstream host generation includes only that
     adapter's own selection. Codex uses the shared v2 handshake and v1 projection,
     including the prompt's acknowledgement and bound idle, Git patches, terminals, and read-only
     transcripts of declared child sessions. Claude ACP uses the same child routing
     when v2 is negotiated. Both retain the current child state on the reporting
     connection, independently of native capture. The v2 client receives the
     child transcript and its own replay marker before the current parent-side
     child snapshot. A host disconnect withdraws that source's state.
     Child permission requests reach the owning session. On
     reopen, `replay_complete` precedes the current state, which may report unknown
     foreground along with a confirmed background list. Negotiated v2 takes background
     work from that list. V1 and v1 fallback use AIR, with a confirmed inventory in
     either protocol replacing the previous process's hold. The v1 client gets the
     current child and background state again after its load or resume answer.
     Codex ACP 2.13.0 retains [insert-only steering](https://github.com/agentclientprotocol/codex-acp/blob/v2.13.0/docs/steering.md)
     through its advertised `_session/steering` extension with `idleBehavior: "promptRequired"`.
     For Codex and Claude ACP v2 the bridge offers `capabilities._meta["gorynych/steeringMessageId"]: true`
     and checks for the same flag in the initialize result's top-level `_meta`.
     When negotiated, an `injected` reply carries the native user message ID in
     `_meta["gorynych/steeringMessageId"]`. The bridge maps it to the conductor's
     message ID. It holds early user chunks and following updates in order until the
     reply, subject to the queue bound and connection teardown. Later chunks with
     that ID are suppressed immediately. Identical text under another ID is independent.
     This extension reports admission, unlike standard v2 prompt insertion.
     The Claude fork candidate returns the SDK submission UUID, even if a
     permission request delays consumption. The installed 0.119.2-gorynych.2
     does not negotiate this flag. Echo suppression is connection-local.
     For keyed insert-only requests the [receipt](submission-evidence.md#native-steering-correlation)
     also retains the negotiated ID across host replacement. This does
     not establish model consumption.

     The [hosted processing experiment](session-runtime.md#hosted-claude-processing-experiment)
     uses [ACP v2 extension metadata](https://agentclientprotocol.com/protocol/v2/extensibility).
     It offers `gorynych/steeringAttempt` on the private Claude connection.
     Negotiation requires true for this flag, `gorynych/steeringMessageId` and
     `gorynych/steeringProcessed` in the same capability exchange.
     The [Claude prototype](https://github.com/Phoenix-/claude-agent-acp/blob/5deb03f4855fd211cc5a43797f4307b18097df10/docs/gorynych-steering.md)
     echoes the opaque attempt in the injected result and the private
     `_gorynych/steeringProcessed` notification. All three messages use
     `_meta["gorynych/steeringAttempt"]` on their params or result object.
     The value is 32 lowercase hexadecimal digits, excluding all zeroes.
     It grants no dispatch rights and stays out of SDK prompts and public replies.

     In a direct ACP v2 probe on 2026-12-25, the Claude
     [candidate patch](https://github.com/Phoenix-/claude-agent-acp/commit/0a267d784e3a5aa9ee74b0e0f7bceebb5cb0b50b)
     was composed with the other five patches from 0.119.2-gorynych.2.
     Haiku 5.5 accepted a Steer while a shell wait was open. The UUID in
     the reply matched the queued command source UUID, the queue removal
     command UUID and the single user insertion returned by both a fresh
     `session/resume` and a separate `_session/read` from the start. This is
     evidence for one completed insertion. Neither cancellation nor a
     lost acknowledgement can be resolved from this sample.
     Older adapters omit the flag. For them the bridge still compares content
     in the active turn and releases unresolved updates after two seconds or on
     close. A delayed boundary can expose a duplicate, and an independent identical
     message can be mistaken for an echo.
     The journal writer stays v1.
4. **v2 client face** (decisions 3 and 4).
   - **4a (implemented).** Per-connection handshake, `session/new`, prompt insertion
     acknowledgement, session-wide cancellation of held v2 prompts, and live projection
     of the journal model. Upstream-originated work reports its own stop reason or
     ends as cancelled when its host is lost. Journal and report recovery determine
     the outcome of conductor-owned turns. A terminal journal write failure still
     publishes the turn's outcome live on v2. Live foreground observations use `state_update`. If report
     persistence fails after acknowledgement, an error update ends the turn. Tool approvals and the plain-client form fallback use v2 permission
     requests. Legacy before/after diffs are rendered as Git patches on the v2 face.
     The v1 terminal extension is projected to standard `terminal_update` and
     `terminal_output_chunk` events on live delivery, replay and catch-up. Terminal
     references stay in tool content; native v2 snapshots use their retained incremental
     projection so output is not appended twice; a native replacement snapshot is sent
     as authoritative `terminal_update.output` rather than an appended chunk.
     `session/resume` supports a state-only open or `replayFrom: {type:"start"}` and
     `replay_complete`. The bridge forwards the version. Use `gorynych-test --acp-v2`
     to exercise the preview. The v2 initialize response advertises the same
     scoped prompt content support as v1 in `capabilities.session.prompt`. List,
     resume and close are baseline capabilities. Delete is explicitly advertised
     and uses the same handler on both faces. V2 advertises stdio MCP support
     explicitly. The conductor advertises no HTTP MCP, additional directories or
     client system prompts. Beta.5 has no SSE transport.
   - **4b (implemented).** Advertise the v2 session capability with paged, folder-scoped
     list, close, resume, and durable prompt retry. Resume without a cursor synchronizes
     current state. The standard start cursor replays retained history before
     `replay_complete` and the state snapshot. An already attached watcher pauses for
     an explicit full replay. V2 close cancels foreground and held v2 submissions
     before releasing the calling connection. In mixed sessions, other watchers retain
     their attachment and the v1 prompt queue keeps its existing cancellation scope.
     A close with known background work succeeds only when an exclusive negotiated
     v2 native route confirms it stopped the work. Otherwise the client gets an
     error and stays attached.
     On pipe reconnect the bridge synchronizes retained history with standard v2
     resume, then retries unacknowledged keyed prompts within two minutes of their
     first send. It reports uncertainty for a close or configuration change with a lost response and for
     prompt requests it cannot safely retry. The bridge reuses a v2 answer only
     when the request parameters match. Fallback form fields carry distinct
     approval IDs.
     The service stores a bounded receipt next to the journal. It writes the
     pending receipt before journaling the message and confirms it after the full
     journal append and adapter request write. If cancellation wins after append
     but before dispatch, it confirms insertion with the same message ID and ends
     the turn as cancelled without dispatching it. An outstanding pending
     receipt reports uncertainty on retry. Receipts outlive trim for at least
     24 hours after the latest lookup and are kept longer while their messages are
     retained. A receipt contains a key digest and a fresh message ID. The raw key
     is private.
     Use `gorynych-test` with `--acp-v2`, `--idempotency-key` and `--insert-only` to check a
     retry after the service restarts.
   - **4c (implemented, Zed smoke pending).** The v2 face accepts typed
     `session/set_config_option` requests and reports the full configuration
     on setup, change and bridge reconnect. Legacy mode and model selectors
     appear as config options when the adapter only offers the legacy methods.
     For negotiated upstream v2 sessions, attached v2 clients receive
     [live tool and terminal patches](session-runtime.md#live-upstream-tools-and-terminals)
     directly, including output from terminals without a tool call.
     Ordinary historical replay still uses the compatibility journal.
     The [native replay experiment](session-runtime.md#native-history-replay-experiment)
     checks a persisted cut against a supplied live cursor for one observer.
     An admitted live root snapshot from a negotiated upstream v2 connection
     retains its usage, provider metadata and background references through
     the [native state path](session-runtime.md#live-upstream-state). A later
     attachment gets current work without repeating a past outcome.
     Adapters that report foreground state are authoritative. For the others,
     an approval of active foreground work reports `requires_action`. Shell
     approvals with a known command and absolute working directory use the
     command subject. Complete background observations travel in
     `state_update.background` when their entities have been announced.
     Before a snapshot references a terminal, the service sends an ID-only
     `terminal_update` on its owning route. This also covers a resume without
     replay and a trimmed history. The patch preserves previous output and
     terminal attributes. An unannounced child makes a snapshot partial, so
     remaining observations go in `gorynych/backgroundKnown`. The
     underlying background hold remains in force. Unknown and confirmed empty
     are distinct. For the sidebar, v2 also advertises the aggregate
     `gorynych/sessionState` capability. Its snapshots appear in `session/list`
     and `_gorynych/session_state` notifications, including for sessions the
     connection has yet to open. Attached turns use standard `state_update`.
     A child created by `spawn_session` is an ordinary session on both
     faces. Its `session/list` entry carries `_meta["gorynych/parentSessionId"]`
     for the client's session tree. Open, prompt, steer and close each session
     directly. Its live updates, approvals and replay go to clients attached
     to that session, and closing the parent leaves the child's work running.
     Native harness subagents use `subagent_update` and their owning session's
     connection, per the [Subagent Sessions RFD](https://agentclientprotocol.com/rfds/subagents).
     Journals keep the v1 writer.
     See [the Zed smoke steps](external-clients.md#acp-v2-in-zed) for the
     Preview flag and the expected wire events.
5. **When v2 is stable.** The remaining v2 migration can proceed; `docs/adapter-contract.md` is written
   against v2, with v1 as the ingest for external harnesses and for our own adapters while they
   are kept; the replaced extensions are retired from v1 connections after one release. omp
   moves to v2 when upstream does.

Moving our own Claude and Codex adapters to v2 is dropped: once P7 works through the upstream
agents, ours are kept only as long as something needs them (the TUI transport, Codex's read-only
open) and stay v1.

Each step bumps the pinned beta to the current one, and the docs (`acp-types.md`,
`service-protocol.md`, `adapter-contract.md`, `external-clients.md`) change with the code.

## Update converters

The stage 2a.1 converters take the inner `update` object stored on each journal line.
The upgrader sees one session in order. The v1 projector sees the updates delivered to
one client for one session. Callers own these instances and their ordering. The journal
uses the converters on read and append. New records use v2 on disk regardless
of client protocol. Replay projects the in-memory updates back to v1 as needed.

- Both v1 tool call variants become v2 `tool_call_update`, keyed by `toolCallId`. Each
  upsert keeps the row's field patch. Omission leaves a field alone, explicit null
  clears it, and arrays replace the previous array. The projector sends the first
  upsert it sees as a v1 `tool_call` and later upserts for that ID as
  `tool_call_update`. A history slice that starts with an update gets an announcement
  with an empty title if necessary. A repeated v1 announcement becomes an update.
- Each legacy `plan` snapshot replaces the entries of one stable session-local items
  plan. The v1 projector renders an items upsert as a whole `plan` snapshot, losing
  the plan ID and any metadata carried on the nested plan. Metadata on the outer
  notification's update stays with that update. Markdown and removal updates retain
  their original shapes.
- Chunks keep existing message IDs. An old chunk without one gets a stable ID from
  its journal position, or its input ordinal if no position exists. It stays a
  separate chunk because there is no evidence it belongs to its neighbor.
- For v2 upserts, the upgrader includes each v1 row's metadata values and deletes
  keys from the previous snapshot that this row omits. A retained suffix can still
  reconstruct each row's metadata. The projector applies [ACP metadata patches](https://agentclientprotocol.com/protocol/v2/extensibility#metadata-patches)
  before emitting the full v1 metadata. A missing patch leaves state alone, a null
  patch clears it, a null key deletes that key, and a concrete value replaces its
  key whole. Null values within nested objects are ordinary data. Empty or null v1
  upsert metadata can be omitted on projection. A literal null at the top level
  inside v1 upsert metadata becomes a deletion under v2 semantics. Chunk metadata
  is scoped to the chunk. A journal position stays on its own row, including when
  consecutive records for one entity have different extension keys.
- In the pinned beta, tool diffs carry a list of changes and an optional text patch.
  A legacy diff becomes a file change with its original payload in
  `_meta["gorynych/v1Diff"]` for reconstruction. The projector can recover the v1
  before/after text from this payload. It skips native v2 diffs that only have a
  file change or a patch, since those lack the full text required for v1. V2 tool
  cancellation capabilities are also omitted in v1.

Other update kinds pass through. Legacy mode updates, v2-only notifications and
the mapping of turn markers to v2 lifecycle events remain for later stages. The
existing replay selection, including command lists and per-client filtering, belongs
to the caller. The tests compare the payloads before that selection.

## Journal records

`SessionJournal.WriteV2RecordsByDefault` is true. Append and replacement write
flat JSONL records with a private `_gorynychJournal` marker. The reader accepts
mixed journals. No startup conversion is required. The marker adds bytes, so
a byte-limited journal may trim earlier. For example, a v1 tool update becomes

```json
{"sessionUpdate":"tool_call_update","toolCallId":"t1","status":"completed","_meta":{"gorynych/position":"42","example/old":null},"_gorynychJournal":{"version":2,"v1Kind":"tool_call_update"}}
```

The position and content remain accessible to the existing journal repair, compaction
and media eviction. The marker counts toward the same on-disk byte budget.
Ordinary append leaves unmarked rows on disk. A read upgrades these
rows in memory and projects the mixed stream through a v1 reader. Its state is scoped
to this replay and to each routed session. The marker keeps the legacy event kind and
any details the general converter would normalize. For example, a client resuming
past a tool's announcement still receives a v1 update, and a legacy chunk without an
ID stays without one in v1 replay. The marker and metadata tombstones stay on disk.

HistoryCatchUp compares the projected v1 view with the agent's native v1 replay.
This keeps its anchors, message-ID alignment and media-placeholder comparisons in
one representation. Live clients continue to receive the original v1 update with
its assigned position. Steered message rows retain their existing fields.

A marker-only v1 turn event becomes `state_update` in the model. The v1 projector
restores the original `session_info_update` and `gorynych/agentTurn` from its state.
A non-steered user chunk with a prompt ID supplies a companion `running` snapshot
at the same position. The chunk remains intact and replay keeps its positions.
For an idle turn the stop reason is carried by the state, including `error` when
the legacy end marker contains an RPC error. Historical v1 and stage 2a v2 rows
derive the same boundaries on read. Turn-state conversion preserves insertion
callback order.

A steered `user_message_chunk` carries a private `_gorynychJournal.insertion`
record in the journal model. Chunks of the same insertion share its `messageId`.
The optional `evidence` is `response` when the service observes the original
acknowledgement and `recovered` when it reads an acceptance from the host without
that original request on the same connection. Old v1 and v2 rows carry neither
evidence nor a key. The record describes the observation. Mailbox delivery and
reporting still apply their existing rules for uncertain recovery.

The key comes from the original insert request, or from the mailbox message ID in a
host recovery record since that is the mailbox's request key. It is persisted only
with the v2 writer enabled. The rollback v1 writer leaves the original bytes on disk
and loses the private evidence and key on reload. V1 replay omits the private record
even when it reads a v2 journal.

### Reading session events

The first [session events](session-events.md) implementation decodes ordered
model rows from a replay snapshot or committed append. Use one decoder per
stream. It tracks execution starts and session message participants per route.
A start position is meaningful only in that journal incarnation. An unmatched
end has no start reference. Generated display IDs cannot establish delivery
identity. A caller must still check host sequence and complete turn evidence
before making a recovery decision.

Append and replacement discard incoming top-level `_gorynychJournal` before
encoding. Repair keeps existing markers. Wire formats are unchanged.
Recovery now uses decoded events for accepted steering IDs,
prompt end marks, input positions, report retries and ordered unread checks.
Only the root route can supply this evidence. A native session message or
an outgoing link patch cannot stand in for acceptance. A durable end mark
still suppresses duplicate completion if its start has already been trimmed.
On history replacement, a matching input can retain service provenance and
steering acceptance under the [history rules](service-protocol.md#history-made-outside-gorynych).
Version 3 storage and face migration remain proposals.

## Open questions

- How much of 2b a v1 client can see: held prompts and insertion acknowledgements have no v1
  shape beyond our current extensions.
- Native v2 replay after a cursor will need the metadata state at the cursor when
  an upsert relies on values set in an earlier record.
- Reverse-DNS extension keys (ACP's extensibility rules): still waiting for a domain; a v2 connection is a
  natural moment to switch, but not a requirement.


## When a submission may start work (#207)

Design target for ACP v2 and AHP 1.1. The current AHP face still negotiates
AHP 1.0 and requests ACP v1 internally. Preserve v1 compatibility where
practical without using v1 turn boundaries as the runtime contract.

The [ACP v2 prompt lifecycle](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle)
allows an agent receiving a prompt during foreground work to insert it
now or hold it, and to steer or start work. A check for running before
sending cannot enforce insert-only behavior. Even a perfectly fresh
observation leaves that choice with the receiving agent.

| Intent | Dispatch | Evidence and fallback |
| --- | --- | --- |
| Ordinary ACP v2 input | Use session/prompt even when work is active. Preserve the submission key where supported | Success identifies an inserted message. It does not establish a particular execution or model consumption |
| AHP queued input | Select the next eligible queued ID in chat order once the current turn ends | Start work once for that ID. Do not select a steering entry just because it comes first |
| AHP steering | Keep the submission pending. While work is active use an operation that forbids starting a turn, currently _session/steering with promptRequired | If idle wins the race, keep it pending. No implicit promotion to a prompt. An uncertain handoff cannot authorize a second send |

The [AHP 1.1 chat rules](https://github.com/microsoft/agent-host-protocol/blob/spec/v1.1.0/docs/specification/chat-channel.md#pending-message-consumption)
distinguish acceptance, provider handoff and consumption. Preserve each
pending ID, kind and order. The same pending ID can be edited before
handoff. Do not treat it as an immutable ACP idempotency key across edits.
Once handed off, reject edits that cannot be honored. Keep the submitted
revision, its proven native ID when available and any consumption evidence
separate. On reconnect, a missing acknowledgement stays unresolved.
An injected UUID by itself cannot justify removing an AHP entry or linking
it to an execution. A presentation turn can represent consumption without
starting a second execution.

[Current AHP code](../src/Gorynych.Service/Ahp/AhpFace.Work.cs) uses a
single steering slot. SteerAnswered removes it on injection and ConsumeQueued
can start it as a prompt after idle. Before enabling 1.1, test an active
tool with ordered input s1 (steering), q1 (queued), s2 (steering). Delay
s1's reply past idle and reconnect. Verify that only q1 may automatically
start work, a promptRequired result leaves s1 pending, an ambiguous s1 is
never resent, and proof for s2 removes only s2. Check both the raw queue
and the 1.0 compatibility mirror. Preserve the same outcomes after a cold
rebuild with the transcript cache absent.
