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
the same budget. They have no automatic purge. Copying a large tail can
increase transient WAL usage and time under the writer lock. See the
[capacity policy](native-cut-storage.md#background-capture-experiment).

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

Both replay markers arrived in every accepted case. The tests deliberately
assert the current blind spots. Tighten those assertions when the reader
starts rejecting affected views.

### Gate for automatic selection

Carry source evidence of each range, including the requested predecessor,
connection, root, end and expected row count. Verify before committing.
Record each accepted range including empty advances atomically with its rows
and checkpoint. Check coverage from the installed base through the checkpoint
before emitting history. A count computed only after receipt cannot detect
an already truncated reply. Counts alone also miss substitutions. Check the
base and ordered payload against independent source evidence. Preserve the
distinction between an unverified legacy view, a proven empty advance and a
detected gap. A failed preflight must leave the compatibility path available.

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
supplies one. The database has no row for empty advances, so the helper
cannot distinguish adjacent empty advances from a merged empty range.
Check intermediate checkpoints live when those boundaries matter.
