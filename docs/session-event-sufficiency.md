# Can we reconstruct each client's view?

See the [26 December native pipeline audit](native-pipeline-audit.md) for the
current implementation, pilot inventory and remaining switch criteria. The
matrix below describes the original baseline.

Design audit for [#207](https://github.com/Phoenix-/gorynych/issues/207), 24 December 2026.
Code baseline `cd4e840`, including the [writer switch](journal-replay.md).
Scope is output from Gorynych. This document proposes no client implementation,
wire extension, dependency upgrade or change to deployed storage.

**Verdict.** Keep native ACP v2 updates and enrich them with facts known to
the conductor. The existing journal can carry JSON payloads, but its writer,
readers and internal delivery path do not yet guarantee reconstructible history.
Two counterexamples are an accepted steer across an open tool and two parallel
spawns from the same parent. A perfect copy of the ACP stream can still lack
the information needed to resolve either case.

## Evidence and versions

| Consumer | Checked baseline | Implication |
|---|---|---|
| ACP v2 | [Local beta.5](../schema/acp/v2.0.0-beta.5/schema.json) and [released beta.9](https://github.com/agentclientprotocol/agent-client-protocol/blob/schema-v2.0.0-beta.9/schema/v2/schema.json), [lifecycle](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle) | Same 24 named `SessionUpdate` variants plus the open variant. Referenced types and lifecycle rules matter even when the discriminator set is unchanged. |
| ACP v1 | [Local v1.35.0](acp-types.md) and [service extensions](service-protocol.md) | Compatibility consumer, also the current in-process input to AHP. Validate the actual data exposed to that client. |
| AHP 1.0.0 | [Tagged chat contract](https://github.com/microsoft/agent-host-protocol/blob/spec/v1.0.0/docs/specification/chat-channel.md), [pinned packages](../src/Gorynych.Service/Gorynych.Service.csproj), [current face](ahp-face.md) | Only implemented AHP version here. Chat origin, turn-scoped tools and pending input already matter. |
| AHP 1.1.0 | [Tagged chat contract](https://github.com/microsoft/agent-host-protocol/blob/spec/v1.1.0/docs/specification/chat-channel.md), [release changes](https://github.com/microsoft/agent-host-protocol/releases/tag/spec/v1.1.0) | Additional output requirements and optional fidelity. Do not silently apply the newer queue reducer to 1.0. |

Compared the two ACP schemas and both tagged AHP chat documents. This is a
source audit. The fixtures below still need to run against real producers and
the corresponding reducers. The scope is retained conversation, relationships
and current session state. It excludes unrelated host channels such as TCP.

## What survives a restart

1. **Journal** owns retained events, their order, route, identities and known
   causal links. Retain the original payload semantics, including ordered
   blocks, absent vs null, patches, replacement snapshots and unknown fields.
   Record service decisions at the point where they become known.
2. **Session store and mailbox** own durable topology, spawn operations,
   assignments and delivery evidence. Persist stable join keys on both sides.
   A trimmed transcript must not orphan the session tree.
3. **Host and harness** own live resources, pending interactions and current
   native attributes. Reconcile on attach. A historical running observation
   cannot establish liveness after disconnect. Expose uncertainty until confirmed.
4. **Each face** owns negotiated capabilities, presentation grouping, client
   IDs, action sequences and reconnect windows. Persist any mapping needed to
   reproduce a committed view or correlate a delayed acknowledgement. Never
   replay an external side effect to rebuild a view.

Use the [session events RFC](session-events.md#facts-and-identity) for logical
records and its proposed private version 3 for incompatible semantics. A new
physical database is unnecessary on this evidence. Whether existing readers
can safely process each new row still needs validation. Keep legacy rows
readable and distinguish absent evidence from a negative result.

## Cold restart experiment and storage decision

[NativeColdCacheLossSeparatesReplayFromSteerSettlement](../tests/Gorynych.Tests/ClientV2FaceTests.ColdCache.cs)
uses scripted ACP v2 peers under the Claude and Codex adapter names.
Each starts with a running tool, accepts one keyed Steer, announces a native
child and reports idle with Monitor still listed. Each stopped fixture is
copied three times. Every restart uses a fresh host connection, conductor
and cursorless v2 client. The peer deliberately omits the Steer from
replay and sends the child transcript after the root replay marker.
This tests conductor behavior for those inputs. It does not measure the
frequency of missing history in either real harness.

The fixture uses SQLite backup for gorynych.db and any retained capture,
copies the other fixture files including prompt receipts, and never invokes
SessionJournal.Delete. Full loss excludes the journal and shadow trees
except prompt receipts and clears both host-sequence fields on all records.
There is no managed spawn, peer mail or pending report in this fixture.
Their recovery requires separate evidence.

| Copy | Native checkpoint after resume | Monitor on client | Steer in journal | Explicit same-key retry |
| --- | --- | --- | --- | --- |
| All files retained | Old connection only | Idle, watch listed | Present | Original ID, injected |
| Empty capture, journal retained | Absent | Idle, watch listed | Present | Original ID, injected |
| Empty capture and no journal history | Absent | Idle, watch listed | Absent | Original ID, injected |

All six restarts delivered the announcement, child message, one child
replay marker and a current child snapshot, in that order. The next live
child state reached the client without duplicating the idle snapshot.
Child controls were withheld and the announcement created no SpawnOrigin.
The original experiment lost the Claude child on the compatibility path
even with a warm journal. This was a routing restriction, not cache loss.

All six restarts produced one upstream resume each. Neither recovery nor
the subsequent explicit retry issued any additional prompt or Steer. These
are counts at the scripted adapter boundary. The original insertion was
acknowledged, the sidecar survived, and the retry was inside the receipt
window. No claim follows for a lost sidecar, pending acceptance or expiry.
See [receipt retention](../src/Gorynych.Service/SessionJournal.PromptReceipts.cs).

| Fact | Evidence after full loss | ACP v2 and AHP output decision |
| --- | --- | --- |
| Current work | New root tool update and explicit background list | Show observed Monitor independently of idle. Keep a prior connection's state historical. No inferred owning AHP turn |
| Native child | Both native streams retain the child route and historical message. Both now forward the child transcript and current state to the client | Route by explicit announcement. The [adapter](../src/Gorynych.Service/UpstreamV2Adapter.cs) and conductor share the negotiated v2 policy. Neither provider supplied a spawning tool ID. Leave AHP tool origin unknown |
| Steer acknowledgement | Surviving receipt maps the retry to the original ID and disposition | Deduplicate the operation. The receipt alone cannot reproduce text, author, insertion position or execution. Do not fabricate a new visible message |
| Pending order and consumption | Neither replay nor one receipt proves the queue or its order | Keep submission IDs, order, kind and consumption evidence for both the 1.0 steering slot and the 1.1 ordered queue |
| Completeness | Root marker precedes child history. Strict pull returns Gap on every copy | No checkpoint advancement or base installation. A current observation cannot certify the preceding interval |

**Decision.** Keep current observations, recoverable transcript and durable
coordination facts separate. Capture can be absent for this current-state
read. The journal still holds evidence missing from the harness. Before
making it disposable, retain the required provenance and ordered insertion
links independently. Keep receipts, route identity, explicit spawn origins
and unsettled operations outside cache eviction. A fresh route may publish
its observed state after its referenced entities are known. Missing
background data stays unknown. Never merge histories by matching text,
derive a spawn edge from a concurrent tool, or replay a command to fill a gap.

## Output matrix

Each row describes the minimum information to preserve for that view. **Gap**
means a known loss or missing guarantee. **Partial** means evidence exists
for some paths. **Live** requires reconciliation. **Face** is projection policy.
The AHP column covers both versions unless the following table overrides it.
An AHP rendering choice is not a requirement to add a matching ACP event.

| Fact and owner | ACP v2 output | ACP v1 compatibility | AHP 1.0 and 1.1 output | Current assessment |
|---|---|---|---|---|
| Route and order, journal | Scope IDs by session and child route. Keep entity order across replay and live tail | One ordered projection per route | Stable session/chat identity, ordered parts and tools | Partial. Keep journal incarnation, position, host generation and sequence distinct from native cursor and AHP server sequence |
| Execution, conductor | Foreground state, stop reason, error, autonomous starts and repeated state | Prompt correlation and explicit start/end marks | Open one visible turn when appropriate, complete, cancel or error the correct segment | Gap. Persist execution ID, cause and terminal claim independent of prompt/message IDs. Idle alone cannot prove success |
| Accepted input, conductor and mailbox | User upsert/chunks, native message ID and insertion evidence | One visible combined input for a batch, hidden retries suppressed | Match optimistic input and queued ID, preserve author and avoid duplicate turns | Partial. Keep ordered source IDs, submission, dispatch, insertion, acknowledgement and evidence source distinct |
| Steering while a tool runs, conductor | Preserve the running execution and tool identity | Steer marker, original prompt and accepted message | A visible segment may change within one execution. Completing a segment can close open tools in the reducer | Gap. Keep execution-to-insertion and tool-to-execution links. A UI cancellation must never become a host cancellation |
| Messages and reasoning, journal | `user_message`, `agent_message`, `agent_thought`, `user_message_chunk`, `agent_message_chunk`, `agent_thought_chunk`, IDs, origin, content and replacements | Ordered chunks with stable correspondence | Input, markdown and reasoning parts, attachments, stable part IDs | Gap. Full upserts can be split or suppressed at ingress. Preserve corrections, interleaving and adjacency |
| Peer mail, mailbox and journal | `session_message` and `session_message_chunk`, sender, recipient and both view IDs | One combined delivered view with source metadata | Sender links and one display insertion for the batch | Partial. Patch late links in place. Sending mail does not start a turn |
| Tools, journal | `tool_call_update`, `tool_call_content_chunk`, capabilities, raw input/output, locations, ordered content and exact status | Initial call then updates, accumulate content only for this reader | Start, ready, confirmation, result and final status under the correct turn | Gap. Ingress currently bounds accumulated tool content to 128 items. Preserve deltas, snapshots, arguments, result and lifecycle separately |
| Permissions and forms, host | Reissue only live interactions with subject, options, IDs and capabilities | Existing request and withdrawal paths | Pending confirmations, input requests, withdrawal, prior decisions where known | Live. Persist visible outcome and correlation where available. Never reconstruct an actionable request from history |
| Terminals, journal and host | `terminal_update`, `terminal_output_chunk`, ID, command, cwd, size, bytes, replacement base, capabilities and exit status | Terminal extension or text fallback | Tool result or terminal reference where supported. Current face displays a text reference | Gap. Preserve independent terminal and tool IDs and their link. A completed Bash call can leave a running terminal |
| Background, host | `state_update.background` on every reporting snapshot. Announce each entity first. Send outcome before removal on exit | Complete and known-partial activity reported separately | Keep idle chat and ongoing work distinct. No implied new turn or automation | Gap. The v2 filter drops all terminals. Unknown, partial and confirmed empty differ. Moving to foreground is not exit |
| Native subagents, journal and host | `subagent_update`, owner route, child state and tool content referencing a session when supplied | Routed child projection or supported fallback | Tool origin plus forward result only with consistent provenance | Partial. A child announcement alone does not identify a spawning call. Preserve explicit links and availability separately |
| Gorynych children, session store | Independent session with parent metadata | Same parent link | Child chat origin and parent tool result referencing the child's chat URI | Gap. Parent and assignment survive. Original tool and execution links are not guaranteed. See below |
| Plans and compaction, journal | `plan_update`, `plan_removed`, `compaction_update`, `compaction_summary_chunk`, IDs, status, content and error | Best available plan and summary representation | Activity or retained summary where supported | Gap. Markdown plans and deletion are flattened. The client history allowlist omits summary chunks |
| Diffs, resources and media, journal and content store | Original block type, path, before/after or patch, resource URI, MIME and retrievable bytes where retained | Compatible diff/text fallback | File edit, resource or attachment when evidence permits | Partial. Preserve missing base vs empty file and eviction vs deletion. Never manufacture an approved edit from text |
| Session metadata, harness and overlay | `session_info_update`, `config_option_update`, `available_commands_update`, explicit clears | Session info, modes, options and commands | Title, archive, interactivity, models, configuration, completions | Live. Retain effective provider and model at the relevant event if historical attribution is needed |
| Usage and notices, harness | `usage_update`, `notice`, scope, severity and cost units | Compatible usage and notices | Turn usage or informational output only if attributable | Partial. Cumulative session cost is not turn cost. Beta.9 permits partial and null usage fields |
| Replay and extensions, conductor | `replay_complete`, current state, then resume completion per protocol. Preserve safe unknown payloads | Existing replay boundary and cursor semantics | Snapshot and subsequent actions without duplicate effects | Gap. Rebuild synchronization per connection. Keep private storage markers off the wire. Audit unknown kinds before dropping them |

## What changes between consumers

| Topic | AHP 1.0 | AHP 1.1 | Consequence for shared facts |
|---|---|---|---|
| Pending messages | The pinned implementation uses queued entries and a single steering slot | Ordered `queuedMessages` with kind per ID, default queued. Latest steer mirrored in the deprecated slot | Preserve every submission ID, kind, order and individual disposition. Replacing the display slot cannot prove delivery. Keep unsent client drafts face-local |
| Consumption | The existing face removes an injected steer and may open a presentation turn using its ID | Remove exactly the consumed ID or use `turnStarted.queuedMessageId`. A later steer cannot consume its predecessor | Keep the relationship between submission, provider evidence and visible insertion. A batch can acknowledge several submissions independently |
| Worker chat | Tool origin identifies the spawning chat and tool. The matching result links forward | Same invariant | Preserve one proven relationship with enough information to project both ends |
| Provider and config | Session provider and session-level configuration in the pinned face | Negotiated multiple providers, per-chat mutable values and possibly a chat-specific schema. A move can change relative provider representation | Resolve provider from the actual chat. Keep provider, model, vendor and user-facing name distinct. Keep current config with its owner |
| Reasoning | Preserve ordered reasoning parts | Optional start and duration for each contiguous reasoning run | Retain producer timing and part boundaries if available. Journal write time cannot reconstruct duration |
| Tool result | Preserve result blocks and tool metadata | Optional `resultMetadata` for MCP result `_meta` | Preserve permitted result metadata separately from invocation and host metadata, subject to visibility rules. Missing producer data stays absent |
| Other optional details | Existing title, cwd, changes and resource data | Initial chat title, host path style, changeset activity/nonces, resource ranges and chat moves | Use authoritative paths and resource versions. Transport windows, frames, nonces and client URI allocation belong to the serving layer |

The [automation run channel](https://github.com/microsoft/agent-host-protocol/blob/spec/v1.1.0/docs/specification/automation-run-channel.md)
models an actual automation. A background watcher or several turns do not
establish that relationship. Fork and side-chat origins likewise require
explicit source chat and turn provenance. Do not infer either from a parent ID.

The ACP schema comparison also found session options and title capabilities
and initial config on new/resume in beta.9. These affect the effective session
snapshot. A beta.5 reader that expects both usage counters cannot safely treat
an omitted counter as zero. Check the [beta.9 release notes](https://github.com/agentclientprotocol/agent-client-protocol/releases/tag/schema-v2.0.0-beta.9)
for replay ordering, unavailable session references and background removal.

## Where information disappears

| Boundary | Evidence in this checkout | Design consequence |
|---|---|---|
| Adapter to host | [UpstreamV2Session](../src/Gorynych.Service/UpstreamV2Session.cs#L170) buffers whole messages, projects foreground state and [converts terminal, plan and tool updates](../src/Gorynych.Service/UpstreamV2Session.cs#L318) | Capture native facts before compatibility conversion. Retain echo suppression, origin reconciliation and routing as explicit conductor decisions |
| Journal write and read | [AppendCore](../src/Gorynych.Service/SessionJournal.cs#L204) normalizes even when writing v2. [Writer](../src/Gorynych.Service/JournalUpdateFormat.cs#L127) calls the [v1 converter](../src/Gorynych.Service/AcpUpdateConverters.cs#L8) | Separate native patches from legacy snapshots. Do not apply snapshot-to-patch conversion twice. Audit trim, media, history classification and recovery before accepting new kinds |
| Client emission | [V2ClientProjection](../src/Gorynych.Service/V2ClientProjection.cs#L12) gates kinds. [SessionFeed](../src/Gorynych.Service/SessionFeed.cs#L2269) emits terminals but [FilterV2Background](../src/Gorynych.Service/SessionFeed.V2Subagents.cs#L29) excludes them unconditionally, also on [replay](../src/Gorynych.Service/SessionFeed.Replay.cs#L294) | Ensure references are resolvable for each connection, including resume without history. A valid journal alone cannot fix this |
| Internal AHP input | [ChatModel](../src/Gorynych.Service/Ahp/ChatModel.cs) consumes a v1 view. [Pending handling](../src/Gorynych.Service/Ahp/AhpFace.Work.cs#L556) uses the pinned reducer | Test what crosses this boundary. Pass shared execution and insertion facts through the internal projection or expose a lossless model view. Keep the reducer independent of storage |

### The spawn join

For native subagents, look for a `tool_call_update` whose content references
the child's session. Preserve the reference and the parent route. Verify
creation semantics before treating a reference as proof of creation.
For Gorynych's MCP `spawn_session`, the [peer request](../src/Gorynych.Service/PeersServer.cs#L425)
carries no guaranteed ACP tool ID. [CommitSpawnAssignment](../src/Gorynych.Service/SessionStore.cs#L296)
records parent and assignment. The optional [approval call](../src/Gorynych.Service/Conductor.cs#L5648)
has a separate identity. Neither the approval nor an MCP transport request ID
can substitute for the harness call ID.

Persist the service operation identity, parent route, execution when known,
outcome, created child and assignment if present. Reuse an existing durable
key if its lifetime covers the operation. Join a native tool ID only with
explicit evidence, for example an unambiguous structured result associated
with that call and child. Record the evidence source. Allow a late join
without duplicating the child. Never pair by time, title or nearest open turn.
Test whether each harness exposes that result before promising native linkage.

**Observed on 24 December.** A read-only sample of recent primary journals on
two machines found completed calls with a `toolu_` ID and JSON text in
`content[0].content.text` containing both `session_id` and `assignment_id`.
The named children's journals existed. Other candidate rows matching the
same text search did not decode this way. This establishes a possible join,
not universal coverage. Validate the tool identity, successful result, parent,
child and assignment against the service record before accepting the link.
An arbitrary transcript mention or a matching filename is insufficient.

When proof is unavailable, preserve the known parent. The current
[derived ID](../src/Gorynych.Service/Ahp/AhpFace.cs#L459) and
[presentation card](../src/Gorynych.Service/Ahp/ChatModel.cs#L218)
can remain a deterministic fallback. Keep both AHP ends consistent and
never persist that card as an observed native call. A stronger product
requirement of zero synthetic cards needs producer support or a different
presentation for unlinked children.

## Acceptance evidence before changing the pipeline

Capture the producer stream, conductor decisions, retained records and
consumer-visible outputs separately. Compare the same retained interval live,
after a cold read, after host takeover and on a second connection joining
mid-stream. Compare semantic identities and outcomes, allowing different
chunking, legacy fallbacks and face-local sequence numbers.

| Fixture | Required observation |
|---|---|
| Two identical parallel spawns, reversed results, one approval, retry and an unlinked historical child | Each proven call points to the right child in both directions. No inferred ID for the unlinked child. No second spawn on replay |
| Native child and grandchild, reused tool ID on another route, unavailable child after trim | Preserve depth, ownership and surviving evidence. No cross-route association or invented live child |
| Two steers during an open tool, one delayed acknowledgement after idle, one uncertain delivery | One execution, stable per-input disposition, no tool cancellation at the host. Compare 1.0 singleton and 1.1 ordered queue independently |
| Two letters in one insertion, late sender link, hidden redelivery, autonomous start | Exactly one visible combined input where required, two source identities, no extra execution from a link or retry |
| Two background shells after Bash completion, resume without history, output replacement, foreground wait, exit | Announce terminals before references, retain two IDs while idle, distinguish foreground transfer from exit, deliver exit before removal. Unknown never becomes an empty list |
| Whole message correction, interleaved reasoning, 129 tool content chunks, plan deletion and compaction summary | No duplicated blocks, missing suffix, invented plan or timing. Validate post-compaction replay and an explicit gap where retention removed the base |
| Pending approval during handoff, denial, tool failure, late native end and service cancellation | Actionability comes from the current host. One execution end, provenance preserved, no repeated decision |
| Partial usage, cleared metadata, provider changes across chats, missing media, unknown update | No fabricated zero, inherited provider error, private marker leak or claim of available bytes after eviction |

Run mixed legacy/native history through the same checks. The
[paired journal diagnostics](journal-replay.md) compare against the existing
v1 representation. They cannot detect information lost before both writers.
The first decision gate is evidence for tool-to-child correlation and
insertion-to-execution correlation from each supported producer. Classify
unavailable facts explicitly before committing to a storage migration.
