# Journal replay and shadow writing

The service reads the authoritative JSONL in `journal/`. Normal operation
writes v2 records only to that journal. For a diagnostic run, set `"journalShadow": true`
in settings.json or pass `--journal-shadow` to the service on startup.
This pins new primary writes to v1 and mirrors them to v2, including
after an upgrade. Existing rows keep their format until rewritten.
The diagnostic files contain conversation data and need
the same access controls as the primary files.

## Decision record for #207

Accepted for the diagnostic stage on 23 December 2026. Based on the
[reader release](https://github.com/Phoenix-/gorynych/pull/232). The
[default writer change](https://github.com/Phoenix-/gorynych/pull/233)
preserves this mode for installations with capture enabled.

1. Keep one authority. Only the v1 primary drives reads, prompts, host
   cursors and recovery. No fallback to a shadow. A shadow may contain a
   legacy prefix, an incomplete operation or a different retention boundary.
2. Mirror under the primary lease in a fixed lock order. This avoids an
   additional durable queue and preserves order across conductor processes.
   The cost is synchronous work on writes. Measure it before extending the
   experiment. A diagnostic failure must never request a retry of an
   already committed primary append.
3. Use independent compaction. Checkpoints detect interrupted capture.
   Reconstructed content and evidence of coverage are separate results.
   Preserve inconclusive cases for investigation. Matching snapshots cannot
   rule out a shared loss, so scripted ACP scenarios also check an oracle.
4. Keep analysis offline. A change to comparison rules should be testable
   against saved pairs without a service deployment. No full transcript
   or SQLite export belongs in the repository.

### Rollout and exit criteria

On a machine already collecting pairs, keep the setting enabled during
upgrade. Verify the installed build and inspect fresh rows in both files.
Before switching to the single writer, capture a stable snapshot as below.
Remove the setting and restart through the host-preserving management
path. This starts v2 primary writes. Check reopening, host reconnects
and new rows on one machine before proceeding to another.

There is no standalone v1 setting. To roll back, keep the current primary
and sidecars in place and use a compatible reader (#232 or later).
With the diagnostic key present, the minimum version is #234. Never
substitute a saved journal for live history or promote the shadow. Cursors
and delivery records may already have advanced.

Re-enabling capture after standalone writes leaves the old checkpoint
stale. Mirroring stops for affected sessions. For fresh capture, preserve
the old evidence and start with an empty diagnostic directory while the
service is stopped. A seed containing earlier v2 records can make the
offline v1-to-v2 check inconclusive or report a marker mismatch. It has
no durable seed boundary. Use fresh replay to test those inputs.

Before proposing a read switch, investigate every unexplained mismatch,
lag and gap, check user-visible latency and disk growth, and verify an
explicit recovery strategy for each affected session. A read switch would
need its own design for rollback, incomplete captures and sidecars.

## Live capture

On the first mirrored write to a session the service seeds
`journal-shadow/<same filename>` with the existing prefix. Older rows in that
prefix retain their encoding. Both writers then receive the same input and
positions, including insertion evidence supplied to the append operation.
The secondary uses the versioned writer. Each journal applies its own size
limits and compaction. Reads, host recovery and acknowledgements always use
the primary. No comparison runs on the live path.

The primary lease orders paired writes. Shadow I/O is synchronous and adds
latency, storage and temporary space for rewrites. A checkpoint records the
pending operation and the final file stamps. The files are not committed
atomically. If mirroring fails or a later write finds a stale checkpoint,
the service logs the problem and stops mirroring that session rather than
blindly appending past a gap. The primary remains usable. Disabling mirroring
leaves prior diagnostic data in place. Session deletion attempts to remove
both copies. After a gap, retain the evidence for inspection. Start a new
capture with an empty diagnostic directory while the service is stopped.
Check for orphaned shadows and backups after interrupted deletions or a
cleanup warning. Handle them under the same retention policy as transcripts.

A warm writer can reuse its own checkpoint if its length, modification time
and both journal stamps still match. Pending intent has a distinct length.
Restart and stamp changes force a fresh read. Only cooperating writers may
modify these files. We deliberately avoid the standard 385 ms retry budget
for each checkpoint under the primary lease. Monitor shadow stop warnings
and count missing pairs, including failures caused by transient file locks.

## Compare a capture

Take a consistent offline snapshot of both directories, including
`.shadow-state`, `.trimmed` and `.journal-revisions`. Use a filesystem snapshot
or quiesce the service for the copy. A simple file-by-file copy during a turn
can straddle writes. Keep the two directories distinct and preserve filenames.
No SQLite database is needed for this comparison. It does not check the
mailbox, receipts, live host state or service overlay.

From the checkout run

```powershell
dotnet build tools/Gorynych.JournalProbe -c Release
$probe = 'tools/Gorynych.JournalProbe'
dotnet run --no-build -c Release --project $probe -- compare D:\snapshot\journal D:\snapshot\journal-shadow
```

The comparator reads isolated files without repair. It reconstructs terminal
bases and v1 projections before comparing ordered updates, including routes,
IDs, tool patches, metadata and boundaries. It joins adjacent matching text
chunks with the same explicit ID. Where one side compacted a run, the
other must still show compatible host order and the same final watermark.
A superseded tool content or rawOutput field can be absent on one side if
a later update replaces it within that same routed call. The final field
remains significant. A separate pass checks stored v2 facts against the
primary before projection. A checkpoint is a consistency check, not a content digest.
For relocated copies it checks lengths, trim markers and original revision
bytes when available. It cannot prove the snapshot was atomic.

- `equivalent` describes the reconstructed common representation. The output
  boolean also requires a current checkpoint. `replayMatches` independently
  reports whether the comparable logical updates match. Null means the
  comparison could not be made. A shared gap can leave matching text without
  establishing coverage.
- `retention` means at least one history was trimmed. Inspect the common
  suffix and the available overlap before interpreting a difference.
- `gap` includes unexplained missing positions and unreadable rows.
  A rewrite can leave an unexplained prefix even when both writers agree.
- `mismatch` reports a logical difference. A cut through a message can also
  produce a difference at the start of the common window.
- Missing files and errors are reported separately. An untouched session
  may have no shadow yet.

Paired comparisons require matching end positions for logical updates.
Independent test runs may use different chunk counts. `shadowV2Rows` and
`firstV2Position` describe retained versioned rows, including any inherited
versioned prefix. They measure format coverage, not new writes. Shared converter bugs can still require independent
assertions. Readers allow concurrent writes and renames to avoid
blocking the service on Windows. Only stable snapshots give valid results.

Output is one JSON object per file on stdout with a summary on stderr.
Filenames may identify sessions. Exit 0 requires all pairs to pass, 1 means
at least one needs inspection, and 2 indicates bad arguments or no inputs.

## Replay archived JSONL

```powershell
dotnet run --no-build -c Release --project $probe -- replay D:\snapshot\journal
dotnet run --no-build -c Release --project $probe -- replay D:\snapshot\journal 64 32 5
```

Each input is decoded as retained history and fed into a new pair through
the same production append path. Optional numbers set the entry limit
(default 5000), batch size (128) and how often to reopen between batches
(0 disables reopening). Each replay has fresh positions starting at one.
Temporary output is removed after comparison. The input directory is read
only. A replay cannot recover evicted rows, original RPC timing, command
boundaries, replacement history or private facts absent from the source.

## Scripted ACP

[AcpScenarioReplayTests](../tests/Gorynych.Tests/AcpScenarioReplayTests.cs)
drives client prompts separately from scripted agent notifications through
a real conductor. It checks live replies and history after a restart against
explicit expectations, then compares the two files. This independent check
can detect a shared loss that comparing the writers alone would miss.
The scenario uses a test ACP client and adapter without launching a harness.

## Offline run on 23 December 2026

Windows Release, revision 5272911. Fresh paired replay with a 5,000-entry
limit, batches of 512 updates and reopening every four batches. All 615
pairs had current checkpoints and equivalent reconstructed v1 replay.

| Source | Files | Input rows | Primary JSONL bytes | Shadow JSONL bytes |
|---|---:|---:|---:|---:|
| Phoenix-PC | 470 | 910,706 | 1,985,017,815 | 2,029,533,676 |
| R-PC-167 | 145 | 314,028 | 824,610,008 | 845,258,896 |

The shadow JSONL output was 2.32% larger in aggregate. This is the size
difference between writers on replayed inputs. Running both writers also
retains the entire primary and adds checkpoints, backups and rewrite space.
The inputs were individual copies of retained files. This run establishes
neither original history completeness nor performance under live writes.

A six-file stress run with 64 entries, batches of 32 and reopening every
five batches found matching comparable updates in all six. Only one was
fully equivalent. One had trimmed history and four had unexplained gaps
in trimmed histories. Two further histories had matching replay but gaps
when retested with batches of 1,024 and reopening every two batches.
Keep these results inconclusive until a separate source proves coverage.

## Warm append timings

Phoenix-PC, Windows Release, two rounds per mode in ABBA order. Timed
1,000 synchronous single-chunk appends per mode after excluding the first
50 per round. One local run measured p50/p95/p99 of 0.41/0.56/0.68 ms
for primary alone and 2.41/3.11/3.73 ms for paired writes with checkpoint
reuse. Before reuse, paired median was 7.15 ms. These measurements exclude
initial seeding, compaction, concurrency and end-to-end adapter latency.
Monitor service memory as well, since active feeds can cache both histories.

## Checking v2 facts on 24 December 2026

Paired mode also reads the stored rows before the model reader can fill in
missing fields. It derives expectations from raw v1 rows at the same
positions. Checks cover update kinds, running and idle snapshots including
companion state and stop details, generated and supplied IDs, steering
insertion IDs, session message participants, plan identity and diff
operations and paths. A fact failure yields
`mismatch` even if `replayMatches` is true. Reports contain field names and
positions without message bodies or idempotency keys.

`factStatus` is separate from replay coverage. `checked` covers the retained
v2 rows with a v1 counterpart, `partial` indicates an unpaired position,
`no-v2` means only a legacy prefix is present, and `unreadable` means
comparison could not run. A pair without any v2 rows cannot pass the
overall comparison. `missing-evidence` indicates an insertion without
a recorded source. This can happen after reconstruction and does not
by itself invalidate the replay. `mismatch` indicates a failed invariant. The
first v2 marker starts the checked segment. The snapshot alone cannot
prove where writing began or detect a missing initial marker. A v1 row
cannot establish the exact evidence or key. The probe checks the evidence
vocabulary and key shape and counts insertions with evidence separately.
Use scripted inputs for specific expected values. Session message counts
cover native session messages only. The mailbox can also use user chunks.

With `replay`, the checker records expected facts from the ordered v1
input before appending each batch. This lets it check raw v2 rows even
if the primary has already merged them. Each fresh shadow must be
versioned from its first row. Replay has no original insertion evidence,
so reconstructed steering rows will report `missing-evidence`.

| Snapshot | Pairs | With v2 | v2 rows checked | Turn states | Insertions with evidence |
|---|---:|---:|---:|---:|---:|
| Phoenix-PC | 66 | 32 | 7,772 | 19 | 0 |
| R-PC-167 | 51 | 51 | 43,508 | 187 | 12 |

All 117 checkpoints were current and available replay matched. No compared
fact differed. Of the 83 pairs with versioned rows, 48 passed full comparison,
28 had gaps and seven had retention limits. Shared gaps in seven versioned
segments ended at text or thought chunks, consistent with compaction.
There was no independent copy to verify the removed positions.

Replaying the earlier 615-file corpus again with the same batch and reopen
settings checked all 1,224,734 versioned rows, including 13,492 turn states,
56 native session messages and 161 reconstructed steering insertions.
All 615 replays matched. Of those, 93 reported missing evidence for
reconstructed insertions. The live sample had evidence for all 12.
Generated IDs were exercised only in synthetic tests. One archived pair
needed the pre-append input for 48 positions after asymmetric compaction.

## Measuring retained journal memory

Run each command as a separate process against the same snapshot of
primary files. Allow space for disposable copies and their mirrored writes.

```powershell
dotnet run --no-build -c Release --project $probe -- memory D:\snapshot\journal primary
dotnet run --no-build -c Release --project $probe -- memory D:\snapshot\journal paired
```

The probe keeps all journal objects reachable. It loads each copy through
one synthetic session info append, then times three more passes. The
paired run seeds from the same legacy prefix, appends four versioned rows
per file and verifies final checkpoints. The first pass follows copying,
so disk caches may already be warm. Process memory baselines are sampled
after creating copies and before loading them.
`retainedBytes` measures managed memory after forced collection relative
to the baseline before the first append. Peak working set covers the
whole process. There are no hosts, clients or conductor in the benchmark.

Windows Release on Phoenix-PC, two fresh processes per mode in ABBA
order per dataset. Values below are means of the two runs, rounded.

| Input | Mode | Retained MiB | Peak working set MiB | Median warm append ms |
|---|---|---:|---:|---:|
| R-PC-167, 51 files | primary | 750 | 852 | 0.60 |
| R-PC-167, 51 files | paired | 1,496 | 1,606 | 3.62 |
| Phoenix-PC, 66 files | primary | 916 | 1,145 | 0.52 |
| Phoenix-PC, 66 files | paired | 1,829 | 2,278 | 3.68 |

Both instances retain their own JSONL strings. The extra managed memory
in this all-loaded scenario is about twice the primary file bytes.
Actual service memory depends on loaded feeds and other live objects.
This experiment cannot diagnose leaks or measure steady-state costs of
a single v2 writer after cutover.
