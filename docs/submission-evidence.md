# Which input facts must survive cache loss? (#207)

Design and characterization tests for the [submission rules](acp-v2.md#when-a-submission-may-start-work-207).
No production migration or rollout. The deciding question is who still owes the
caller a result. While Gorynych alone owes delivery, it needs the actual
input. After a proven transfer it may need only identities and evidence,
provided the new owner can also supply any content still promised to clients.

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
creates hosted_inputs in the supplied service database. There is no startup
migration, connection to either face, or change to prompt receipts.

The caller supplies the authorized local root, immediate session, stable
incarnation and actor. The envelope is opaque UTF-8. Its owner must include
all options and keep referenced attachments usable. The database allocates
a revision on each content or kind change. The highest active steering
revision supplies the compatibility mirror even after a reorder. Set with
no expected revision creates an entry or returns an identical existing one.
Only TryClaim can authorize dispatch, even if Set or Read returns a claim.

Each write uses one immediate SQLite transaction. A successful claim
binds a service message ID and attempt token before external I/O. It
reserves the optional digest within the chat and operation. An unresolved
queued claim blocks other queued starts. Steering uses a separate operation.
PromptRequired releases only the matching steering attempt. A subsequent
claim must present RetryAfter from the refreshed entry. A delayed response
for the previous attempt cannot settle its successor.

Record accepts trusted evidence keyed by attempt. Handed keeps the payload.
Consumed or Dropped releases it and retains a receipt for the existing
24-hour window. A late handoff can fill a missing native ID without reopening
the entry. The pending ID stays reserved for the receipt lifetime. Unknown
attempts never expire automatically. Reads exclude expired receipts and the
next write prunes them.

Experimental database-wide limits are 4,096 entries including receipts
and 32 MiB of envelope bytes. Identifier fields are bounded separately.
These are logical limits. They exclude SQLite overhead and external files.
Overflow rolls the transaction back. Before activation, verify retention
against real arrival rates, define cleanup on chat deletion, and establish
trusted terminal evidence for queued inputs. The experiment assumes terminal
evidence releases the presentation obligation. A longer historical link
would need a separate retention decision.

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
