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

## Retirement experiment on 2026-12-25

[NativeLifecycleTests](../tests/Gorynych.Tests/NativeLifecycleTests.cs)
runs on temporary SQLite backups. Set `GORYNYCH_LIFECYCLE_COPY` to an offline
capture with diagnostic batches. Run the following to attach a TSV with
byte counts and elapsed milliseconds to the test result.

```sh
dotnet run -c Release --project tests/Gorynych.Tests -- --filter FullyQualifiedName~NativeLifecycleTests --report-trx
```

On Phoenix-PC the pilot copy contained 12 ordinary patches and 1,500
diagnostic batches from 12 roots (3,428,899 UTF-8 bytes of rows_json).
The test uses up to 1,500 batches within 4 MiB as opaque payload in
synthetic state updates on one test root. Each cycle appends those rows
and installs a single synthetic state containing the same payload.
This exercises storage costs only. The observations cannot certify a
host cut or establish the completeness of any resumed conversation.

Each mode started from a separate 3.98 MiB copy. All figures below are
from eight cycles per mode in one Release run. The database column is
page count times page size after cycle eight, including free pages.
File sizes are the highest observed immediately after installation,
before optional cleanup. They exclude SHM and transient intratransaction
peaks. A pinned reader held one read transaction through all eight cycles.

| Mode | Database MiB | WAL MiB | DB file + WAL MiB | Median install ms | Median transaction ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| Retain archives | 62.55 | 14.08 | 76.64 | 149 | 86 |
| Retain with pinned reader | 62.55 | 90.00 | 93.99 | 442 | 401 |
| Delete test archives after commit | 17.82 | 10.70 | 28.52 | 144 | 94 |

A temporary stopwatch measured from return of BEGIN IMMEDIATE through
return of Commit, including any commit-time checkpoint work. This is
an approximation of writer occupancy. The committed probe reports the
whole InstallBase call, excluding the append and cleanup transactions.
A second run without the stopwatch reproduced the final file sizes.
Timing is workload and machine dependent. Eight samples do not establish
a latency target.

The retained database grew by about 6.86 MiB per cycle after cycle two.
Deleting retired patches and views for the test root allowed SQLite to
reuse pages from cycle three. This did not require vacuuming. A separate
attempt with the budget fixed at the current page count rejected an
oversized replacement. Reopening kept the prior base, appended tail and
checkpoint. A page budget alone cannot bound the WAL or ensure space for
another replacement.

**Recommendation.** Keep read transactions short. Release the snapshot
before waiting on a client or network. Treat retired views as optional
diagnostics once a verified replacement has committed and any separate
coordination obligations have been preserved. Prefer skipping archival
for ordinary cache replacement in a future experiment. Bound opt-in
archives separately and reserve disk headroom for the WAL. Never use
this policy to discard the active base, its uncovered tail, an incomplete
observation needed for investigation, or delivery and settlement evidence.
The pilot still retains archives and does not install bases automatically.
