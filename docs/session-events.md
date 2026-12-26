# Session events and replay

Proposed for [#207](https://github.com/Phoenix-/gorynych/issues/207), 22 December 2026.
Baseline `ac617e1`. No wire, data or default changes in this RFC.

See the [output sufficiency matrix](session-event-sufficiency.md) for the
post-writer audit of ACP v2, ACP v1 compatibility and AHP 1.0 / 1.1.

See [history overlay and recovery](history-overlay.md) for the distinction
between retained observations and reconstructible native history.

## Decision

Give the conductor one interpretation of the retained transcript. Use it both on append
and on replay. A running agent can receive several inputs. Sending mail can change a
transcript without starting work. Neither message direction nor a new message ID is
sufficient evidence of a turn boundary.

Keep the [two faces](design.md#two-faces). The conductor owns execution and journal order.
ACP v1 and v2 project the same facts per connection. AHP remains an in-process ACP
client with its own reducer and reconnect log. It must see explicit boundaries too.
No adapter needs to implement AHP or read a journal.

The reconstruction target is the **retained transcript** per route and the evidence
for its turns. The mailbox owns pending delivery, the host owns current work and
pending requests, the overlay and harness own session attributes. Reattach and
reconcile these separately. Replaying a transcript never sends mail, runs a prompt,
answers an approval or emits a new report.

## Standards and compatibility

Use ACP's message upserts, content blocks, state vocabulary and extension rules.
The [checked-in schemas](acp-types.md) are v1.35.0 and v2.0.0-beta.5.
Upstream releases checked on 22 December were
[v1.39.1](https://github.com/agentclientprotocol/agent-client-protocol/releases/tag/schema-v1.39.1),
[v2.0.0-beta.9](https://github.com/agentclientprotocol/agent-client-protocol/releases/tag/schema-v2.0.0-beta.9)
and [AHP 1.1.0](https://github.com/microsoft/agent-host-protocol/releases/tag/spec/v1.1.0).
Target [AHP 1.0.0](ahp-face.md#version-and-library) and the pinned ACP schemas.
Upgrade dependencies separately. No new transport or public method is required.

## Facts and identity

These are logical records. A physical row can carry several ordered facts, as today's
prompt row already carries companion state. Keep the existing private
`_gorynychJournal` discriminator, reserve a new version (3) for the new semantics
and strip it before projection. Keep ACP payloads flat where possible for media
eviction and repair. Never trust a marker supplied by an adapter or client.
Service extensions on ACP belong in namespaced `_meta`.

| Fact | Required information for new writes | Meaning |
| --- | --- | --- |
| Turn started | route, turnId, cause, optional promptId and trigger message IDs | One foreground execution, including agent-initiated work without input |
| Message | route, messageId, kind, ordered content, origin, optional turnId | Whole known input, or ordered chunks for a stream. Session mail also records direction and known participants |
| Harness input | input attempt ID, execution or insertion reference, exact ordered blocks, dispatch evidence | One combined payload for native matching, including hidden redelivery attempts. Keep it private |
| Insertion | turnId, input message ID, evidence, optional idempotency key and ordered mailbox IDs | An input joined this execution. Keep the original host sequence when observed |
| State observed | route, ACP state and known details | Waiting, resumption and background changes can occur within one turn |
| Turn ended | route, turnId, source, known stop reason or error, prompt and host correlation if present | Close the matching execution once. Preserve the native history mark |
| Message link | local messageId, known remote view ID and participant | Patch an existing view without repeating content or starting work |
| Other updates | routed ACP payload and retained metadata | Preserve tools, thoughts, plans, terminal deltas, media and unknown compatible fields |

Allocate an opaque turnId once at admission to execution, before publishing the start.
Persist it with the first committed record and reuse it across host takeover. Scope
IDs to their owning session and routed child. Keep the journal incarnation for
cursor validation. A promptId correlates a request, a messageId names a transcript
view, a mailbox ID identifies a delivery, and host ID plus sequence identifies a
source update. None is a universal substitute for another. Preserve where a value
came from, including adapter IDs mapped to service IDs.

- Causes include client, mail, spawn, report and autonomous agent work. Retain the
  specific trigger (delegation, reply, coordinator batch, unread replay or assignment outcome) and
  concrete origin independently (including channel, live, terminal and notice).
  A queued prompt has no execution yet. A rejection before admission starts none.
- At most one foreground execution per route. Attach the start to its first known
  input in the same commit, or record a standalone start for autonomous work.
  Repeated running snapshots and running after requires_action keep the same ID.
  A client disconnect, unknown state or
  incomplete tail alone cannot close work. Preserve MarkPromptEndAsync's single
  terminal claim. On definitive host loss or service cancellation record cancelled
  with a service source, distinct from a native result. Later evidence can refine
  provenance without reopening or ending twice. Ignore a late end for another turn.
- Associate accepted steering before the owning end even on recovered host replay.
  Keep response and recovered evidence distinct. Intent, acknowledgement, insertion
  and subsequent agent work are different. Never infer consumption from an echo.
  Keep background work and unanswered async questions independent of foreground idle.

### Classify once at ingress

Extend JournalUpdateFormat.ModelReader and V1Reader. Reuse the origin and sender
rules in SessionMessageProjection for legacy service input. Preserve the original
v1 shape for rollback. Native subagents already emit whole session_message views
(see [CodexNativeSubagents](../src/Gorynych.Adapters.Codex/CodexNativeSubagents.cs)).
Do not reclassify those as mailbox delivery. Resolve direction relative to the
routed session and the accumulated participant fields, leaving it unknown if
ambiguous. Preserve localCommand and its draft behavior. A history rewrite notice
is a durable service annotation, never a harness input or a transient v2 notice.
Classify channel and live at ingress only with sender evidence.

### Batch identity and redelivery

Keep the exact ordered input blocks forwarded to the harness, including a pending
stop line when actually sent, apart from display text. A recorded intent before
dispatch cannot prove handoff. Record the final payload decision before sending
and reconcile acceptance separately. Do not recover individual letters by parsing
a formatted inbox envelope.

For a new batch with known constituents use the trace below. For an opaque or
historical combined input keep one view with the ordered mailbox IDs that are
actually known. Multiple outgoing views may point at that one recipientMessageId.
Omit senderMessageId and senderSessionId when no unique counterpart is known.
A service, outside agent or machine peer need not have a local sender journal.

HistoryCatchUp consumes the private combined payload. AHP and v1 without subagents
see one combined display input without hidden service blocks. SessionReader uses
that same view for legacy reads and individual views for capable reads. V2 implies
subagents (ClientConnection.cs:178). Both capable ACP paths get individual views
when available. Keep the sender's tool call and its outgoing message as distinct
facts, one for tool execution and one for navigation.

Unread redelivery can start another execution with the original references and
a fresh input attempt without duplicating visible bodies. Persist this second
hidden harness input with its unread prefix for ordered native matching. Preserve the existing
standalone start in Conductor.Mailbox.cs:1038. Do not count it as another letter.
For an ordinary prompt prefer companion start evidence over an extra v1 start
notification that could create a second visible turn.

## One trace, three views

Suppose A sends two items to B while B runs T for prompt P. B accepts them together
as input I. The host then requests approval, resumes, emits a tool call and ends T.

1. A records two outgoing views O1 and O2 when the mailbox accepts the sends.
   This says nothing about delivery. A's execution is unchanged.
2. B records incoming views B1 and B2 in mailbox order, linked to O1 and O2.
   One insertion binds I to T and both mailbox IDs. Retain the actual combined
   harness input for native matching when it differs from the displayed bodies.
   Each individual view has one counterpart. A later link patch on A points to B1
   or B2. A batch that starts idle work instead has one start with both triggers.
3. Waiting and running change activity. The tool belongs to T. Only the end closes
   P. A replay after the first link patch can apply the second independently.

| Observation | ACP v1 | ACP v2 | AHP 1.0.0 |
| --- | --- | --- | --- |
| Prompt begins | Existing prompt echo rules and promptId marks | Insertion response when accepted, running state for live work | One chat/turnStarted with the input |
| Autonomous start | Existing agentTurn mark | Running without a fabricated prompt | Agent-origin empty message |
| Mail | With subagents, session_message. Otherwise retain incoming user chunks and omit outgoing views | Session message upserts for authorized routes | Agent-origin input for incoming mail. Omit outgoing where no faithful representation exists |
| Accepted steer | Preserve steered metadata and owning prompt correlation | Insertion within current work | Complete the visible segment and open another for the inserted input |
| Stop | End mark and response to a pending request only | Live idle with known stop reason | Complete, cancel or error the active segment for that execution |

Both pinned ACP schemas support a whole `session_message` with a content array.
Use `senderMessageId` on incoming and `recipientMessageId` on outgoing.
Omit unknown links. Omitted fields survive a patch, explicit null clears them.
Preserve the different v1 replacement and v2 patch rules for metadata. Send no
private correlations across unauthorized routes. Preserve capability filtering,
prompt echo suppression and the v1 terminal fallback. Never replay RPC responses.

### AHP is a projection with its own turn boundaries

Today [ChatModel](../src/Gorynych.Service/Ahp/ChatModel.cs) consumes v1. Keep that
path and give the internal client execution identity, boundary and insertion
information in `_meta` on existing input and marker updates. For a batch expose
one combined input on that path. Carry a stable insertion ID and the original
origin. Do not feed both combined and individual views to one consumer.
Use standalone markers for starts without inputs. Legacy parsing stays available
until the conductor supplies these facts. No direct storage dependency.

Preserve [steering](ahp-face.md#chats) and existing client turn IDs. Map T to the
current visible segment, initially P, then the accepted queued message ID when
available or the stable insertion ID. Persist the correlation needed to replay
that choice. Deduplicate the optimistic local action against its echo. A late
acceptance after completion must not reopen execution. The AHP reducer cancels
open tools on segment completion, so test a tool spanning a steer explicitly.
Keep that presentation effect local. Never translate it into host cancellation.
AHP serverSeq, pending inputs, action timestamps and the replay window remain local.

## Consumer migration checklist

Paths below are relative to [the service](../src/Gorynych.Service). Line numbers
refer to the baseline. Move policy into shared queries over the normalized facts.
Keep wire parsing at the edges.

| Existing dependency | Replacement and invariant |
| --- | --- |
| JournalUpdateFormat.cs:26–75, SessionJournal.cs:130,265–275 | Decode once. Separate has transcript, has execution, inserted IDs and ended prompts. Preserve draft/list behavior for historical tool-only sessions |
| SessionFeed.cs:328–443,1786–1810 | Recover one accepted steer and its first position. AgentStepAfter still requires matching host, ordered step and completed boundary. Only a complete P7 interval without a step proves false. A trimmed journal, unknown step order or missing boundary yields unknown |
| Conductor.cs:4173, Conductor.ReportDelivery.cs:476,566 | Find the actual admitted input or report claim by stable ID and route. An outgoing view cannot satisfy a delivery lookup |
| SessionJournal.PromptReceipts.cs:32 | Preserve retained keyed input IDs and sidecar expiry rules independently of visible kind. A trimmed transcript cannot authorize a duplicate prompt |
| HistoryCatchUp.cs:171,314–376,493 | Match harness-facing input in order, preserving repeated identical text, marks, native IDs and synthetic envelope handling. Exclude outgoing and link patches |
| OutsideService.cs:205–295, SessionReader.cs:43,90,140 and Conductor.cs:6715 | Page logical messages under existing byte and thought limits. Preserve input/output pairing, route filtering and cursor meaning. No double display of batch members |
| SessionJournal.cs:1028,1236, JournalTerminalDelta.cs, ReplayTerminalBase.cs | Account for whole block arrays. Reconstruct terminal bases. Scope tool replacement to route and call lifetime, even on ID reuse |
| SessionFeed.cs:2026,2229–2253, SessionFeed.V2Subagents.cs, Conductor.cs:6782, V2ClientProjection.cs, SessionMessageProjection.cs | Project once for each connection during live, load and catch-up. Preserve child routing and history filters |
| SessionFeed.Replay.cs:162, SessionFeed.V2Subagents.cs:60–80 | Replace the two-part projection count heuristic with typed classification. Reset streamed content exactly once on full replay |
| Conductor.cs:1825–2109, Hosts/AdapterHost.cs, Conductor.Mailbox.cs:41–215 | Reconcile host cursors, recovered starts, terminal claims and unread checks. Replace the raw next-prompt test in SessionFeed.cs:368 before changing mail kind |
| Gorynych.Acp/Link/ResumableLink.cs:605–662 | Keep own prompt and steer echo suppression and pending request settlement on reconnect |
| Ahp/ChatModel.cs:308,453 | Consume explicit execution correlation. Keep visible segmentation inside AHP |
| UpstreamV2Session.cs, UpstreamV2SteerBuffer.cs, AcpUpdateConverters.cs | Keep native echo, chunk and ID translation rules at ingress. A wire discriminator here does not justify a journal query |

### Native history replacement

HistoryCatchUp.Rewritten now reserves explicit replay IDs before assigning display
IDs by text to ordinary prompts. It restores incoming mail and steering facts on
a unique ID and content match as described in the [protocol](service-protocol.md#history-made-outside-gorynych).
The following treatment of service-only records is still proposed. Retain the native sequence as authoritative for harness
content. Merge retained service-only facts separately on replacement, including
outgoing views and links, even after mailbox expiry. Preserve their order at
proven anchors. Keep unanchored service facts in original relative order in a
separate retained group immediately after the rewrite notice with unknown
interleaving. Deduplicate by fact identity across repeated replacements and
charge the group to the same entry and byte limits. Never assign them to the
current execution by proximity. Transfer origin, links and delivery evidence
only on verified identity, never on a recycled ID assigned by text matching.
Keep ambiguous evidence available for recovery without attaching it to fresh
native content. Preserve existing retention and deletion limits.

## Replay after moving a session

Keep three independent orders. Journal position orders committed transcript rows.
Host sequence orders a single host's stream for this session. Native history order
decides which shared answer anchors full catch-up. A delayed reply from an old
host can be last in the journal and earlier in native history. Never sort the
journal by host sequence or use that last arrival as proof of execution ownership.

[PR 231](https://github.com/Phoenix-/gorynych/pull/231) keeps the latest host
stamp in hostSeen and earlier hosts in otherHostSeen. Restore the greater of
the retained journal and overlay values **for each host**. Advance each cursor
atomically. A cursor can cover an unjournaled command list, so it cannot prove
acceptance, completion or a step after insertion. A clean shutdown can save
these extra cursors. A crash before that save can still replay such updates.

While retained, adjacent text blocks may collapse only within one source stream
with nondecreasing sequence, or when neither has a host stamp. Otherwise a single
row would erase evidence needed to resume a different host. Trimming and native
replacement can still discard a host's last row. Before a future storage cutover
test recovery across those operations and keep durable per-host checkpoints
separate from display retention. Retire a checkpoint only when its host can no
longer replay. Track the number of retained hosts in the storage experiment.

On full native replay prefer the furthest shared answer in native order when
late replies reorder the tail. Compare its entire retained prefix for partial
content. Preserve the distinct after-mark path, child route filtering and
compaction weaving. Neither identical text nor a later host cursor establishes
the identity of a new user input.

## Replay and crash boundaries

Use the same ordered reduction for live and replay. Publish committed transcript
facts only. Keep transient stream observations separate. A failed append cannot
advance a durable cursor. Serialize replay through a captured high-water mark with
attachment to the live tail. Rebuild upsert and terminal bases from preceding
records before projecting a suffix. Preserve hostSeq independently of journal position.

SessionMessageProjection now puts the v1 position on the content block only.
[ResumableLink](../src/Gorynych.Acp/Link/ResumableLink.cs) advances on receipt
of the marked update. A disconnect after the header repeats an idempotent patch
before sending the missing block. Completed page entries use whole messages.
ReadSnapshot checks strictly increasing physical positions. Never serialize
two rows at the same position to implement a projection.

For v1 keep the existing opaque position contract. One source position can yield
zero or several notifications. Prefer a single whole upsert. For a split projection
put the resumable mark only on the final part and retain the prior checkpoint until
then. A disconnect after an earlier append-only chunk can duplicate it on retry.
Require a proven idempotent replacement, a separate durable position per emitted
chunk, or a full transcript rebuild on that path before enabling the writer.
A batch send alone cannot guarantee atomic receipt. Hidden rows advance a scan
without publishing a premature mark. A load response may checkpoint the fully
processed prefix. Test the bridge as well as the service.

Keep v2's existing start replay, replay_complete and current snapshot ordering.
Do not replay past running states as current activity or expose v1 positions on v2.
Compare durable visible content, origins, order, links and completed outcomes where
represented, then compare current activity after host reconciliation. Exclude
transient notifications, wall times and protocol sequence numbers.

For local mail, persist the outgoing view ID and a pending publication obligation
in the mailbox admission transaction. With a shared transactional store the view
itself can commit there. Otherwise append idempotently and settle the obligation
after durable publication. Retry by mailbox ID, direction and owner incarnation.
Apply the same reconciliation to incoming publication and reverse links. Keep
deduplication evidence outside the trimmable transcript until settlement. Do not
resurrect deleted sessions or reappend already trimmed mail. A link can stay absent
for a remote peer or declined item. Never resend to a harness to repair a view.
An uncertain host result follows existing recovery rules. No distributed exactly-once
claim. Bound pending work with mailbox admission limits and apply backpressure
before accepting work that cannot be recorded.

## Historical data and rollback

[Storage](storage.md) already uses SQLite for the overlay, mailbox, report index
and UI. Journals and receipt sidecars remain files. A read-only local sample
(20 files spaced by modification time, first 500 rows each at most) found 7,356
unmarked rows, 50 without a populated position and 46 of 86 user chunks without
a promptId. These are counts of records, not independent prompts or a prevalence
estimate. No transcript content is needed in fixtures.

1. Normalize unmarked v1, early version 2 markers, companion state and insertion
   evidence, then version 3 per row. Preserve the existing position repair for
   missing values. Never renumber valid rows to insert a boundary. Coalesce a
   marked start and repeated blocks of the same prompt into one execution.
   A steer with its own promptId still joins the owner. Preserve ambiguous legacy
   blocks as such. Never synthesize proof of delivery, a peer link or a successful end.
2. Keep legacy grouping deterministic by route and retained source position for
   display only. Derived IDs expire with that journal incarnation. On Replace
   reset affected AHP transcript state and segment mappings, then rebuild from
   replay and reconcile pending work. For a trimmed prefix or imported native history allow an unknown
   start or end. Persist known IDs through replacement. Invalidate stale cursors
   when a rewrite changes the prefix. Preserve terminal bases, media eviction,
   entry and byte caps and receipt sidecars. Do not merge across a turn, route,
   insertion, distinct source evidence or link boundary.
3. Ship a reader release first. While writing v1, companion facts exist only in
   memory. Defer durable turnId, cause, trigger lists and hidden payloads to the
   new writer. Exercise them on fixtures first. Reject private markers at external
   ingress before persistence. Only unmarked stored records are legacy. Load
   validates every parsed marker before repairing the file, and the model reader
   rejects unknown or malformed versions independently. The default writer must
   preserve v1 bytes and
   round-trip mixed records through append, repair, replacement and compaction.
   Fail closed on an unsupported version before any rewrite. Preserve the original
   on corrupt or incomplete tails and use the existing lease and recovery path.
4. Only enable new writes once that reader is the installed rollback target.
   Verify downgrade, append and re-upgrade on copies, including a running older
   host. Disable new writes to roll back. An older binary without the reader is
   unsafe. Gate mailbox schema and pending publication recovery on the same
   compatibility floor before enabling outgoing mail. Keep old readers for cold
   sessions. No bulk rewrite on startup.

## Scrollback and search

Prioritize ACP v2 and AHP for new history features. Keep existing ACP v1
behavior where practical. Missing v1 support for paging or search does not
block either face. This priority leaves the on-disk v1 reader and the
rollback requirements above intact.

For #207 preserve the information needed to open a range of history. Archive
storage, indexing and client UI are follow-up work. Keep the active journal
bounded. Distinguish an older page available to read from a known gap in the
record. Both can occur in the same session. Never clear recovery uncertainty
just because more display history exists.

Use one read-only view of a route at a captured high-water mark for three
operations. These are service responsibilities, with no new wire methods
defined here.

- Read earlier turns, oldest first within a page. Restore terminal and patch
  bases before presenting the page. Honor byte limits even for a single large
  turn and mark any continuation explicitly.
- Open a bounded window around a search hit without loading intervening pages.
  Anchor by route, history generation and logical message identity, including
  the occurrence when an ID alone is ambiguous. A stale hit after Replace or
  eviction must never silently jump to a different message.
- Search the retained conversation, including unloaded pages. Start with
  literal substring matches in visible user, agent and session message text.
  Join chunks before matching. Apply route and visibility rules before
  producing snippets. Exclude hidden harness inputs, raw tool payloads and
  thoughts. Report gaps and incomplete scans.

Keep browsing independent of live replay and delivery cursors. For AHP use
[fetchTurns and turnsNextCursor](https://microsoft.github.io/agent-host-protocol/reference/chat.html)
for older pages. [ACP v2 replayFrom](https://agentclientprotocol.com/protocol/v2/session-setup)
replays forward. Check for standard support before negotiating an extension
with Zed for backward paging or search. Local find covers loaded entries only.

### First experiment

Scan JSONL directly on offline copies, with no index. Include long native
histories where available and measure decoding separately from client rendering.
Compare page and hit windows against full replay, including split messages,
repeated text, a missing prefix and a concurrent append. Measure time to first
hit, a full no-match scan, a jump near the beginning, cancellation latency,
bytes read and peak memory. A fast initial tail display alone says little
about the cost of searching the whole conversation.

For longer retention, try immutable JSONL segments of completed turns with
independent media limits. Verify the archive is durable before trimming the
active prefix. Test crash recovery at that boundary, replacement and deletion.
Existing gaps may remain. Add sparse offsets only if seeking is expensive,
and consider a rebuildable SQLite search index only if scans are too slow.
Neither optimization should gate the initial reader.

## Diagnostic rollout

Keep the default writer at v1. The [offline replay and shadow writing
guide](journal-replay.md) describes the optional capture used to check
versioned writes before switching the source of truth. A successful
comparison is evidence about the captured replay only. Authoritative reads
and recovery never switch automatically.

## Storage experiment and delivery

The [storage experiment](journal-storage-probe.md) supports keeping JSONL for
#207. The following criteria also apply to any future backend comparison.

Keep JSONL as the control. Compare it with tables in gorynych.db and a separate
journal database. A shared database can commit local mail atomically but competes
for the writer. A separate WAL isolates that load and retains the cross-store
recovery problem. Do not choose a backend from throughput alone.

On isolated copies, replay the same small, median, large, tool-heavy and media-heavy
sessions. Record sample sizes, machine, cold and warm runs, bytes read and written
(including WAL), peak space, allocation, p50/p95/p99 append and concurrent mailbox
latency, lock waits, time to first update and complete load, suffix replay and
compaction. Match durability settings and inject crashes around commit and checkpoint.
Reject a candidate on data loss, broken recovery or unbounded growth. Keep JSONL
unless repeatable measurements justify migration. Any backend cutover needs its
own import, disk budget, rollback and old-writer exclusion plan.

Deliver as independently reviewable changes, keeping the writer disabled through
the projection work.

Run the storage experiment independently of steps 1–3.

1. Synthetic compatibility fixtures and ingress filtering. Include
   [legacy turn tests](../tests/Gorynych.Tests/JournalTurnStateTests.cs),
   [insertion tests](../tests/Gorynych.Tests/JournalInsertionTests.cs) and
   [writer tests](../tests/Gorynych.Tests/JournalWriterCompatibilityTests.cs).
2. Shared decoder and reducer, then recovery, catch-up and history consumers.
3. Mixed v1/v2 watchers and AHP projection. Verify live against restart and replay
   after every prefix, including a split send, hidden row and repeated link patch.
4. Reader release, rollback rehearsal and separately gated writer. Exercise a
   partial tail, trim mid-turn, host takeover, native import, cancellation,
   late terminal, repeated text, child ID collision and media eviction.
5. Outgoing mail and links. Crash before and after each store write, retry, trim,
   delete and reopen. Check that the two-item trace has two paired views per side,
   one host insertion and one execution. Repeat with a declined item, a held
   recipient, a report and a spawn. Check the actual Zed and VS Code displays.

Keep JSONL through rollout. Exact byte encoding and any required bridge changes
remain open. This proposal authorizes no conversion of existing data.
