# Native ingress storage experiment

[SQLite implementation](../src/Gorynych.Service/SqliteNativeIngressStore.cs)
of the Runtime pull contract. The opt-in capture worker uses a dedicated
diagnostic database. Only an explicit caller can supply the base installer
to the experimental host reader. The worker has no installer. Neither
operation changes the service journal or the primary service database.

## Ordinary stream

An immediate SQLite transaction serializes the checkpoint comparison and
the entire write. A checkpoint belongs to a local adapter and root. Its
connection and position identify the upstream read boundary. The original
host is provenance. Each stored patch keeps its session, owner, history
flag, optional foreground interval and original JSON values before ACP
conversion. Order by next position and ordinal within the connection.
The connection counts other roots too, so no per-row host position can
be inferred. An empty filtered batch can advance the checkpoint.

After conflict or uncertain I/O, read the durable checkpoint and request
a fresh batch. Never reuse a previous batch with a different expected
cursor. A gap leaves the checkpoint unchanged. Neither its high-water
mark nor a client replay or host delivery cursor supplies a state snapshot.

## Installing a confirmed base

[InstallBase](../src/Gorynych.Service/SqliteNativeIngressStore.Base.cs)
matches AgentHost.NativeWriter.InstallBase. Runtime must establish that
the snapshot comes from a continuously observed source. The store freezes
the existing host cut envelope and validates its projection and route
before taking the SQLite writer lock. Structural validation alone cannot
prove provenance.

1. Check the current route token, upstream GUID and database budget inside
   an immediate transaction. These checks also apply to retries.
2. An identical active base at the same cursor returns Unchanged even if
   a lost response was followed by more patches. Preserve the newer tail.
   Different content at that cursor conflicts. Retired bases do not count.
3. Otherwise compare the expected checkpoint with the durable checkpoint.
   Never regress on the same connection. A new connection can have a lower
   position. A stale writer must discard the snapshot on conflict.
4. Save the previous checkpoint, original host and optional base in
   native_retired_views. Copy the old patches to native_retired_patches
   under that view ID and remove them from the active tail. Returning to
   the same GUID can reuse positions without overwriting the old recording.
5. Write the new base and checkpoint, check the page budget again and
   commit. On failure, rollback covers the archive as well. After uncertain
   I/O, reread the view before deciding whether to retry.

The constructor creates the additional tables on older capture databases.
Existing checkpoint-only streams need no rewrite. Archives count against
the same budget. Automatic eviction is opt-in. Copying a large tail can
increase transient WAL usage and time under the writer lock. See the
[capacity policy](native-cut-storage.md#background-capture-experiment).

### Optional archive eviction experiment

An offline owner can opt in by passing the same positive
`replacementReserveBytes` and `maxBytes` to **every** writer on a disposable
capture database. The default reserve is zero and preserves all archives.
No service flag enables eviction. Back up diagnostic evidence before opting in.

- The hard bound remains page_count times page_size. Ordinary patches and
  diagnostic tail writes additionally leave the reserve available, counting
  reusable freelist pages as available space. Route registration uses the
  hard bound so a replacement host can attach. Revocation stays exempt.
- Under pressure, remove the oldest retired view across all roots by local
  row ID, together with its patches and ranges. An ID can be reused after
  eviction. Never use it as an external cursor. Active roots, diagnostic
  tails and coordination data are outside the eviction set.
- A validated replacement can spend the reserve. If an attempted installation
  crosses the hard bound, roll back to the installation savepoint, free old
  archives and retry. When even the previous live view cannot be archived,
  replace it directly in the same transaction. This can leave no historical
  diagnostic copy. The new base is subject to the same fence and checkpoint
  rules. An oversized replacement or I/O failure rolls back the evictions too.
- After spending the reserve, ordinary growth can remain blocked until a
  smaller replacement or a budget increase. There is no guarantee that an
  arbitrary replacement fits. An ordinary batch that crosses the hard bound
  fails without a retry, even if deleting archives first could have helped.
  Free pages are reused without VACUUM. A lower
  limit than the existing file size needs separate offline maintenance.
  Retrying and deleting under the writer lock can increase WAL and latency.

See [archive pressure tests](../tests/Gorynych.Tests/NativeArchiveBudgetTests.cs)
and [the workload measurements](native-proof-cost.md).

### Historical dialogue across a connection change

The ordinary installer can retry the identical base. Once a scope has
saved dialogue inputs, a different standalone base returns Conflict.
Replacing just the graph would strand the old input bindings and invalidate
the last readable history. A matching root and numeric position on a new
connection do not establish that the graph is a continuation. InstallDialogue
remains restricted to a fresh scope.

ReadReplacementDialogue reads the active successor token and connection,
predecessor checkpoint, verified ranges and input revision in one SQLite
snapshot. It requires different connection GUIDs. Return the predecessor's
cursor and input digest together. Inputs can change without cursor motion.
A replay observation must revalidate both, the live link and the attachment
before acting on a sample. Revoking the successor leaves ordinary historical
reads available. The predecessor cursor is never a live cursor on the new
connection. This read neither advances a checkpoint nor authorizes delivery.

[The replacement regression](../tests/Gorynych.Tests/ClientV2FaceTests.NativeDialogueBudget.cs)
uses a real scripted prompt and Steer, then a different host with a valid
independent cut ending at the same position. It checks the original transcript
after rejected installs, attachment renewal and revocation.

### Retaining a successor observation

The storage experiment accepts a Runtime observation through
`CommitContinuation`. Runtime checks the replay overlap from the beginning
on every sample. SQLite stores one successor per scope in
`native_continuations`, created on first successful write. The row binds the
old checkpoint and input digest to the new attachment, replay marker and
complete observed suffix. The suffix uses the existing host range codec.
The capture checkpoint, graph and published inputs remain unchanged.

Inside one write transaction, check route ownership and the predecessor
revision even for retries. Each delta names the exact previous end and
range proof. Both must match the saved suffix before growth, even after
an empty advance. The previous count plus the delta length must equal
the new proof count. Reconstruct the entire suffix and verify the result,
preserving identical chunks.

After a lost reply, a retry on the same attachment can return Unchanged
at the saved end. Verify the claimed starting proof against the retained
rows and the entire result against the saved proof. This exception never
permits growth. A full sample omits both previous fields and reproduces
the whole saved prefix at its old end. A new attachment on the same
connection requires a full sample.
Changed markers and other successor GUIDs
require separate reconciliation. No implicit reset is available.

`ReadContinuation` verifies the predecessor and the saved suffix together
in one read transaction, including after revocation. A failed verification
yields no continuation.

The overload taking a Runtime observation also checks the active route
token and connection, the token saved with the suffix, the predecessor
checkpoint and input digest, the marker, end, full range proof and root
state. It returns rows from SQLite. A new attachment over the same
connection must first commit a verified full sample. A stale observation
fails even when only the end changed in an empty advance.

The suffix accepts live root rows without an owner and live child rows
owned by the root. Preserve their order and foreground intervals. Only
root state updates determine the last root state. Reject replay markers,
history and inconsistent owner IDs. Runtime verifies child announcements,
tool links and the historical overlap separately.

A matching snapshot establishes agreement at read time only. Before
registering a live tail, Runtime still needs to check the route and the
publication boundary, including service inputs that may leave the native
cursor unchanged. The observation grants no recovery, dispatch or
publication authority. It cannot certify missing service inputs or let a
reader skip a lost replay window. Runtime activation remains separate.

Each extension rewrites the bounded suffix under the ordinary capture
budget. Cost scales with the full observed window. The
[storage test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeContinuation.cs)
supplies synthetic observations over a scripted predecessor and checks
rollback, stale samples, lost replies, repeated chunks and cold reads.

### Checking publication after replacement

See the [cutover review](native-cutover-review.md) for live coverage,
independent cold-copy checks and remaining restrictions.

The diagnostic `NativeWriter.ProbeContinuationAsync` reads the bound
continuation before entering the feed gate. Under the gate it checks the
current writer, route, RPC and exact published cursor. It registers no
client. The outcomes describe only that instant.

- Unavailable covers a missing or stale observation, wrong writer or retired feed.
- Untracked means there is no continuous publication chain on that route.
- CursorMismatch includes sparse advances. This probe requires equality.
- ServiceInput means the successor has service inputs or receipt revisions
  outside the saved predecessor. Even an unchanged native cursor cannot
  account for them.
- Aligned requires a matching frontier and no such successor input. This
  is a diagnostic result only. It grants no right to attach a live tail.

An ordinary resume currently returns Untracked in the scripted replacement
tests. Ingress drops publication tracking at replay boundaries and history.
A tree may still interleave history with live events after its first marker.
Neither that marker nor the stored end proves publication to the feed.

A replacement observer must also check `SessionFeed.HasSuccessorInput`
under the feed gate before and after sending. It stays true for the
lifetime of the feed after a local prompt or Steer append, or a notified
receipt change. The generic publication path marks service prompts
explicitly, including mailbox batches, reports and child tasks. Imported
history and upstream echoes do not establish local authorship. Rejecting
a prompt before append leaves the flag unchanged. A failure after append
keeps it set, including when native publication tracking is absent or
later discarded. Replacing history cannot clear it.

This is a local veto. A new feed starts with no knowledge of previous
in-memory publications. An empty flag cannot establish continuity across
restart. An observer acknowledgement must be tied to the exact subscriber,
route and verified range it actually sent. It cannot seed the ordinary
publication cursor or establish client receipt.

For continuous native replay, sample the copy-on-write input array and the
feed's receipt revision before reading evidence. Recheck both under the gate
after looking up the published cursor. If a revision changes during preflight,
remove the tentative tail before any history goes out. Dialogue preparation
uses the same check. This detects notified local changes, without making
receipt persistence and publication a single transaction.

## Reading one consistent view

ReadView(scope) reads checkpoint, active base and ordered patches from a
single deferred read transaction. No checkpoint yields null. A null Base
means the stream started at connection origin. A non-null Base covers
the projection through Base.End inclusive. Apply Tail exactly in order
and use Checkpoint for the next pull, even when Tail is empty. The caller
owns fresh JSON nodes. An in-flight writer can only change a later view.

The reader rejects a mismatched base cursor, foreign connection or owner,
overlapping batches and missing ordinals inside a batch. Sparse positions
are legal. The patch rows alone cannot prove that a whole batch or its
last row was never lost outside SQLite. Retired views and incomplete
post-resume observations are never read as active state.

[Tests](../tests/Gorynych.Tests/SqliteNativeBaseTests.cs) cover rollback
at checkpoint update, capacity, stale tokens, retry after tail growth,
return to an earlier GUID, diagnostic isolation and concurrent readers.
Set GORYNYCH_NATIVE_CUT_PROBE to a capture database to exercise a synthetic
producer over captured patches. The storage probe opens the source
read-only and performs all installations on a temporary SQLite backup.

## Eligibility for experimental native replay

The private host response carries optional rangeV1 evidence under the
existing nativeRead or nativeBase metadata. [NativeRangeProof](../src/Gorynych.Service/NativeRangeProof.cs)
uses SHA-256 over an ordered UTF-8 JSON array containing a version tag,
connection, root, predecessor position, end position, count and ordered
rows. Each row includes session, owner, history, foreground interval and
the original update. The base uses predecessor -1. Object order matters.
Both endpoints use the same JSON writer. No public client fields change.

The host computes the evidence before serializing its response. The
decoder checks the caller's predecessor and the decoded content. The
writer checks again against its frozen copy before committing. For every
verified advance it writes one native_ranges row in the same transaction
as the checkpoint and patches. Zero-row advances count. No-op polls do
not. A new base archives those ranges with the old view. The base proof
travels in the stored snapshot. Old captures acquire the empty table on
open. Their missing evidence is never reconstructed from local rows.

ReadVerifiedView reads one SQLite snapshot and requires a checked base
and an unbroken sequence of verified ranges ending at the checkpoint.
It checks each row's actual range and ordinal as well as range counts
and payloads. Missing evidence, gaps and invalid content prevent replay
before any notification. ReadView remains available for diagnostics on
legacy data. A fresh checked cut can restore eligibility. Treat a null
verified view as ineligible, without concluding that the history is empty.

This tests consistency since the host sampled its window. It cannot
establish completeness before ingress, authenticate an untrusted host,
or prove that the live feed has published the same events. A separate
publication check under the feed gate remains mandatory. The ordinary
resume path and capture worker still do not select native replay.

### Route ownership at read time

ReadVerifiedView(scope, attachment) checks the active route token and
connection GUID in the same deferred transaction as the checkpoint,
base and range evidence. Revocation, a superseded token on the same
connection or a new connection still pointing to the old base returns
null. The overload without an attachment checks stored content only.

This check is valid at the SQLite snapshot. The returned view cannot
revoke itself if a different process replaces the route after that read.
The owner still has to revalidate local route and publication under the
feed gate and coordinate external ownership changes. Keep database I/O
outside that gate. [Route tests](../tests/Gorynych.Tests/NativeVerifiedRouteTests.cs)
exercise concurrent replacement, revocation and connection reuse.

### A connection can advance on another root

CoversPublication accepts the verified checkpoint or the exact boundary
before a suffix of verified zero-row advances for this root. That boundary
is the end of the last nonempty range, or the base end for an empty tail.
Both cursors must use the same connection and root. The route owner must
still validate the attachment and the live frontier under the feed gate.
A diagnostic view, a missing publication or an arbitrary older cursor
cannot authorize replay. A mixed range can end with another root's frame.
If the published position falls inside that range, decline replay. Counts
alone cannot establish which positions belonged to which root.

## Independent completeness check for native replay

[NativeCompletenessTests](../tests/Gorynych.Tests/NativeCompletenessTests.cs)
characterizes the experimental reader at b2d527a. Run the test filter
`FullyQualifiedName~NativeCompletenessTests` on Gorynych.Tests. It needs no
live provider or production database. The test uses both adapter names with
a scripted ACP v2 producer. The results describe failure detection under
deliberate fault injection. They do not measure loss rates in real sessions.

The producer defines the input frames and pull boundaries before starting
the schedule. The observer only signals arrival. The expected rows come
from the producer, independently of native ingress, both journal writers
and SQLite. In this fixed schedule every notification consumes one position.
Private discontinuities and reconnects would require explicit boundaries
from the source. Never infer those positions by counting arbitrary client
updates.

The fixture starts two roots and announces a child. It installs a one-row
base through the host codec. It then pulls six ranges through that codec
and commits them through the bound SQLite writer. The ranges have 3, 0,
2, 3, 1 and 0 rows for the selected root, including its child. Interleaved
updates on the other root explain the empty ranges. The final position
is 15. Equal text chunks and a reused message ID across routes must retain
their multiplicity and ownership.

The test checks live batches and a reopened projection. A separate raw SQL
reader checks the snapshot, checkpoint, batch boundaries, ordinals, routes,
history flag and JSON against the schedule. Each storage fault is introduced
on its own SQLite backup. A second writer receives an altered private host
response before commit. For accepted views the test also exercises ACP v2
replay through a fresh Conductor. It supplies the publication cursor explicitly
and checks the ordered message chunks, child announcement and tool patch.
This is a scoped comparison of historical events. Current state and replay
initializers have different semantics.

| Fault | Ordinary reader | Independent check | ACP v2 history |
| --- | --- | --- | --- |
| None, including both empty ranges | Accepts | Matches | Matches |
| Remove interior ordinal | Rejects | Detects | No replay attempted |
| Remove last tool row, entire two-chunk batch, child chunk or final root chunk | Accepts | Detects each | Incomplete |
| Replace text with different text at the same ordinal | Accepts | Detects | Changed |
| Shift a range start into an empty interval | Accepts | Detects | Unchanged |
| Change base state from idle to running | Accepts | Detects | Unchanged, state excluded |
| Replace two chunks with an empty host response before commit | Accepts | Detects | Incomplete |

Both replay markers arrived in every accepted case on the baseline. The
current test requires zero history frames on all damaged copies. It also
deletes intermediate and final empty advances and changes the count and
digest independently. The altered host reply fails decoding. Removing the
evidence simulates a legacy peer whose suffix is diagnostic only.
[Additional tests](../tests/Gorynych.Tests/NativeRangeProofTests.cs) cover
legacy upgrade, rollback, mutation after decode and archival.

### Reusing the test oracle

[NativeRangeOracle](../tests/Gorynych.Tests/NativeRangeOracle.cs) reads
one SQLite snapshot without invoking the capture reader. Provide the
expected scope, optional base end, final checkpoint and contiguous ranges
from the independent producer. Start at position zero without a base.
Each range owns the ordered rows in (After, Next]. Include empty advances
and omit no-op retries. Freeze expected JSON before passing messages to
the system under test. A null result means the observable rows and
coordinates agree. A diagnostic string identifies the first difference.

The helper checks the base coordinates. The fixture separately verifies
its content. It compares a foreground interval only when the caller
supplies one. The independent patch query deliberately ignores native_ranges.
It cannot distinguish adjacent empty advances from a merged empty range.
Check intermediate checkpoints live and exercise the verified reader too.
