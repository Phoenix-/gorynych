# Session Runtime boundary

Working contract for [#207](https://github.com/Phoenix-/gorynych/issues/207).
See the [ownership model](https://github.com/Phoenix-/gorynych/blob/main/docs/ideal-architecture.md)
and the [output matrix](session-event-sufficiency.md). This is an internal
boundary. No new transport, journal version or client capability is assumed.

## Operations and authority

| Operation | Inputs | Observable result and limits |
|---|---|---|
| Resolve | Machine, adapter and session address, caller | Authorized target or explicit unavailability. Lookup cannot start work |
| Attach | Resolved target, history selector, last known position if any | Bound route, negotiated capabilities, history coverage, current state and ordered tail. A changed incarnation invalidates the old position |
| Observe | Bound route and ordered observations | Native patches, explicit service decisions, source and gaps. One stream per attachment. A history read never dispatches input |
| Submit | Target, ordered blocks, submission identity, delivery constraint, optional caller key | Evidence of insertion, definite non-insertion or unknown. An insert-only attempt cannot open a replacement execution |
| Cancel | Bound route, intended foreground execution or independently addressable work | Request disposition followed by observed outcome. A stale cancellation cannot affect a later execution |
| Detach | Attachment | Release this observer. Keep pending work and other observers intact. Explicit close has separate semantics |

Agent Coordination owns mailbox delivery, spawn operations, assignment and
report policy. It calls these operations as a client. Session Runtime must
remain useful when no coordination feature is active.

## Native input and ordered delivery

1. Establish the negotiated protocol and adapter connection. Scope observations
   by that connection and the routed session. The root owns the attachment.
   The routed session owns its entity IDs.
2. Observe the ACP v2 update before message echo suppression, terminal folding,
   whole-message splitting or metadata conversion. Preserve omitted fields,
   explicit nulls, block order and unknown fields. Keep native patches distinct
   from v1 snapshots even when both use the same discriminator.
3. Reconcile native echoes, command acceptance, ownership and execution
   boundaries once. Preserve evidence separately from presentation. An input
   may be observed before its RPC result. Two identical texts may be distinct
   submissions. An observed tool result can link to a child only after checking
   its operation, route, successful outcome and session identity.
4. Publish one ordered view with a history boundary, current state and tail.
   Replaying completions must not finish live executions or resolve pending
   requests. Reconcile current capabilities and background work with the host.
   Announce referenced entities before publishing a snapshot to each observer.
5. Let each projection consume this view. ACP v1 owns compatibility conversion.
   ACP v2 keeps native entities. The future AHP projection consumes Runtime
   directly. The current in-process v1 client is disposable and has no
   target compatibility requirement. Its removal also affects the opt-in AHP
   endpoint and needs to be explicit in the release that drops it.

The first observation point is [UpstreamV2Connection.ProjectUpdateAsync](../src/Gorynych.Service/UpstreamV2Adapter.cs).
It sees the normal projection stream after read staging and cursor handling.
The optional observer receives an isolated copy. It has no durable authority,
does not identify the immediate parent of a nested child and cannot substitute
for an independent producer trace. Do not feed both views to a client.

### Connection-local retention

[NativeIngress](../src/Gorynych.Service/NativeIngress.cs) is an opt-in
window on a single upstream connection. It freezes patches before legacy
projection. The row count and UTF-8 payload budget cover all routed sessions
on that connection. A read selects a root and its children. Each caller
gets independent JSON nodes. A cursor identifies the connection, root and
position in the shared stream.

### Which evictions affect a reader?

Positions remain global to one upstream connection. Under the window lock,
record the last evicted position for each root, charging a child to the
owner recorded at append. A cursor at that position already covers the
discarded row. Only a strictly later loss matters. When all missing rows
belong elsewhere, scan from the oldest retained row and filter by owner.
An empty batch can still advance through unrelated traffic.

Track at most 256 roots with IDs up to 512 UTF-16 code units. When replacing
the oldest loss record, fold its position into an inclusive shared floor.
Longer IDs contribute directly to that floor on eviction. A cursor below it
cannot prove coverage. An oversized or unserializable patch normally costs
one owner-specific discontinuity marker. If even the owner cannot fit the
byte budget, reset the window and require proof after that position globally.
The host logs the reason for a gap with cursor positions. The wire shape
and SQLite checkpoint format are unchanged.

| Start | Evidence required |
| --- | --- |
| First read, including a new root on a busy host | Start at zero. No discarded event for that root, no unknown loss and no retained boundary for it. Never assume events before this connection were observed. |
| Existing checkpoint | Same GUID and root, valid position, no uncovered loss or boundary for the root. |
| New session projection | Sample before session/new. Require coverage for this root through the response, including opening updates. The sample is internal to the projection. |
| Full resume | The resume marker interrupts incremental reads even from zero. A retained successful replay can identify a history slice and its tail, subject to the restrictions below. |
| Missing replay start, changed connection or unknown loss | Stop. Do not initialize a checkpoint at the reported high-water mark. |

See [root retention tests](../tests/Gorynych.Tests/NativeIngressRootTests.cs)
for a heavy replay, child eviction, marker loss, bounded evidence and an
independent position trace.

Closing a session inserts a discontinuity for its root. A later open on
the same upstream connection cannot inherit prior entity IDs. The window
can be claimed by only one upstream connection.

### Pull across a conductor restart

[NativeHostRead](../src/Gorynych.Service/Hosts/NativeHostRead.cs) uses
[ACP extension metadata](https://agentclientprotocol.com/protocol/v1/extensibility)
on the authenticated host link. An opt-in host advertises
`_meta["gorynych/nativeRead"] = true` in its hello. The conductor requires
negotiated upstream v2 and an existing route. The host checks that this
conductor owns the link and the requested root is live. Reading cannot
open a session or prompt the producer.

The private host state request carries the root and optionally the last
accepted upstream connection ID and position in that metadata key. Its
response carries the root, connection, position, gap flag and ordered rows
including routed session, history classification, interval and native patch.
The ordinary host report and compatibility replay cursors are unchanged.
The optional hello field `_meta["gorynych/nativeConnectionId"]` identifies
the upstream stream. The link accepts it only with native read support
and negotiated v2. Reject responses naming a different connection. An
older host without the field cannot establish a bound SQLite writer.
Conductor reattachment preserves this ID but requires a fresh writer
token. The SQLite experiment checks the token before accepting a batch
or a base, including idempotent retries. The optional native capture worker requests a
[diagnostic writer](native-cut-storage.md#binding-a-diagnostic-writer-to-a-host-attachment).
It becomes available only after durable registration. Removing the host
route automatically starts revocation.
A missing route, unsupported host or invalid response yields no batch.
An explicit gap needs a new base before the returned cursor can be used.

Acknowledgement is cumulative and consumer-owned. Reads never delete rows.
Each NativeHostRead.ReceiveAsync attempt reads the checkpoint for the local
adapter and root from INativeIngressStore. It pulls once from the selected
host link and passes that link's host ID as provenance. No route or invalid
reply yields no batch. A gap leaves the checkpoint untouched.

TryCommit must compare the exact expected cursor with stored state and
commit the complete batch and next cursor in one transaction. Null expected
requires an absent checkpoint. A conflict discards the entire response.
Retry from a fresh checkpoint and a new host read, including after an I/O
exception where the transaction may already have committed. A gap needs
a separately proven base. No retry loop runs on the RPC reader.

An unchanged cursor with no rows is a no-op. A later position with no rows
still advances the checkpoint because other roots share the stream.
Preserve the batch range and row ordinals within the root. Subtracting the
row count from the end position cannot reconstruct global event positions.

The restart fixture uses a test store and the actual host RPC. It drops a
reply, fails before commit, restarts the conductor, emits while disconnected,
and loses a commit response. Two readers then race on the longer stream.
It also checks an empty advancing batch, replacement connection ID and
eviction. Only the opt-in native capture worker uses this window and
checkpoint store in a running service. Automatic snapshot fetch stays off.

### Recovery after a gap

The [SQLite experiment](native-ingress-storage.md) tests atomic acceptance
in a separate database. Automatic base installation remains disabled.
A gap cursor is a high-water mark with no evidence of state at that point.

A future base must cover the selected root, routed entities and their
dependencies at an exact upstream position. Verify the source is still
current at installation. The expected checkpoint can belong to the old
connection. The snapshot and replacement cursor must belong to the same
new stream. Never move backwards within one connection.

Install the base, separate the old patches from its new tail and update
the checkpoint in one transaction. Repeating an identical installation
at the same cut is a no-op. A different snapshot at that cut conflicts.
If the host has already evicted the following tail, the next read must
report another gap. Until a producer proves such a cut, retain the previous
checkpoint and leave recovery incomplete.

### Live upstream tools and terminals

For live tool and terminal updates from a negotiated v2 adapter, the adapter
pairs the original patch with its compatibility update on the same host
notification. The private parameter field `_meta["gorynych/nativeEntity"]`
travels with that notification through steering and host sequencing. When
there is no legacy representation (for example, output from a terminal
without a tool), an empty internal session info update carries the patch.
The conductor consumes that carrier without journaling or publishing it.

Each attached v2 observer gets one projection of the native patch on its
session route, subject to client capabilities and metadata filtering.
The same rule applies to live arrivals buffered during replay handoff.
This preserves explicit nulls, tool content chunks and terminal bytes,
including CRLF and non-text output. A v1 observer still gets compatible
tool snapshots and normalized text where available.

The private field stays outside the journal. History import and replay
from the compatibility journal cannot guarantee the original bytes or
patch boundaries. This path does not install a recovery base.

### Live upstream messages and reasoning

A negotiated live ACP v2 source can send `agent_message`, `agent_thought`
and their chunks with a nonempty message ID. The adapter copies each
original patch before the v1 converter can buffer or discard it.
An ordinary chunk rides with its compatibility update. Whole patches use
the same standalone carrier as a terminal with no legacy representation.
A correction after a chunk is visible immediately. Empty content, explicit
nulls, block order and absent fields stay distinct on the v2 route.

The v1 lookahead can later expand a buffered message into several blocks.
The adapter marks these derived chunks in the outer notification
`_meta["gorynych/legacyMessageExpansion"]`. The conductor accepts the flag
only for agent text or thought chunks on a negotiated live source. It
keeps journal, report capture and v1 delivery intact and skips the second
v2 publication, including during replay handoff. The steering buffer carries
each projection together. Neither private field is a client capability.
See [ACP extensibility](https://agentclientprotocol.com/protocol/v2/extensibility).

The direct path excludes user input, missing IDs, native history import
and staged preview reads. Ordinary journal resume can still lose a
correction or the original block boundaries. An observer attaching after
a standalone patch can only reconstruct what its history source retains.
The [hosted comparison](../tests/Gorynych.Tests/ClientV2FaceTests.NativePublication.cs)
checks the separate experimental SQLite replay. It does not enable it.

### Live upstream state

The adapter carries the root state_update object in the existing private
gorynych/upstreamForeground field. Its promptId binding is supplied by the
adapter and stripped at the client boundary. The separate background
inventory still supports legacy consumers and host resource accounting.
The private host envelope is compatible with older readers that inspect
only state, stopReason and error.

For a negotiated v2 source, the feed admits the state under the same gate
as the inventory change. This prevents a second notification pairing the
new background list with the previous foreground. Existing prompt, adoption
and steering checks still decide whether an idle outcome can be published.
The live v2 projection preserves usage and provider metadata, including a
metadata-only refresh. Each client receives its own filtered copy. During
the replay handoff the bounded tail retains the frame's own inventory.
No historical state row is appended.

A later attachment receives current activity and work references without
repeating the prior turn's stop reason or usage. Reconciliation on a host
reattachment and old host envelopes still use the reduced state path.
Local approval transitions, conductor-owned prompt outcomes and child
associations keep their existing projections. This path needs no capture
database or diagnostic observer.

### Full resume and the live tail

ACP v2 [session setup](https://agentclientprotocol.com/protocol/v2/session-setup)
defines replay_complete per session. A full replay covers the history retained
by the producer. Entity IDs can change across reconnects. Appending a replay
to the existing stream or deduplicating by entity ID can corrupt the result.

The experimental receiver inserts a root-specific discontinuity before
requesting resume from start on the compatibility load path. A normal pull
across it returns Gap. The SQLite checkpoint and prior patches stay intact.
The opt-in worker can record a [partial diagnostic tail](native-cut-storage.md#observing-a-partial-tail-after-resume)
after a successful replay even when the start was evicted. This weaker
observation requires no claim about the state at that boundary.
Staged _session/read rows can represent a preview, a filtered view or an
incremental read. They remain available to diagnostics and compatibility
clients and do not enter the native live window.

NativeIngress.ReadReplay is local to the adapter. It returns a candidate
transcript only after the load succeeds and the retained window contains
the start, nonempty root history and a matching replay_complete. Its end
cursor includes interleaved positions of other roots. An idle update
arriving after replay_complete and before the resume response belongs to
the tail. A later close, failed re-open or eviction invalidates the start.
Child announcements or child rows before the root marker are unsupported.

ReadReplay and the diagnostic reader require the same unique root marker.
A duplicate or a marker observed after local acceptance invalidates both.
Acceptance is sampled when the adapter finishes its load, not at the wire
response timestamp. InspectResume checks the retained prefix up to that
sample. A later idle event cannot fill in a missing state. This local
experiment returns a classification only and exports no recovery cursor.

| Observation | Result and permitted use |
| --- | --- |
| Missing acceptance or unique marker | Unconfirmed. No confirmed segment |
| Start evicted, accepted root marker retained separately | Evicted. Diagnostic suffix only if still available |
| No root history | Empty. No evidence that previous history was empty |
| A child is announced or observed | Child. Root completion cannot establish child coverage |
| Replayed chunk without a matching replacement by kind and ID | MissingBase. Live chunk-first semantics do not establish replay coverage |
| Unsupported patch or inconsistent phase | Unsupported. Do not infer the missing state |
| Missing current state or stale work references | MissingState. A replay marker is not a state snapshot |
| Nonempty supported root history, ordered replacements and resolved current state | RootProjection. Can reconstruct this observed view only |

For all rows above, InstallBase remains disabled for resumed sessions.
The strict writer also rejects a gap tagged as pending or diagnostic before
requesting a snapshot. A base reply carrying either diagnostic field is
invalid. A future recovery path would need independently established
coverage for the intended view, every child and its current state, and a
decision about identity changes and prior service-owned facts. A root
marker cannot supply these facts.

This slice identifies a local history boundary only. It cannot certify
producer completeness, distinguish all concurrent live traffic on an
already-open session, validate chunk bases or prove current terminal,
child and execution state. Do not pass it directly to InstallBase.
The [host and SQLite test](../tests/Gorynych.Tests/ClientV2FaceTests.Runtime.cs)
replays an existing message and verifies both the unchanged checkpoint and
the separately readable live tail.

### Experimental recovery across the host link

Only a caller supplying an explicit InstallBase callback to NativeWriter
can request recovery. The diagnostic loop cannot install a base.
It can switch to a separate partial tail at a confirmed resume boundary. The writer
keeps the original checkpoint, attachment token and link across both RPCs.
The private host state method uses the [ACP extension mechanism](https://agentclientprotocol.com/protocol/v1/extensibility)
with capture set to true in the existing nativeRead metadata. A separate
gorynych/nativeBase response key prevents a legacy pull from satisfying a
snapshot request. No public client capability changes.

The receiver checks the connection, root, position at or beyond the observed
gap and the supported projection, including one trailing state per route.
Only the host can attest continuous observation since creation. The gap
position alone never authorizes recovery. An unavailable or incompatible
snapshot leaves the checkpoint untouched. On success the next pull starts
at the snapshot end, even if the install reply was lost.

The [persistent SQLite installer](native-ingress-storage.md) checks the
attachment and checkpoint inside the replacement transaction. Previous
patches move to a retired view. ReadView returns the active base, ordered
tail and checkpoint together. For a view with a base, RestoreProjection
checks the snapshot and applies only that tail. It preserves entity order
and the latest state per route. An unresolved background reference or
unsupported event prevents reconstruction. The returned rows cannot
authorize installation or establish that a disconnected host is still live.

The [integration test](../tests/Gorynych.Tests/NativeCutStorageTests.cs)
loses the commit reply, stops the conductor and reopens SQLite while the
scripted host remains alive. The cold view shows an idle root with Monitor
and a child with its original interval. After reattachment the new writer
pulls completion and removal from the persisted checkpoint. The resulting
rows match uninterrupted host capture. A second installation contains the
outcome once and has an empty active tail. This covers conductor restart
with a surviving host. It does not cover replacing that host via resume.
The background worker still has no installer.

A separate [replacement-host test](../tests/Gorynych.Tests/ClientV2FaceTests.Runtime.cs)
stops the original host and starts another with a fresh connection. It
resumes the same root and returns the same text under a different message
ID. Even a structurally complete root projection leaves the previous
SQLite view and checkpoint intact. Only the diagnostic reader follows the
new segment. The old view is historical and does not establish current work
on the replacement connection.

### Host snapshot experiment

[NativeIngress.Cut](../src/Gorynych.Service/NativeIngress.Cut.cs) starts
tracking a newly created root after session/new succeeds. Before sending
the request the adapter samples the connection position. When it learns
the root ID, it replays that root's retained rows since the sample under
the same lock used for appends. If the range was evicted or a child was
announced before ownership could be established, the root is ineligible.
Loading existing history never seeds this projection.

The experiment retains ordered entity patches and replaces each route's
foreground and background snapshot. It accepts a limited subset of ACP v2:
text messages (including chunk-first streams), simple child announcements,
session info, usage, terminal updates and output bytes, and tool calls with
text or local terminal content. Ordered [tool patches and chunks](https://agentclientprotocol.com/protocol/v2/tool-calls)
retain metadata, omitted fields and explicit nulls. The status index only
checks eligibility for a snapshot. An omitted status preserves the previous
value and an explicit null restores pending.

Every route must have a current running or idle state with an explicit
[background list](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle#background-work).
A listed terminal must be open. A listed tool needs a prior tool_call_update
on the same route and an unfinished status. A chunk alone cannot announce
background work. The tool title (including Monitor) has no special meaning.
After an outcome, capture waits for the stale list to be replaced.
[Terminal patches](https://agentclientprotocol.com/protocol/v2/tool-calls)
preserve exit status when omitted, including a capabilities clear after
exit. Explicit null clears the status. Output bytes may arrive before the
first update or after exit. Bytes alone cannot announce background work.
Unknown kinds, missing dependencies, conflicting message kinds, replay,
close and overflow invalidate coverage.
At most eight roots share an additional budget equal to the window's row
and byte limits. Long text or terminal streams can exhaust it.

Capture copies immutable rows and the exact stream position under one lock.
Consumers reconstruct entity state first, then current snapshots. They must
never replay these snapshots as execution ends or delivery evidence. The
result covers only this projection. No settings, outstanding approvals,
coordination obligations or tool execution provenance can be inferred.

[Tests](../tests/Gorynych.Tests/NativeHostCutTests.cs) compare the base plus
tail with an independent uninterrupted fold, including identical message
IDs on different routes. A separate [SQLite experiment](native-cut-storage.md)
installs a local text cut and checks a concurrent tail across reopen.

For an offline coverage check, set GORYNYCH_NATIVE_CUT_PROBE to a capture
database and run CapturedWindowPreservesEntitiesAndLatestState. The test
opens SQLite read-only and treats the first recorded row per adapter, root
and connection as a synthetic start. It compares retained entities in order
and the last snapshot per route, using a 4096-row, 8 MiB projection budget.
A pass requires at least one supported window. Check the reported fraction
before drawing conclusions. This cannot prove continuity from session/new
or authorize installing a base.

CapturedDiagnosticTerminalTransitionsMatchUninterruptedProjection uses
the same read-only setting to check incomplete post-resume segments. It
starts a separate synthetic window per adapter, root, connection and
resume boundary (8192 rows, 16 MiB). For a state listing a terminal, the
test compares reconstruction from that cut and the subsequent rows up to
the next state against uninterrupted ingestion. The report counts missing
cuts separately. A final list without a following state has no comparison.
The test neither installs a base nor proves coverage before the segment.

On Phoenix-PC the first six listed Codex terminals each produced a
capabilities clear after exit. Rejecting that patch invalidated the entire
projection. After supporting it, one sample of 6084 rows in 12 segments
yielded eight matching comparisons and no unavailable cuts. The capture
was growing between runs. The deterministic regression also covers late
output and explicit exit-status reset.

The initial Phoenix-PC sample contained one Codex window of 12 rows, with
chunk-first messages, usage and session metadata. All ten entity rows and
the last of two state snapshots matched. This sample contained no tools.
The idle Monitor case, child isolation, eviction and cancellation across
the cut are covered by scripted tests.
These tests do not transport a base over RPC or enable production recovery.

### Implemented comparison path

The adapter can expose `NativeSessionUpdate` observations to an in-process
consumer. [V2ClientProjection](../src/Gorynych.Service/V2ClientProjection.cs)
uses an explicit overload for this input. A native tool patch does not need
a synthetic v1 tool start or reconstructed terminal content. History excludes
live state. A terminal output chunk retains its original bytes. The [live path](#live-upstream-tools-and-terminals) carries these patches
alongside the compatibility update. Journal input remains compatible.

The optional [host comparison stream](../src/Gorynych.Service/Hosts/NativeHostShadow.cs)
uses the private host link. The host advertises `gorynych/nativeShadow` in
hello metadata. Only a conductor with a diagnostic observer requests it in
initialize metadata. The host consumes the flag before adapter initialization.
After takeover it delivers observations in the same key on host state
notifications. The conductor takes adapter and host identity from the
authenticated link. No public client, journal, host replay buffer or session
state consumes this stream. No observer is configured by the service CLI.

Each attachment has its own ID and a sequence starting at one. A bounded
queue at each end drops samples on overflow. A single worker delivers conductor callbacks outside the RPC reader. Compare only
contiguous segments within one attachment and require an independent final
count or boundary to detect a missing suffix. Delivery relative to ordinary
notifications is asynchronous. Neither arrival time nor sample sequence
establishes a relationship to hostSeq, prompt acceptance or execution.

The internal `SessionFeed.SendNativeV2Async` output accepts a reconciled
observation for one already attached v2 client. It checks the owning route,
keeps live synchronization out of history and sends native patches through
the same client ordering gate as the compatibility path. The sender does
not select sources, persist observations or reconstruct missing history.
Automatic selection for ordinary clients remains disabled until host replay
and cold reconstruction preserve native semantics.

Observations have route-local history classification and an optional
foreground interval. The interval groups consecutive active states including
permission waits and their closing idle. Repeated idle and history have no
interval. Loss of observability breaks the association. An interval is a
local observation, never a cross-host execution identity.
`NativePromptBinding` reports the service and acknowledged native message IDs
after the corresponding idle, including when the acknowledgement arrives last.
It cannot establish consumption or recover a missing result.

[RuntimeSpawnLinks](../src/Gorynych.Service/RuntimeSpawnLinks.cs) checks a
bounded single-connection view against committed relationships. It accepts a
completed, explicitly named Gorynych spawn with an unambiguous result and
matching parent, child and assignment. Display titles, plain transcript text
and approval IDs are insufficient. Conflicts produce no link. This read-only
query does not create assignments or change the current AHP presentation.

The result can be a decoded rawOutput object or one MCP text block.
When rawOutput is absent, a complete content snapshot with exactly one
ACP text item can supply the same JSON pair. A subsequent chunk invalidates
that snapshot. Explicit null or malformed rawOutput prevents fallback.
Two additional trace cases use the content form through live delivery and
replay with both writers and remove it during cold reconstruction.

## Native history replay experiment

[TryReplayNativeAsync](../src/Gorynych.Service/SessionFeed.NativeReplay.cs)
replays one SQLite view to an explicitly selected, already attached ACP v2
observer. This is an internal experiment. Ordinary resume still reads the
compatibility journal. Only an installed host cut with a supported,
continuous tail qualifies. A diagnostic suffix, a checkpoint alone or
a partial transcript cannot establish this history.

1. Read the base and ordered tail together with
   [ReadVerifiedView](native-ingress-storage.md#eligibility-for-experimental-native-replay).
   Require a checked base and continuous verified ranges before restoring
   the projection.
   Validate route ownership and prepare the entire history before output.
   Exclude state, usage and control frames. Current state comes from the
   feed after history. A stored idle outcome cannot close live work.
2. Resolve root user message IDs against one receipt snapshot. Use the
   service message ID only for a unique, scoped native Steer association.
   Leave other IDs alone, including the same native ID on a child.
   Reject a remap that merges distinct root messages.
3. Follow the [ACP v2 replay rules](https://agentclientprotocol.com/protocol/v2/session-setup).
   For a field starting with chunks, send an empty replacement once per
   route, entity kind and ID. Preserve an existing replacement and all
   following chunks, including original terminal bytes. The cut validator
   restricts coverage to supported entities. Compaction and unsupported
   tool content still prevent this path.
4. Under the feed gate compare the root, connection and position with
   the exact frontier published to the observer. Register the bounded
   tail in the same critical section. A failed preflight returns false
   without emitting history. After registration a failed delivery detaches
   the observer. Never concatenate a second history after a partial write.
5. Use the ordinary replay handoff for child and root markers, buffered
   live updates, current snapshots and restoration of ordinary fanout.

[Integration tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeReplay.cs)
reopen SQLite and inject a live update while the history batch flushes.
The test supplies the published cursor explicitly. No production route
owner yet attests that cursor across all live updates and service-owned
inputs. Automatic selection also needs a policy for previous client IDs
and stale metadata across reconnects. Neither SQLite position nor host
read progress alone can authorize that switch.

### Publication on a created root

[NativePublication](../src/Gorynych.Service/NativePublication.cs) is an
internal experiment enabled only by constructing NativeIngress with
`trackPublication: true`. The CLI and the production capture loop leave
it off. [The hosted test](../tests/Gorynych.Tests/ClientV2FaceTests.NativePublication.cs)
uses NativeWriter.TryReplayAsync. Its client-side trace serves solely as
an independent witness.

At successful creation, begin tracking only a root with no unaccounted
opening frames. Keep one position per tracked root, bounded by MaxRoots.
Under the ingress lock each live append pairs its connection-wide position
with the preceding position for the same owner. Positions on other roots
can intervene. The private host notification carries the connection, root,
predecessor and position in `_meta["gorynych/nativePublication"]` alongside
the selected native entity or foreground state. The same projection waits
in the steering buffer. Compatibility expansions carry no second step.

After the feed applies a supported frame and queues its fanout, it advances
under the feed gate. This measures publication, independent of client receipt.
A skipped input cannot be crossed by a later step. Unsupported routes,
history import, untracked conversation rows and service-owned inputs can
make the feed ineligible. A broken chain stays broken for that feed.
Close, resume and loss of ingress continuity stop source tracking.

The writer reads a verified SQLite snapshot outside the feed and route
locks. The snapshot must belong to its active attachment. Under the feed
gate the experiment tentatively registers a replay tail and checks the
current writer, RPC, route lifetime, connection and root. Refusal removes
the tail before releasing the gate. A verified empty suffix may follow
the published position. Never interpolate a position within a mixed range.
SQLite ownership is sampled at read time. A later external takeover without
local invalidation is outside this guarantee. Ordinary resume stays on
the journal until the route owner can also reconcile service-only history,
opening frames and discontinuities.

### Dialogue on the same live feed

[The dialogue test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeDialogue.cs)
uses a real v2 client prompt and the service insert-only path through an
in-process host with scripted Claude and Codex peers. It installs an opening
cut, opens a tool, inserts a Steer with the same text as the prompt, closes
the tool and compares IDs and ordered blocks on the live and replay wires.

After the first tracked frame, the feed retains published v2 text inputs
under its gate at the number of preceding native entities. State snapshots
collapse and suppressed root echoes do not count as entities. The immutable
input list is checked again at replay admission because publishing an input
can leave the native cursor unchanged. Limits per feed are 128 submissions,
256 blocks per submission and 1 MiB of serialized projected blocks in total.
Exceeding a limit invalidates the experiment for that feed.

On the private host link, `_meta["gorynych/nativePromptBinding"]` pairs the
service ID with the prompt acknowledgement on the current connection and
route. A suppressed user frame still carries a publication step in order.
A root echo needs that exact binding or a unique scoped Handed Steer receipt,
then an exact ordered match of all content blocks. Partial, conflicting or
unidentified echoes refuse replay before output. Neither binding proves
consumption. A conductor-owned end marker can supply live idle while the
corresponding native state advances the source position.

### Explicit historical dialogue checkpoint

[SaveDialogueAsync](../src/Gorynych.Service/SessionFeed.NativeDialogue.cs)
is a separate opt-in experiment on the current NativeWriter. It requires a
verified base and tail, a continuous feed on the same route, a native
acknowledgement for every prompt, and successful reconstruction of the
dialogue. A Steer without an echo can retain its published service identity
with an unknown native ID. Only a unique scoped Handed receipt can supply
that native ID. The receipt remains authoritative for retry and settlement.

The writer freezes the ordered blocks, entity offsets, service IDs, input
kinds and known native IDs. All full reads, projection and hashing happen
outside the feed gate. Under the gate it checks the input list identity
and publication frontier. A separate SQLite transaction checks the route
token, checkpoint, prior input digest and database budget before replacing
one row per scope in `native_dialogue_v1`. The table is created lazily on
the first input write. This explicit API remains available for diagnostics. A failed transaction leaves the previous record intact.

ReadDialogue is an offline projection. It checks the stored inputs against
the adapter and the verified graph including root, connection and position.
A later checkpoint, missing record or inconsistent content returns no
dialogue. The checksum detects accidental inconsistency and does not
authenticate the database. A save is a historical prefix even when its
native cursor still matches. Service-only publication may have continued
since then. Dispatch never waits for a dialogue snapshot. Inputs after
the last successful save can be missing.

The multi-block fixture revokes the writer and starts a fresh test process
with only the capture directory. It compares reconstructed message IDs,
block order and tool states against the original client trace. This reader
has no live subscription, dispatch or retry authority. Ordinary resume,
journal retention, coordination receipts and the capture loop are unchanged.

### Comparing a replacement host with a saved dialogue

[ObserveReplacementAsync](../src/Gorynych.Service/AgentHost.NativeHandoff.cs)
is a read-only experiment. A replacement writer can compare a saved idle
root, including background work, against a successful resume from start.
The private host-state request uses `sampleResume` inside the existing
`_meta` envelope. The host takes one retained window. Its two response keys
identify the opening through the first replay marker and the subsequent
frames. Separate range checks bind both parts to the same connection,
root and marker. Ordinary pulls and base installation cannot decode the
pair. An older probe response lacks the new opening key and is rejected.

[ACP child replay](https://agentclientprotocol.com/protocol/v2/session-setup#child-sessions)
has a boundary per session. The first marker is only a position for
counting the suffix. It can belong to a descendant. The host requires
one announcement per child in this subset, one marker per announced
route including empty children, and a current state on every route by
successful resume. Missing, duplicate or late markers, conflicting
owners and unannounced children invalidate the sample. History and
live updates may interleave across routes. Compare historical patches
in order within each session and preserve wire order among live updates.
Only live rows enter continuation storage. Child rows retain the root
owner and cannot overwrite the root state.

[Session content in a tool call](https://agentclientprotocol.com/protocol/v2/subagents#session-references-in-tool-calls)
identifies a related session. The supported subset requires an announced
direct child. RuntimeSpawnLinks.References reconstructs these display
links by root, immediate parent, tool ID and child, applying content
replacement, clearing and appends. A wait and a spawn can both reference
the same child. Neither an announcement nor a reference establishes an
AHP creation link. That still requires independent creation evidence
such as SpawnOrigin for the original generation. Missing evidence stays
unknown. This probe never creates assignments or routes messages.

The comparison requires a native binding for every service input and
compares message roles, IDs, order and individual text blocks. Adjacent
chunks extend the preceding message without concatenating blocks.
The saved history keeps its service IDs. The first delta starts just
after the marker, including frames received before the resume response.
A continuation supplies the preceding observation. The probe checks the
attachment, saved digest, marker and previously observed suffix before
returning just the additional rows. Each call rereads the bounded window.
Callers must stop on refusal. Repeating an initial sample returns the full
suffix again.

[The scripted host test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeHandoff.cs)
replaces the service and host on both adapter paths. It exercises ID and
content changes, missing or reordered messages, block splits, eviction,
a second resume and same-connection route replacement.

Tool and terminal history must match the ordered visible patches, including
IDs, status, content and output bytes. A differently compacted history may
therefore be rejected. After the marker the probe accepts new agent text
chunks, tool and terminal updates, chunks for introduced entities and
state on each route. It validates the replacement's references using the host
projection. The old background list is historical only. An idle successor
may list a running Monitor or a terminal with no tool. An empty list
does not establish an exit. If a listed terminal exits or a listed tool
completes before the next state, retain the previous observation until a
consistent state arrives. Explicit exit status and output remain in the
saved suffix after removal from the list.

The fixture also exercises two readers with identical row counts across
an advance caused by another root. Only the reader with the current end
and prefix can extend the stored suffix. A verified retry of the same
result leaves the suffix unchanged. New children after replay, later user inputs and
unsupported events require separate evidence. Matching visible history cannot establish
provider retention, service-only inputs since the saved prefix or a live
publication frontier. The observation grants no authority to install a
base, subscribe a client, retry an input or change the recovery checkpoint.

### Isolated publication after resume

An ordinary resume can still report `Untracked` even with a verified
continuation. History import breaks the ordinary publication chain.
`NativeWriter.ObserveOn` is an in-process diagnostic with its own ACP v2
connection, outside the feed's subscribers. Only initialization is allowed.
No service switch creates it.

The observer rechecks the retained overlap and the saved continuation
before sending the previous projected history, one replay marker per
route, then the live suffix. Further calls verify the prefix already
sent and emit only additional rows. An empty advance can move the end
without another frame. Calls serialize per output. SQLite reads, host
requests and output writes happen outside the feed lock.

Each outgoing observer frame checks local writer ownership before
starting its write, including a child introduction, a terminal header
and the state following that header. Revocation stops subsequent frames.
A write already admitted can finish. No route lock spans output I/O.
Changes made only to the SQLite binding are checked at the boundaries
of the transmission. They can invalidate the result after frames have
already reached the isolated connection.

After sending, the observer checks the overlap and route again. The feed
checks ownership and rejects any successor service input or changed
receipt before and after output. A failed or interrupted transmission
requires a fresh connection. Already written frames cannot be recalled.
The position only witnesses writes on this connection. It cannot attest
to client processing, advance the shared feed, authorize recovery or
register a live subscriber.

#### Following the successor

`NativeObserver.FollowAsync` takes ownership of a diagnostic writer and
polls the retained host window. Each changed sample must extend the
previous observation under the same attachment and replay marker.
The worker commits the continuation separately from the original
dialogue, rechecks its prefix and sends the saved rows. A longer verified
suffix during output is eligible on the next poll. The last confirmed
position is local to this output and may lag the SQLite continuation.
An unchanged poll emits nothing. Losing the overlap, changing owners,
receiving a service input or failing publication stops the worker and
releases the attachment. Cancellation and the per-attempt deadline can
close a stalled observer pipe.

Codex may replay initial user and agent message headers with null
`_meta` where the original header omitted it. Only the comparison copy
of these initial headers treats the two forms alike. Message IDs, block
boundaries, nonempty metadata and update payloads remain significant.
Live session info, usage and available command updates are ordered suffix
rows. They never substitute for a root state.

[Scripted tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeFollow.cs)
pause the first write, inject an identical live chunk over adapter RPC,
advance a different root and inject another chunk. They also check
replay restart, local receipt changes, cancellation and writer replacement.
The [optional live probe](../tests/Gorynych.Tests/ClientV2FaceTests.NativeFollowLive.cs)
uses the same environment switches as NativeDialogueLive. It issues one
short prompt and replaces both host and conductor before reading the
session. The temporary directory printed by the test contains the
capture database, journal and separate JSONL observations. Keep those
provider artifacts local.

The optional `NativeFollowToolSteerLive` variant runs the tool and Steer on
the first host and retains source and live frames alongside the history.
See the [combined probe](native-cutover-review.md#tool-steer-and-replacement-on-one-codex-root)
for the observed refusal and the distinction between end_turn and tool exit.
On reordered Codex work this test first tries a separate
[one-shot hybrid output](native-cutover-review.md#isolated-hybrid-output).
Only that disposable connection receives the preview. It has no publication
position and cannot resume or send a prompt.

This is a bounded diagnostic. It repeatedly reads the retained window
and the previous dialogue, including on idle polls. It does not subscribe
to the steady-state publication path or recover beyond the retained window.

### Automatic checkpoints in the isolated writer

[The experimental loop](../src/Gorynych.Service/AgentHost.NativeDialogue.cs)
is selected only by supplying a dialogue feed to NativeWriter.RunAsync.
ArmDialogueAsync can associate a fresh route before its first prompt. Zero
is the predecessor of the first frame and cannot establish a history by
itself. The loop needs a fresh scope and a complete host cut. Existing
checkpoints, gaps, unverified sources and ownership conflicts stop this
attempt. There is no production flag for this mode.

Start the digest chain with the verified base digest. Each committed range
extends it with SHA-256 over the previous and next fixed-width ASCII hex
digests, including empty advances. The v2/ input digest binds the adapter,
chain and frozen input JSON. Cold read recomputes the chain during range
verification and validates the projection and echo joins before returning
anything. The explicit v1 digest remains readable. A writer never needs to
read back the full native graph per poll. A changed input array or a late
native Steer receipt invalidates the bounded serialized input cache even
without a new native position. Updating the digest still writes the bounded
input row. All database work stays outside the publication gate.

The automatic writer stages a candidate from the last successful commit.
It checks newly observed user echoes against complete ordered blocks and
their bindings. A partial echo, missing acknowledgement or lagging feed
defers the write. The next poll starts from the committed cursor. If the
source window has expired by then, the attempt stops at Gap. The feed
gate protects only admission of the immutable input revision, route and
publication frontier. A later publication belongs to a subsequent cut.

The initial installation and subsequent advances each use one SQLite
transaction for native data, proof, checkpoint and dialogue inputs. The
writer checks route token, expected cursor and preceding input digest
before accepting an unchanged poll. A receipt can update the inputs at
the same position. An empty advance still changes the chain. Input growth
uses the ordinary budget even during installation. A failure rolls back
the entire write, including any eviction. Only after success does Runtime
adopt the new chain and input revision. Cold read checks the graph and
inputs in one SQLite snapshot. This does not make the provider request
or the coordination receipt part of the capture transaction.

[Storage fault tests](../tests/Gorynych.Tests/NativeAtomicStorageTests.cs)
exercise the fresh-scope installer and the combined writer. A lost
response followed by a retry with a stale predecessor returns Conflict.
Reread the durable state before retrying. Reusing the current digest
at the same cursor requires identical serialized JSON. SQLite compares
the supplied text on that poll, so the comparison scales with input size.
Runtime remains responsible for producing the digest for new inputs.

Each required base, checkpoint, range, patch and input upsert must affect
one row. The tests inject both an aborted write and a silently skipped
row. Failure after archive eviction and reservation debit restores the
prior verified prefix, archived generation and both roots' balances.
The installer cannot use replacement headroom to fund the first inputs.

Usage, session information and command inventories occupy stream positions
but do not count as conversation entities. The last root state is returned
separately as historical evidence, including background references. It
does not establish that a process still runs after restart.

[Crash tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeDialogueCrash.cs)
terminate an isolated producer process at nine checkpoints. Before the
prompt acknowledgement there is no complete dialogue. A running tool and
its background reference survive. A sent Steer or an injected response
before receipt commit stays uncertain on keyed retry. After commit the
same ID is returned without resending. A forced error on updating the
inputs leaves the previous graph readable at position four. A successful
advance exposes position five with its message. Other cases include
installing an initial cut with inputs and waiting for a receipt after an
early echo. A service-only update can still be absent from a matching
historical prefix. Retry decisions always use coordination data.

[Live tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeDialogueLive.cs)
run only with GORYNYCH_LIVE=1 and the selected local adapter entry point
(GORYNYCH_CLAUDE_PROCESSING_ENTRY or GORYNYCH_CODEX_DIALOGUE_ENTRY).
They exercise a timed shell tool, insert-only steering and final idle,
compare client messages and tool/terminal patches, and check the ID-only
terminal introductions immediately before background state separately.
The tests use disposable service directories and real provider sessions.

## Evidence of steering consumption (#207)

Keep a successful handoff in `Handed`. A lost reply can leave `Claimed`
in the hosted queue or `Pending` in a standalone receipt. None of these
states authorizes another send. Starting a queued turn resolves a different
question. It cannot settle an earlier steer.

| Source | Individual evidence | Runtime decision |
| --- | --- | --- |
| Codex [app-server](https://developers.openai.com/codex/app-server/) and [codex-acp 2.17.0-gorynych.1](https://github.com/Phoenix-/codex-acp/blob/8128d321da63420705901fe37df0643ffb626252/src/CodexAcpServer.ts#L4117) | `turn/steer` acknowledges a turn ID. The extension can return the allocated client message ID before the matching user item appears. | Keep the ID for correlation. No per-input consumption receipt identified. |
| Claude SDK 0.3.355, Haiku 5.5, [adapter candidate](https://github.com/Phoenix-/claude-agent-acp/blob/0a267d784e3a5aa9ee74b0e0f7bceebb5cb0b50b/src/v2/session.ts#L1497) | A successful, completed live SDK result explicitly listing the submitted UUID is a candidate for provider completion. The adapter uses the list internally. | No individual completion evidence reaches Runtime over this ACP path. Keep the candidate disabled. |

The Codex [interruption test](https://github.com/Phoenix-/codex-acp/blob/8128d321da63420705901fe37df0643ffb626252/src/__tests__/CodexACPAgent/steering-v2.test.ts#L140)
models `injected` followed by interruption before a matching user item.
A matching item identifies a recorded input. Missing items cannot establish
a drop. This conclusion comes from the pinned contract and source review.

The Claude SDK probe used two identical priority-next messages during a
running tool. The following observations came from the storage investigation.

* Normal completion listed both UUIDs in the successful result.
* Cancelling both while queued left both UUIDs absent from replay.
* Cancelling after `requesting` produced cancelled lifecycle events and an
  `aborted_streaming` result listing both UUIDs. Both appeared in resume and
  session read, with the same `absorbed_mid_turn` evidence as success.
* Interrupting without cancelling queued input left both queued. A later
  success listed both UUIDs while replay exposed only the second.

Before enabling a Claude source, require a trusted live result, a successful
completed disposition, explicit UUID membership and an unambiguous binding
to the original session, attempt and service message. Exclude placeholders,
interrupted or dropped cycles, and fallback attribution when the list is
absent. Repeated evidence must be idempotent. Verify each member separately
even for identical text. This would establish provider completion only.
It cannot prove that the model understood or followed the instruction.
Until then, retain unresolved input and provide a user resolution path
before activating a bounded queue.

### Hosted Claude processing experiment

[HostedProcessingIsFencedBySourceAndAttempt](../tests/Gorynych.Tests/ClientV2FaceTests.HostedProcessing.cs)
uses a scripted Claude ACP v2 producer, an in-process adapter host and the
[SQLite source binding](submission-evidence.md#persisting-early-processing-observations).
The fixture supplies both the upstream relay and the conductor queue.
The local ACP v2 experiment below also enables them by explicit opt-in.

Runtime binds each claimed attempt and service message to a random source
before dispatch. It checks the current link and source immediately before
forwarding and on return, including negative replies. A lost reply or a
stale response leaves the claim unresolved. The host strips the source
before forwarding the request upstream. Only a negotiated live notification
can supply the result UUID. The host forwards it privately to the current
conductor without numbering or replay. The conductor checks the session,
RPC, host ID and source before scheduling SQLite work outside the RPC reader.
Up to 128 writes may be pending. Overflow or failure can lose evidence
and never authorizes another dispatch.

A notification before the reply can be buffered. Only a matching native
UUID from the bound attempt completes the join. Identical message text,
an injected reply alone and unnegotiated notices cannot do this.
Closing a route retires its token even on the same RPC. Already admitted
work retains its original source.

With [attempt negotiation](acp-v2.md), Runtime sends the existing random
`Claim.Attempt` to the trusted Claude adapter. The conductor removes
caller-supplied tokens. The bridge checks the injected echo against the
request before releasing a native ID to Runtime. Missing or mismatched
echoes preserve Handed without a native binding. A processed notification
must carry a valid attempt, even before the injected reply. SQLite checks
it against the current source, chat and native binding. A delayed notice
from an earlier attachment cannot settle a new claim even if both use
the same native UUID. A lost injected reply still leaves Claimed.

Without attempt negotiation, the relay stops forwarding UUID-only notices
when a different source reaches the same upstream session object. Subsequent
sends can remain Handed until a fresh session is established. There is no
automatic reconciliation of missed notices.

### Live Haiku check

[HostedHaikuSteeringAfterHostReconnect](../tests/Gorynych.Tests/ClientV2FaceTests.HostedHaiku.cs)
runs an in-process adapter host with a real Claude ACP subprocess. Set
`GORYNYCH_LIVE=1` and `GORYNYCH_CLAUDE_PROCESSING_ENTRY` to the built
prototype's `dist/index.js` and select just this test. It submits live
prompts from a temporary working directory using native Claude settings.
The test requests Bash `sleep 5` and sends two identical Steers during
a tool update in each turn.

With Gorynych aeaa67a and Claude ACP 5deb03f, Haiku 5.5 produced these
results on 2026-12-25, read through a fresh SQLite queue instance.

| Turn | Stored state | Individual processing proofs |
| --- | --- | --- |
| Before restart | 2 Consumed | 2 |
| Same host adopted by a new conductor, client resumed from start | 2 Consumed | 2 |
| Cancellation after both injections | 2 Handed | 0 |

One host launch, two sources and six distinct attempts and native IDs
were observed. The client received no private processing notification.
This exercises a planned conductor restart between turns. A conductor
that already marked a host gone rejects its return. The test does not
cover a lost injection reply or recovery of notifications missed while
disconnected.

### Pending input after reconnect and explicit dismissal

[HostedPending.Restore](../src/Gorynych.Service/HostedPending.cs) reads
one authorized chat incarnation from Coordination, independently of the
host link, client cursor and evictable journal. Its ordered list preserves
pending IDs, kinds, exact envelopes and revision order as arranged by the
queue. The single steering slot refers only to the last steering set if
that revision is still visible. An unknown head or removal of that entry
leaves the slot empty even after receipt expiry. Older steering entries
remain in the ordered list. The [AHP test face](../tests/Gorynych.Tests/AhpFaceTests.HostedQueue.cs)
uses the slot and the queued subset for its 1.0 reducer.

Only the original actor sees a local confirmation handle for an unresolved
Steer. The caller must authorize the chat and actor again at confirmation.
The handle captures the displayed revision and attempt. A later retry
on the same revision invalidates it. Explicit confirmation releases the
presentation obligation. It cannot retract a send, authorize a retry or
establish consumption. Refresh from committed state after success, including
an idempotent repeat. The handle is internal and must stay off the wire.

The AHP fixture replaces the face between commit and notification. On
resubscription the dismissed entry is absent, the edited queued input
survives and a later proof settles the hidden receipt. The hosted ACP
tests exercise proof before and after the handoff reply and loss of that
reply. In the live Haiku cancellation check, dismissing the second of two
identical Handed entries leaves only the first visible and the singleton
empty. The second keeps its original claim without a consumption proof.

The ordinary AHP face has no dismissal action.
Permanent retirement requires an external owner to fence new dispatch,
drain in-flight work and verify the end of independent obligations before
calling Retire. A routine close, archive or reconnect never does this.
See [retention and budgets](hosted-input-retention.md).

### Local ACP v2 pending steering

The experiment is off by default. Launch an isolated service with a separate
pipe and data directory. Use a Claude ACP build with the
[attempt extension](acp-v2.md) for individual processing evidence. The
current-user pipe is the trust boundary. Local applications with access to
that pipe share one actor. No client-supplied actor or machine peer can
opt into another identity. Only attached, writable Claude ACP sessions
can use the extension. No editor changes or automatic dispatch on resume.

```text
Gorynych.Service --pipe demo --data <isolated-directory> --hosts on --acp-v2 --upstream-acp-v2 claude-acp --hosted-steering --claude-acp-executable <adapter>
gorynych-test --pipe demo --acp-v2 pending <session>
gorynych-test --pipe demo --acp-v2 steer <session> <text>
gorynych-test --pipe demo --acp-v2 dismiss <session> <pending-id>
```

Use an existing session and an active turn for steering. The console
client resumes the session, prints the pending ID before sending and
asks for the literal word `DISMISS` before hiding a selected entry.
A fresh `steer` command creates a new ID. Check `pending` after an
uncertain answer. Repeating the command can send a second message.

The [ACP v2 extension](https://agentclientprotocol.com/protocol/v2/extensibility)
uses `capabilities._meta["gorynych/pendingSteering"] = true` on both
sides of initialization. The client must negotiate it on every connection.

* `_gorynych/pendingSteering` accepts `sessionId`. Its response contains
  `incarnation` and ordered `items` with `id`, `state` and text `prompt`
  blocks. The first read establishes a durable random incarnation on the
  session record. Claimed and Handed items may have a one-use UI
  `confirmation` valid only in the most recent snapshot on this connection.
  The attempt, service message ID and native proof remain private.
* `_session/steering` accepts plain text blocks with
  `_meta.steering.idleBehavior = "promptRequired"` and
  `_meta["gorynych/pendingSteering"] = { "id": "...", "incarnation": "..." }`.
  This path claims the revision before dispatch. Ordinary Steer requests
  still use the existing path. An injected reply establishes handoff.
  Pending listing is a snapshot, so refresh after a change.
* `_gorynych/dismissSteering` takes `sessionId`, `id`, `confirmation`
  and `confirmed: true`. A successful commit returns a fresh snapshot.
  Reconnect and refresh after a lost response. Dismissal releases the
  queue copy only. The harness transcript and journal have separate lifetimes.

Only explicit session deletion with a positive adapter response authorizes
retirement of this text-only incarnation. While holding the lifecycle gate,
the conductor records Closing before removing the catalogue row. It releases
the gate before waiting for dispatch leases. A restart with the experiment
enabled finishes recorded drains, checking the incarnation before touching
a surviving catalogue row. If the process dies before Closing commits,
the outcome is unproven and the stored input remains. A missing native
listing, a hidden session and a lost delete reply cannot authorize a purge.
Use the same database path across writers and keep the adjacent lease files.

## Mixed steering and queued input

[MixedSteeringAndQueuedPromptSurviveLateReplyAndReconnect](../tests/Gorynych.Tests/ClientV2FaceTests.NativeTrace.cs)
uses a scripted v2 producer over the host link with each journal writer.
During an initial execution, Runtime submits insert-only `s1`, a client
submits keyed `session/prompt` `q1` behind the turn gate, and Runtime
submits insert-only `s2`. The producer emits idle and answers `s2` with
`promptRequired`. A second client resumes with replay and retries `q1`
while the first client remains attached. The test withholds the injected
reply for `s1` until after resume.

* The pending retry of `s1` returns uncertain. The settled retry returns
  injected with the same message ID. There is one attempt for each steer.
* Only the initial prompt and `q1` start executions. Both requests for
  `q1` return the same message ID. Runtime never promotes `s2` to a prompt.
* The live insertion result associates `s1` with the initial prompt in
  this trace. Its publication precedes that prompt's end marker. The
  journal may already contain `q1` when the deferred marker arrives.
  Match ends by prompt ID. Row adjacency cannot establish ownership.

This is a Runtime test for a future AHP projection. It does not exercise
an AHP queue, disconnect the submitting client, or prove that the model
consumed the accepted insertion. The receipt can recover the service
dispatch association described below.

## Combined trace and cutover decision

[NativeTraceAcrossHostLossAndColdRebuild](../tests/Gorynych.Tests/ClientV2FaceTests.NativeTrace.cs)
crosses the real host link with a scripted ACP v2 producer. The eight cases
vary the compatibility journal writer, whether the producer's Steer reply
arrives before host loss and whether Coordination records a final report
delivery result before restart. The two acknowledgements are independent.
A real prompt starts the execution. The producer counts prompt and steering
requests separately. A concurrent client attaches to the same parent with
and without replay. The test compares all seven source patches, including
an explicit null and the two different chunk kinds, against observations
taken before conversion.

| Evidence | Live and attach without history | Full replay before loss | Rebuild from deliberately sparse history |
|---|---|---|---|
| Tool and child | Live patches join the committed assignment. An attachment without history gets no historical tool | The two patches still identify the tool, child and assignment | The sparse transcript alone loses the edge. A recorded SpawnOrigin restores it for the original generation |
| Background | The terminal is introduced before the first reference. Native idle closes the observed interval | The current monitor is still addressable | A replacement producer reports an empty list. No monitor is inferred from old history |
| Content | The v2 observer receives one original tool chunk and one compaction delta | Tool content expands into a compatibility snapshot. The single compaction delta survives | The producer omits both. Missing content cannot be reconstructed |
| Client Steer | A withheld reply leaves the service handoff pending | Observing history does not redispatch | Retaining receipts within the window returns the original ID and either injected or uncertain, including after host replacement |
| Report Steer | A separate delivery claim is seeded after host replacement | No prior report is part of this replay | The same message ID and text give uncertain after dispatch alone and completed after durable settlement. The attempt ID survives in both cases |

The fixture creates the child relationship directly through SessionStore and
uses a real ReportStore claim, capture and dispatch transition. It does not
launch a second harness or send a report through MCP. For cold recovery it
replaces the cache from an empty HistoryCatchUp basis, clears both host
cursors and keeps the receipt sidecar and Coordination database. This is a
controlled loss experiment. Compare with the storage investigation in
`terra/journal-cold-rebuild` at `ea86f83`, especially JournalObligationTests.
The test does not run an AHP client or prove arbitrary transcript fidelity.

**Foreground and delivery.** Two additional cases release the withheld
Steer response after reconnecting a client, once per writer. During a pending
Steer the current upstream connection can report idle with a stop reason
for the exact conductor prompt. This requires an acknowledged native message
and a continuous running interval. The private correlation travels on the
existing foreground snapshot independently of diagnostic observation.
A stale prompt or an uncertain interval cannot close the live turn early.

Live and resumed ACP v2 clients see idle with the monitor still listed.
Steer remains outstanding and the journal end still waits for settlement.
A late acceptance publishes the insertion before the journal end without
sending a second stop reason. Idle alone never proves insertion.

**SpawnOrigin handoff.** Coordination owns the original ChildId, immediate
ParentId, creation AssignmentId and initial Generation. ParentRoute identifies
the root session. ParentExecutionId needs independent execution evidence.
NativeToolCallId and ToolEvidenceSource describe a verified tool association.
RuntimeSpawnLinks scopes patches by root, immediate parent and tool ID.
It reports the source field for a unique successful result matched against
the committed assignment. All four optional fields can remain unknown.
A continuation must not replace the creation generation.

[SessionStore](storage.md) commits the creation identity with the assignment.
The managed spawn result carries the generation of the original commit
through the service response and MCP text block. RuntimeSpawnLinks.Record
takes it from the structured result. Never look up the latest generation
to complete an old response. A legacy result without generation can still
support display against a matching assignment but cannot enrich storage.

The four late-reply cases pass generation through rawOutput or content.
After restart, Restore reads the exact child and generation, checks the
root route and immediate parent, and recovers the tool ID and evidence
source. The eight legacy controls recover no tool. A separate reuse test
delivers old evidence after eviction and recreation with the same child and
assignment IDs. Only the original generation gains the link.

[ManagedSpawnReturnsCreationGenerationForNativeToolEvidence](../tests/Gorynych.Tests/SpawnInitiationTests.cs)
runs the managed MCP handler and conductor with test agents and wraps the
returned blocks in a scripted native tool update. Production enrichment
still requires a reliable source of complete, unambiguous calls. The
diagnostic observer never drives writes. Historical evidence grants no
routing authority.

**Decision for #207.** Keep the current compatibility writer and client
selection independent of native cutover. For the [AHP 1.0 and 1.1 output
requirements](session-event-sufficiency.md), persist the verified join of
the parent route, execution, tool call, child and assignment before the only
supporting patch can be evicted. Preserve ordered submissions and the native
message binding independently of the visible echo. Preserve report and
attempt identity through final settlement. A queue slot, tool title, matching
text or a surviving parent ID cannot supply these facts. A missing edge must
remain unknown. Validate a compatible reader and reconstruction of these
facts before enabling the dependent projection. This experiment establishes
a retention requirement, not a particular new journal encoding.


## Retry and host replacement

Cold reconstruction has an independent coverage requirement. A native
transcript can omit accepted steering inputs or include their text only in
internal request data. Treat neither a text match nor an empty paginated
history as proof of insertion or non-insertion. Keep ordered input blocks
intact, including adjacent text blocks. A rebuilt history invalidates its
previous cursor even if the row count matches. Keep acceptance receipts
outside that history. The current retry window is 24 hours since the last
receipt update, provided the sidecar survives. After that, retention can
depend on the original message ID still being present.

Keep the current paths distinct when interpreting tests.

| Entry | Current guarantee | Missing proof |
|---|---|---|
| ACP v2 keyed prompt | ClientConnection consumes the key and Conductor.PromptV2Async uses a service receipt. A pending result can remain uncertain | Native insertion on the other side of a lost handoff |
| Client steering extension | SteeringAsync creates a new message ID and respects prompt-required behavior. An uncertain reply is surfaced | A stable cross-host insert-only retry contract. An extra field on this RPC does not enable the prompt receipt path |
| Mailbox steering | Coordination supplies a stable message reference and records handoff | Keyed native deduplication across changed hosts |
| [Internal insert-only operation](../src/Gorynych.Service/Conductor.Runtime.cs) | Reserves a session-scoped `steer:` receipt before dispatch on an existing route. Records `Handed` only after an injected result and local publication. Pending returns unknown | No public keyed steering negotiation or producer reconciliation yet |

The internal operation uses the [existing receipt window](../src/Gorynych.Service/SessionJournal.PromptReceipts.cs).
Each lookup refreshes the timestamp. Beyond 24 hours a receipt may be evicted
if its message is missing from retained history. Preserve sidecars and hold
time fixed inside the window for a cold rebuild comparison. Test history
dependence after expiry separately. A caller must not switch delivery modes
or keys to retry an ambiguous submission.

### Execution at dispatch

When the service forwards a client prompt, it allocates an execution GUID
for that handoff. The session feed holds the GUID, prompt ID, prompt
message ID and source RPC until the client turn releases ownership.
Multiple insertions targeting this handoff share the GUID. A fresh handoff
gets a fresh GUID even if a caller reuses a prompt ID.

The internal keyed insert-only operation captures this association under
`ForwardGate` immediately before the steering write on the same connection.
Only after an injected response and local publication does the service
save the three IDs in the optional `dispatch` field of the `steer:` receipt,
in the same atomic replacement as the transition to `Handed`. The insertion
has its own message ID. The RPC and the in-memory turn key stay local.

A retry recovers this association from the sidecar after host replacement
or history rebuild. Missing or incomplete evidence, including a legacy
receipt or a handoff without a known client execution, leaves `Dispatch`
null. Deduplication still follows the receipt state. A crash before
settlement can leave a pending receipt with an unknown outcome.

The same receipt can independently carry a [negotiated native message
ID](submission-evidence.md#native-steering-correlation) even when no
service execution is known.

The dispatch association records the service's target at write time. It cannot establish
native consumption, an agent step, or a terminal outcome. Do not recover
it from a prompt still awaiting its end marker, the current link on reply,
or a matching transcript. No public wire fields change.

For each authority, record what its receipt proves. A retry of an accepted
operation returns its original identity. If the operation may have reached
the producer, reconcile at the same authority or return unknown. Only a
proven pre-dispatch failure permits a new dispatch without producer support.
Never turn a failed insert-only request into a queued prompt automatically.
Keep outstanding obligations outside evictable transcript history.

## Evidence before switching the path

- [Host-loss fixture](../tests/Gorynych.Tests/ClientV2FaceTests.Runtime.cs)
  opens a tool during a scripted native execution. The producer counts a steer
  and withholds its reply until host loss. Reattach and replay must leave both
  insertion and execution counts unchanged with either writer. The test
  verifies an actual replacement connection and then retries the same key.
  The lost response remains unknown. The acknowledged control recovers the
  original ID. A separate service restart exercises a persisted acceptance.
- [Native observation fixture](../tests/Gorynych.Tests/UpstreamV2ConnectionTests.cs)
  compares ordered patches against producer input for two reverse-order spawn
  results, two live terminals after foreground completion and one terminal exit.
  The separate child-link test exercises conflicting claims and absent proof.
- The [terminal fixture](../tests/Gorynych.Tests/ClientV2FaceTests.Runtime.cs)
  compares native background transitions against the current host and ACP v2
  clients at live attach and resume with and without history. A child terminal
  is introduced on its own route before the parent carries its state.
  This tests protocol delivery with a scripted producer, not Zed rendering.
- Before exposing keyed insert-only retry to clients, interrupt before dispatch, after
  native insertion and after acknowledgement. Repeat across host changes.
  Compare the producer's execution and insertion counts independently. Include
  two deliberate same-text submissions with different keys.
- Before switching projections, compare native input with live, resume without
  history, full replay and cold rebuild. Require explicit gaps for lost facts.
  Compare against the storage owner's independent rebuild with preserved
  receipts. Introduce a compatible reader first if new durable facts require it.
