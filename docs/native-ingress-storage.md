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
4. By default, save the previous checkpoint, original host and optional base in
   native_retired_views. Copy the old patches to native_retired_patches
   under that view ID. Direct mode skips both copies. Both modes remove
   the old patches from the active tail in the same transaction. Returning to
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
coordination obligations have been preserved. Evaluate skipping archival
for ordinary cache replacement as described below. Bound opt-in
archives separately and reserve disk headroom for the WAL. Never use
this policy to discard the active base, its uncovered tail, an incomplete
observation needed for investigation, or delivery and settlement evidence.
The pilot still retains archives and does not install bases automatically.

## Direct replacement on 2026-12-25

Pass `archiveReplacedViews: false` to the internal store constructor to
skip both archive inserts when installing a verified cut. This choice
applies to that writer instance. The default still archives. There is no
service setting or schema change. Both paths use the same route fence,
expected checkpoint, retry rules and page budget. Rollback restores the
previous base, tail and checkpoint together. No existing archive, other
scope or incomplete observation is purged. Reopening with another policy
only affects future replacements.

The same probe ran eight cycles per mode on separate copies of one newer
8.14 MiB database. Its first 1,500 diagnostic batches occupied 3,428,899
bytes. The changing cases alternate forward and reverse order of the
payload inside the synthetic state to force a different snapshot at each
replacement. Patch order stays fixed. The same timing and sampling limits
as above apply. The two tables come from separate runs.

| Mode | Database MiB | WAL MiB | DB file + WAL MiB | Median install ms | Median transaction ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| Retain | 66.71 | 14.08 | 80.79 | 198 | 77 |
| Direct | 15.12 | 7.16 | 22.29 | 64 | 19 |
| Retain with pinned reader | 66.71 | 90.00 | 98.14 | 419 | 382 |
| Direct with pinned reader | 15.12 | 37.91 | 46.05 | 70 | 18 |
| Delete test archives after commit | 21.98 | 10.70 | 32.68 | 94 | 60 |
| Retain with changing payload | 66.71 | 14.17 | 80.88 | 119 | 84 |
| Direct with changing payload | 15.12 | 7.23 | 22.36 | 66 | 32 |

The instrumented run includes a timing log write after commit in the
whole-call measurement. A second run without instrumentation during the
broader test suite reproduced the database and WAL sizes in all seven
cases. With changing payloads the median install took 132 ms with retention
and 72 ms with direct replacement.

Direct replacement kept the smallest database even when the payload
changed. The pinned case still grew a WAL larger than the logical
database. Keep readers short and monitor disk headroom independently of
the page budget. These file sizes do not measure cumulative device writes.
Repeated payloads, scheduling and checkpoint timing affect latency.

Prefer direct replacement for a disposable projection once the caller
can prove coverage and keep coordination obligations independently.
Retain archives when explicitly collecting diagnostic history. A new
connection alone cannot certify that the old history is recoverable.

## Live Steer replay through the bundled adapters, 2026-12-25

On Phoenix-PC a standalone ACP v2 client used the installed bundle and
the native executables selected by Gorynych. It did not open a conductor,
a local journal or a capture database. One new session per adapter ran
a seven-second shell wait in an empty temporary directory. The client
sent one `_session/steering` request with a fresh `gorynych/messageId`,
`idleBehavior: promptRequired` and an instruction to answer with a unique
marker. Codex also negotiated `gorynych/steeringMessageId`. Both returned
`injected` between the first tool update and completion. Both final answers
contained the marker.

After idle and process shutdown the client used two separate fresh
`session/resume` connections and one fresh `_session/read` connection per
session, all with `replayFrom: {type: "start"}`. Each of the six reads
returned the initial prompt and the exact insertion text once each,
followed by the answer and one replay marker. Each insertion had a stable
native ID across reads. Neither adapter returned the client-supplied ID
or a Steer flag on the replayed user chunk.

| Observation | Claude ACP 0.119.2-gorynych.2, Haiku 5.5 | Codex ACP 2.17.0-gorynych.1, GPT-5.6 Luna low |
| --- | --- | --- |
| Acceptance | Outcome only | Outcome and native steering message ID |
| Live user echo for the insertion | None | One, with the acknowledged ID |
| Replayed insertion relative to tool completion | After | Before |
| Native evidence | The queued_command attachment source_uuid and the absorbed_mid_turn queue removal commandUuid matched the replay ID | The completed user item's client_id matched the acknowledgement, echo and replay ID |

Claude's queue removal documents mid-turn consumption even though the
replayed user chunk follows the tool result. Its native origin was human
in this automated test. That label cannot establish the actor upstream
of the adapter. Codex's replay contained only the completed tool update,
so its original opening boundary was also missing.

**Storage implications.** Persist a proven service-to-native ID mapping
when available. Keep acceptance order and actor evidence separately from
the replayed transcript when they matter. For Claude the observed queue
fields are candidates for an adapter-specific correlation mechanism.
They do not by themselves link the service ID to the native ID. Never
infer that link from matching text or proximity. A receipt can suppress
a retry without identifying the corresponding replay row.

This small sample covers completed, acknowledged insertions only. It
does not establish coverage after compaction, interrupted execution,
missing acknowledgements or repeated identical inputs. Keep the scripted
missing-history case as a separate recovery test. These results alone
do not justify discarding the journal or changing the active writer.
