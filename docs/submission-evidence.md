# Which input facts must survive cache loss? (#207)

Design and characterization tests for the [submission rules](acp-v2.md#when-a-submission-may-start-work-207).
No production migration or rollout. The deciding question is who still owes the
caller a result. While Gorynych alone owes delivery, it needs the actual
input. After a proven transfer it may need only identities and evidence,
provided the new owner can also supply any content still promised to clients.

## Delivery belongs to the logical submitter

An inserted message enters the shared session history once. Delivery status,
uncertainty, retries and dismissal belong to the logical initiator of that
submission. Return status through the originating client or agent session.
Reconnecting can replace a transport without changing the initiator. A new
observer of the same conversation does not acquire another submitter's
pending list, acknowledgements or dismissal rights. When the initiator
cannot be established, do not infer it from text, timing, a new connection
or the active viewer.

This is a routing requirement for future faces. The dialogue checkpoint
stores shared history and binding evidence only. UI selection and delivery
notifications remain deferred. Dismissing an item cannot retract its shared
history, authorize another send or prove provider consumption.

## Two different failures

[PendingInputAcrossFaceReplacement](../tests/Gorynych.Tests/AhpFaceTests.ColdQueue.cs)
uses the AHP 1.0 WebSocket face and a scripted producer with steering
disabled. Another client holds a turn open. Set steer s1, queue q1, edit q1,
then set steer s2 with the same text as s1. A new observer sees s2 in the
single steering slot and the edited q1. Replace only the face. The active
turn survives, but neither pending entry is visible. The producer still
has just the one active request. A transcript rebuild cannot supply input
the producer never received.

[IdenticalSteersKeepDistinctReceiptsAcrossPartialColdReplay](../tests/Gorynych.Tests/ClientV2FaceTests.ColdSteers.cs)
exercises the internal keyed insert-only path through Conductor with a
scripted ACP v2 upstream. With a tool open, s1 returns injected and
native-1. The host dies after receiving identical text under key s2 and
before replying. The test makes cold copies with session records and
receipt sidecars, clearing host cursors and omitting journals and native
capture. Do not call SessionJournal.Delete to simulate eviction. It deletes
receipts too.

For each of the Claude and Codex adapter paths and each journal writer,
resume with exactly one user row bearing native-1, native-2 or an unrelated
ID. In all twelve rebuilds the observer sees the native ID and the journal
lacks steering attribution. Explicit retries in reverse order return
Uncertain for s2 and Injected for s1 with their respective original service
IDs. There are zero further inserts and zero prompts. The reader matches
s1 only for native-1 and leaves consumption unknown. Six additional
rebuilds omit capability negotiation while the adapter still sends an ID.
None of those IDs establish a match.

The pending-input loss remains a baseline for Coordination.
The [mixed live scenario](session-runtime.md#mixed-steering-and-queued-input)
separately exercises delayed answers and the right to start work.

## Minimum durable obligations

| Owner and boundary | Required facts | Release condition |
| --- | --- | --- |
| Coordination accepts hosted pending input | Local root and immediate chat identity including incarnation where needed, verified actor, pending ID, kind, order, revision, exact payload with usable attachment references and submission options | Explicit removal before dispatch, or proven transfer with remaining presentation needs covered |
| Dispatch authority claims a revision before sending | Immutable submission identity, revision, recipient, ordinary or insert-only operation, retry digest if supplied, service message ID and outcome | Resolve the attempt and retain deduplication through the promised retry window |
| Runtime observes insertion | Correlated service and native message IDs scoped to the producer session, evidence source and execution only when proven | Retain links for outstanding obligations and any promised historical attribution |
| Coordination settles a revision | Correlated consumption, explicit drop or other definitive disposition, with evidence for the decision | Release settled content when remaining retry and presentation obligations allow |

Keep unsent client drafts outside this boundary. A transparent ACP request
needs no second service queue when its producer owns retries. Mail,
reports and spawn provenance keep their existing owners.

### Editing and dispatch

Persist accepted state before acknowledging it. Bound count and bytes and
reject overflow before acceptance. Identical upserts are harmless. An edit
replaces the payload in place and advances its revision. Store only the
current editable revision. Apply kind changes and reorders atomically.
Preserve raw pending order and any independent information needed for the
latest-steer compatibility view. Reordering alone cannot establish recency.

Claim the exact revision by compare-and-swap before external I/O. Freeze
edits and removal while the outcome is uncertain. Only proof of no insertion
such as promptRequired permits returning that steer to editable pending
state. Idle may select q1 in the target design. It never promotes s1 or s2.
A late answer must match the claimed revision. Reconnect and rebuilding a
view must issue no commands.

### Native steering correlation

After negotiating `gorynych/steeringMessageId` during ACP v2 initialization,
the bridge can retain the upstream ID for keyed insert-only calls. The
conductor sets the same key to true in request `_meta` on the private link.
The bridge removes that flag before forwarding and only retains an ID on
a negotiated injected response. Public steering results stay unchanged.

The receipt records adapter, session ID and native message ID alongside
the service message ID and optional [execution at dispatch](session-runtime.md#execution-at-dispatch).
These facts are independent. An adapter may acknowledge a steer during
work that the service did not start.

`ReadSteerEvidence` reads one receipt snapshot per batch of root user
messages and chunks. It ignores other routes and ambiguous IDs. It never
refreshes retention, rewrites replay or settles a pending operation.
Use it only within the original session identity and receipt lifetime.

`TryRecordSteerConsumption` accepts a separate trusted observation with
a source and evidence ID for one matching service and native identity.
A repeat is harmless. Conflicts cannot overwrite an existing fact.
Only tests supply that observation today. Neither adapter provides a
consumption event on this path. An absent observation remains unknown.

### One authority per retry

[Existing receipts](../src/Gorynych.Service/SessionJournal.PromptReceipts.cs)
store messageId, state and updatedAt. Ordinary prompt digests and steer:
prefixed digests occupy separate namespaces. For keyed insert-only calls,
Pending after an ambiguous failure stays unknown. Handed records successful
injection and publication. Neither state proves consumption. The 24-hour
receipt policy and retained journal references bound what retries can rely
on. A missing or expired receipt cannot prove that a send never occurred.

Keep the existing authority for existing operations. Before connecting a
hosted queue, either commit its claim and retry decision together or make
recovery reconcile them by immutable claim identity before any send. Two
independent writes to SQLite and a sidecar cannot promise exactly-once
dispatch across a crash.

### Recovery gate

Exercise s1, edited q1 and s2 across face and service restarts, including
crashes on each side of the dispatch claim, lost replies and late evidence
after idle. Check the raw order and compatibility view. Only q1 may start
new work automatically. Proof of consumption for s2 settles only s2.
Never infer a join from text, proximity, timestamps, idle or a missing
replay row. Journal trim and Replace cannot settle pending work.

## SQLite experiment

[SqliteInputQueue](../src/Gorynych.Service/SqliteInputQueue.cs) is an internal
storage experiment. Only tests instantiate it. Opening the queue explicitly
creates hosted_inputs in the supplied service database. The
[opt-in local ACP v2 path](session-runtime.md#local-acp-v2-pending-steering)
uses it for text Steers. Existing prompt receipts remain independent.

The caller supplies the authorized local root, immediate session, stable
incarnation and actor. The envelope is opaque UTF-8. Its owner must include
all options and keep referenced attachments usable. The database allocates
a revision on each content or kind change. The last committed steering
revision supplies the compatibility mirror only while visible. Set with
no expected revision creates an entry or returns an identical existing one.
Only TryClaim can authorize dispatch, even if Set or Read returns a claim.

Each write uses one immediate SQLite transaction. A successful claim
binds a service message ID and attempt token before external I/O. It
reserves the optional digest within the chat and operation. An unresolved
queued claim blocks other queued starts. Steering uses a separate operation.
PromptRequired releases only the matching steering attempt. A subsequent
claim must present RetryAfter from the refreshed entry. A delayed response
for the previous attempt cannot settle its successor.

The queue accepts trusted evidence keyed by attempt. Handed keeps the payload unless explicitly dismissed.
Consumed or Dropped releases it and retains a receipt for the existing
24-hour window. A late handoff can fill a missing native ID without reopening
the entry. The pending ID stays reserved for the receipt lifetime. Unknown
attempts never expire automatically. Reads exclude expired receipts and the
next write prunes them.

[Hosted retention](hosted-input-retention.md) describes the separate global
and per-incarnation limits for visible payloads and reserved receipts,
the durable dismissal of unresolved Steers, and explicit retirement.
Only the internal storage API implements these operations. The owner must
authorize dismissal and drain work before permanent retirement.

[Storage tests](../tests/Gorynych.Tests/SqliteInputQueueTests.cs) use a
SQLite backup without transcripts, two independent writers, a simulated
clock and trigger failures after updates. They exercise database recovery
boundaries. The face replacement test above still demonstrates the existing
loss until the queue is connected.

### Runtime dispatch experiment

[TryDispatchHostedAsync](../src/Gorynych.Service/Conductor.HostedInput.cs)
is an internal entry point exercised by tests only. It accepts a revision
and an authorized actor from the owner of the chat incarnation. It requires
an attached v2 client on an open, writable root session. For this experiment
the stored envelope is ACP prompt JSON with only `sessionId` and an ordered
`prompt` array. The caller supplies the client request sequence for cancellation.
Child routing, additional options, attachment retention and scheduling remain
the future face's responsibility.

Runtime reads and validates the stored input before attempting the SQLite
claim. Only a fresh winner can use the generated `ServiceMessageId` and
`Attempt`. The two submission paths share this single retry authority.
Neither calls `ReservePromptReceipt`. Standalone keyed requests still use
their own sidecar. A caller must keep an operation on its original path.

| Operation | Handoff evidence | Recovery |
| --- | --- | --- |
| Queued | The v2 prompt path reports a successful write to the agent link. The service records Handed outside the forwarding callback. A confirmed pre-write cancellation reported by the insertion callback records Dropped. | A queued journal row alone proves no handoff. A claim left without settlement blocks another queued start. |
| Steering | The insert-only path reports injection and publishes the message. Record Handed with the negotiated native ID when available. | A definite refusal or pre-write failure releases this attempt through PromptRequired. The next attempt must present the refreshed RetryAfter. No fallback prompt runs. |

A process loss after claim or a failed SQLite settlement can leave Claimed
even if the producer already received the input. Preserve the payload and
attempt for reconciliation. Reopening the queue never authorizes a resend.
Do not infer consumption from Handed, idle or a matching journal entry.
The experiment does not yet persist a separate dispatch execution ID in
the queue or collect producer consumption events. Handed queued entries
therefore remain outstanding until explicit terminal evidence arrives.

[Host integration tests](../tests/Gorynych.Tests/ClientV2FaceTests.HostedInput.cs)
use an edited prompt and a two-block steer, reject stale revisions and
attempts, and reopen the database after service and host replacement.
They cover a successful response, a lost response and a SQLite trigger
aborting settlement after publication. All three scenarios check native
request counts, service message IDs and absence of prompt sidecars.

## AHP and Runtime restart experiment

[HostedQueueSurvivesFaceAndColdServiceRestart](../tests/Gorynych.Tests/AhpFaceTests.HostedQueue.cs)
connects a Microsoft AHP 1.0 WebSocket client to a passive test face.
An internal option supplies the fixture. The ordinary face continues to
use its existing queue. The test persists the serialized pending action
before echoing it and replays it through the package reducer on load.
Only the latest steering entry fits in the 1.0 snapshot. Raw order still
contains s1, edited q1 and s2. The two steers have identical text.

An explicit test driver claims s1 and sends the stored input through
Conductor.InsertMessageAsync with promptRequired and the reserved service
message ID. It uses no second prompt receipt. Three runs separate the
following boundaries.

| Observation | Durable state for s1 after recovery |
| --- | --- |
| Injection followed by a committed handoff | Handed |
| Injection observed by Runtime, reply deliberately withheld from storage | Claimed |
| Scripted adapter reports an unknown outcome | Claimed |

Each run replaces the face while another client holds a turn open. Then
it completes the turn, disposes the service and starts a fresh Conductor
on a SQLite backup without transcripts, native capture or host cursors.
The scripted producer retains its native history. Both reconnects recover
the edited queue and steering mirror. Neither reconnect starts work.
The driver cannot claim s1 again or take s2 as a queued prompt. It
explicitly claims q1 and calls Conductor.PromptAsync using the attached
face client. The journal contains the reserved message ID and edited
text. Total producer traffic is one steer and three prompts (setup,
original work and edited q1).

This establishes recovery for one actor, a fixed chat incarnation and
text input. The fixture runs synchronous storage under the face gate,
rejects removals and reordering, and delegates scheduling to the test.
It does not emulate a process kill, test provider consumption or decide
when a handed entry should disappear. Production integration still needs
ordered I/O outside the face gate, verified actor and route identity,
model and attachment handling, live reconciliation and consumption
evidence. The experiment gives no authority to retry a recovered claim.

## What can settle a pending entry?

The [ACP v2 prompt lifecycle](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle)
defines acceptance at conversation insertion. The [AHP 1.1 pending message rules](https://github.com/microsoft/agent-host-protocol/blob/spec/v1.1.0/docs/specification/chat-channel.md#pending-message-consumption)
give the scheduler and the steering provider different responsibilities.
Consumed in this database means the pending obligation has been discharged.
Inspect the proof before interpreting what was observed.

| Proof | Trusted caller must establish | What it permits |
| --- | --- | --- |
| QueuedTurn | The scheduler started this queued ID in the identified presentation turn. The experiment also requires handoff for that attempt. | Retire that queue entry. The turn alone makes no claim about model context. |
| ProviderConsumption | Runtime received an explicit per-input provider observation and bound it to this chat incarnation, attempt and service message. | Retire only that steering revision, even if the insertion reply is still missing. |

The provider receipt ID must identify an individual consumption within
the chat. A shared batch or execution ID cannot serve as that receipt.
Storage rejects reuse of a retained proof on another revision of the
same chat. It checks any supplied native ID against the known binding.
The caller is responsible for authenticating the evidence. These internal
methods define no new ACP or AHP messages.

The proof and release of the payload commit in one transaction. Repeating
a proof does not extend the receipt window. Expiry cascades to its proof.
An older consumed receipt without a proof remains unclassified. Neither
replaying the old attempt nor reusing its pending ID settles a new claim.

In the restart test the driver assigns q1 a prompt ID, checks the actual
handoff signal and the journaled service message and prompt IDs, then
records its queued turn. This tests the scheduler side of the contract.
It does not emit a live AHP 1.1 turnStarted action. Both steers remain
pending through the later prompt and its completion. A synthetic provider
receipt for s1 then leaves s2 visible after replacing the face again.

No current adapter in this experiment supplies that positive receipt.
The negotiated steering message ID correlates an echo. The mailbox
agent-step policy answers a separate delivery question. Neither proves
which input reached the model. Until a producer can supply that evidence,
keep the steer unresolved, do not resend it, and treat a proven terminal
failure as a separate outcome. Before enabling this policy, provide a
visible resolution path for unresolved entries to avoid exhausting the
bounded queue.

## Native provider probes (2026-12-25)

### Claude

Five isolated Windows runs used the TypeScript Agent SDK 0.3.355, its
Claude Code 2.1.355 and Haiku 5.5. The producer was real. The test drove
the SDK directly to observe events before ACP conversion. No service
instance or adapter installation was changed.

Start a streaming query with partial messages and replay-user-messages.
Give the initial user message p a UUID and ask for one Bash sleep of five
seconds. On the assistant tool call, enqueue two identical user messages
s1 and s2 with distinct client UUIDs and priority next. This matches the
[adapter's submission path](https://github.com/Phoenix-/claude-agent-acp/blob/0a267d784e3a5aa9ee74b0e0f7bceebb5cb0b50b/src/v2/session.ts#L605)
outside an open permission request. Interrupt either at the second queued
lifecycle event or at the first requesting status listing both UUIDs.
The [adapter's cancel path](https://github.com/Phoenix-/claude-agent-acp/blob/0a267d784e3a5aa9ee74b0e0f7bceebb5cb0b50b/src/v2/session.ts#L852)
sets cancelQueued to true. Plain interrupt is a separate control.

The result column lists SDK user_message_uuids. The last column counts
only the two steer IDs, ignoring the original prompt and synthetic
interrupt messages. In four runs a new candidate adapter process per
session performed ACP v2 _session/read and then session/resume from the
start. Both reads agreed with the SDK history on those IDs.

| Interrupt | Native observations | Result and UUIDs | Steer IDs in ACP history |
| --- | --- | --- | --- |
| None | Both started and completed | success, completed [p,s1,s2] | s1, s2 |
| Queued, cancelQueued | Both explicitly listed in cancelled, both cleared_on_cancel | aborted_tools [p] | neither |
| Requesting, cancelQueued | Neither listed in cancelled or still_queued, both lifecycle cancelled | aborted_streaming [p,s1,s2] | s1, s2 |
| Queued, plain | Both still_queued, then started together in a later cycle | aborted_tools [p], then success, completed [s1,s2] | s2 only |
| Requesting, plain | Neither still_queued, both lifecycle cancelled | aborted_streaming [p,s1,s2] | SDK saw both, ACP not tested |

Both the uninterrupted and aborted streaming runs persisted a
queued_command attachment with source_uuid and a queue-operation remove
with commandUuid and reason absorbed_mid_turn for **each** steer. Both
also reported requesting with all three UUIDs. These facts identify the
fold into the conversation. They cannot establish successful processing.
The successful fold and both interrupted folds also recorded an
api-request whose tail referenced a message blob containing two copies
of the probe marker. The successful run had assistant records with
requestRef matching that request ID. Neither interrupted fold did.
This is a diagnostic cross-check on synthetic content. The private
request log is not a storage dependency or a source of identity.

The ordinary interrupt control also shows why binding a steer to the
execution open at submission can be wrong. The harness started a later
cycle without another client prompt.

The [adapter's result handler](https://github.com/Phoenix-/claude-agent-acp/blob/0a267d784e3a5aa9ee74b0e0f7bceebb5cb0b50b/src/v2/session.ts#L1494)
already reads the UUID list for local tracking. The replayed ACP user
rows do not carry that result evidence. SDK 0.3.355 declarations describe
a bounded list (up to 64) including folded prompts. Absence, the singular
representative UUID, and a bare list on an error cannot settle the batch.

**Candidate for an adapter experiment.** For plain user input, evaluate
an actual successful completed model cycle with an explicit UUID list
and a matching outstanding submission in the same producer session.
Exclude placeholder results, local commands, aborts and errors. Treat
each listed UUID independently. A shared result ID alone would collide
under the storage rule above. Keep the association with the service
attempt across a restart before relying on such evidence. Confirm a
model exchange after the fold before treating this as provider processing.
The test did not establish semantic attention or instruction following.
The model returned a count of one in the successful two-UUID case.

An explicit cancellation receipt for a still-queued input is a candidate
for a terminal delivery failure. A lifecycle cancelled event after a fold
does not establish that the input never arrived. Until a trusted adapter
reports the distinction, retain uncertainty and suppress retries. No
new runtime authority or wire extension is enabled by these observations.

### Codex

The Runtime investigation and a separate source check of codex-acp
[8128d32](https://github.com/Phoenix-/codex-acp/blob/8128d321da63420705901fe37df0643ffb626252/src/CodexAcpServer.ts#L4104)
show that the extension can return injected before insertion. Its
[interruption test](https://github.com/Phoenix-/codex-acp/blob/8128d321da63420705901fe37df0643ffb626252/src/__tests__/CodexACPAgent/steering-v2.test.ts#L138)
models injected followed by interruption without a user item. A matching
clientId on a user item establishes insertion. Neither that item nor the
turn ID supplies individual processing evidence. Leave the claim handed
or unresolved as appropriate. Silence cannot establish a drop. This
comparison is based on the adapter contract and tests, without a new
live Codex run.

## Negotiated live processing prototype

The [Claude adapter experiment](https://github.com/Phoenix-/claude-agent-acp/commit/de0820d74646725a2e6543de5dedad4472a24ab7)
and [Gorynych lab](../tests/Gorynych.Tests/SteeringProcessingTests.cs)
use [ACP v2 extensibility](https://agentclientprotocol.com/protocol/v2/extensibility).
No installed build, public client capability or default queue behavior changes.

The private upstream link opts in with both gorynych/steeringMessageId
and gorynych/steeringProcessed set to true in capabilities._meta. Both
must be returned in the initialize result's _meta. On this connection
only, the adapter can notify _gorynych/steeringProcessed with sessionId,
messageId (the native submission UUID) and resultId (the SDK result UUID).
There is no text or service retry key in the notice. The bridge consumes
the private notice locally, including when unsolicited.

The candidate tracks at most 64 outstanding extension submissions per
session. For a tracked UUID it requires membership in the requesting
status, a subsequent top-level assistant frame with a request ID and a
non-synthetic model, and explicit membership in a successful completed
result of the same session. Aborted, dropped, interrupted, placeholder
and local-command results cannot supply evidence. Overflow can lose
coverage. An unlisted message stays unresolved. This identifies a
completed provider cycle with correlated input, without measuring model
attention. The requesting status and assistant are correlated by ordered
SDK events, without an independent request ID on the status.

The experiment creates an UpstreamV2Connection directly. Its optional
observer collects binding and result observations for one isolated
connection. The test driver submits them off the reader against existing
SQLite claims after a finite trace. SQLite rejects conflicting bindings and
uses result UUID plus input UUID as the individual receipt ID. Both
orders are allowed. A lost binding leaves the claim unresolved even
when the notice arrived. A fresh SQLite reader checks the persisted
outcomes after processing the trace twice.

Two opt-in Haiku 5.5 runs with identical steers during a Bash sleep
produced two distinct ProviderConsumption receipts on success and zero
on cancellation. In the cancellation run both native queue removals
reported cleared_on_cancel. The bridge saw no authoritative drop message
and both entries remained Handed. Scripted runs cover missing negotiation,
early and repeated evidence, missing evidence and a lost steering reply.

To repeat the live tests, build the adapter commit above, set GORYNYCH_LIVE
to 1 and GORYNYCH_CLAUDE_PROCESSING_ENTRY to the absolute path of its
dist/index.js, then run the SteeringProcessingTests.LiveHaiku filter.
This starts real queries in disposable directories and requires a working
native Claude setup. Ordinary test runs leave it disabled.

The test driver feeds the SQLite join. Private host forwarding is opt-in.
There is no notification replay or automatic AHP settlement.
A separate [Runtime experiment](session-runtime.md#hosted-claude-processing-experiment)
exercises route revocation and durable attempt binding through a scripted host. A dropped notice or a crash before
the join must never authorize another send.

## Persisting early processing observations

[SQLite source binding](../src/Gorynych.Service/SqliteInputQueue.Sources.cs)
keeps the two halves of the observation in the coordination database.
Runtime assigns a fresh source GUID for every local chat attachment, even
on the same RPC. Only Runtime can admit events from the current host.
SQLite does not decide which host is current. An event admitted before
revocation keeps its old source through subsequent asynchronous I/O.

1. After TryClaim and before sending, BindSource pins the attempt and
   service message to this source. A crash before dispatch never grants a
   second caller permission to send. A plain Handed can record admission
   without a native ID. A bound attempt rejects unscoped native evidence.
2. HandedFrom binds the native UUID to the exact attempt and service ID.
   Another revision on that chat and source cannot take the same UUID
   while this binding is retained.
3. ObserveProcessed accepts one result UUID per native UUID and source.
   When the binding is missing, it stores the observation against the
   currently bound, unresolved candidates only. An explicit attempt limits
   the candidate set to that single claim on that source. The same check
   applies to an already bound native ID. An identical repeat
   cannot expand a retained observation to later claims. The second half
   atomically records the proof, releases the payload and removes the
   speculative copies. Matching repetitions are harmless. A conflicting
   observation cannot replace a committed receipt.

A true result can mean buffered. Inspect the receipt to establish
consumption. False covers a missing or conflicting binding and capacity
refusal. Storage errors propagate separately. Each observation costs one
entry per possible attempt, bounded by 64 per attempt and 4,096 across
the database. Overflow discards coverage and preserves existing evidence.
PromptRequired clears the source and its candidates on release. Expiry
and deletion cascade. This assumes producers do not recycle native UUIDs
on an attachment. Lost observations cannot be reconstructed from text.

[Tests](../tests/Gorynych.Tests/SqliteInputQueueSourceTests.cs) restore
either half from a SQLite backup, reuse a native UUID on another source,
race two writers, exercise retries and abort settlement inside a trigger.
The live fixture creates a source before the first send and processes the
recorded observations twice. The [updated Claude prototype](https://github.com/Phoenix-/claude-agent-acp/commit/0ddedfcacc8ad4bd18150e491d58bde823aeacc3)
also resets model observations on a turn end without a result and clears
pending observations when the query or conversation is replaced.
