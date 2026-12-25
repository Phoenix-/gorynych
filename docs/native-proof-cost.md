# Native replay cost experiment (#207)

On 2026-12-26 we compared 6466dd3 (ReadView) with 28e5a17
(ReadVerifiedView) on Phoenix-PC, Windows x64, .NET 10 Release.
A is the baseline and B verifies ranges. Both builds used fresh local SQLite databases. We ran A, B, B, A, A, B sequentially.
The three samples per build below are in run order. Background load was uncontrolled.

## Reproduction and limits

Set GORYNYCH_NATIVE_COST to a directory with offline JSONL copies named
Phoenix.jsonl and Remote.jsonl. Run
`dotnet run -c Release --project tests/Gorynych.Tests -- --filter FullyQualifiedName~NativeProofCostTests`.
For the baseline copy the same fixture into a separate checkout and replace
`store.ReadVerifiedView` with `store.ReadView`. Each invocation writes aggregate
cost-*.txt results beside the copies. Handle temporary gorynych-tests databases
as transcript copies. The fixture skips by default.

We sampled the largest Gorynych journal on each machine (38,360,683 and
46,780,058 bytes). These are retained windows. We placed each tool_call and
tool_call_update row, in order, in rawOutput of a synthetic tool_call_update
with its original tool ID. Other events were excluded. The initial base holds
an idle state. This measures a tool-heavy payload, with synthetic routing,
batching and boundaries. It cannot establish semantic fidelity or the cost of
loading an entire unbounded conversation.

## Writes

Milliseconds per advance, p50/p95/p99 by nearest rank after a 50-write warmup.
The clock covers host Reply, JSON round trip, Decode and SQLite TryCommit.
It excludes producer Append, transport I/O and client rendering. Single uses
one tiny usage update. Empty advances the global cursor via another root.
Tool batches contain up to eight rows.

| Run | Input | Advances | p50/p95/p99 ms |
|---|---|---:|---:|
| A1 | single | 512 | 6.546/8.617/16.107 |
| A1 | empty | 1024 | 7.230/18.233/48.685 |
| A1 | Phoenix | 455 | 8.476/16.397/27.271 |
| A1 | Remote | 396 | 7.784/24.943/47.391 |
| B1 | single | 512 | 7.360/10.243/18.348 |
| B1 | empty | 1024 | 6.625/8.941/16.016 |
| B1 | Phoenix | 455 | 9.592/13.472/16.352 |
| B1 | Remote | 396 | 7.201/31.459/65.833 |
| B2 | single | 512 | 6.915/7.979/16.354 |
| B2 | empty | 1024 | 6.610/7.313/15.863 |
| B2 | Phoenix | 455 | 9.552/13.859/16.613 |
| B2 | Remote | 396 | 8.193/31.884/63.454 |
| A2 | single | 512 | 7.320/16.340/34.244 |
| A2 | empty | 1024 | 6.872/10.983/22.915 |
| A2 | Phoenix | 455 | 8.747/12.786/18.720 |
| A2 | Remote | 396 | 7.867/22.634/55.461 |
| A3 | single | 512 | 6.860/8.340/11.172 |
| A3 | empty | 1024 | 6.588/8.444/12.864 |
| A3 | Phoenix | 455 | 11.251/49.108/91.723 |
| A3 | Remote | 396 | 7.987/27.798/52.476 |
| B3 | single | 512 | 8.039/15.418/20.857 |
| B3 | empty | 1024 | 13.364/25.142/120.709 |
| B3 | Phoenix | 455 | 17.956/30.825/46.062 |
| B3 | Remote | 396 | 26.068/68.133/143.008 |

B3 took 57 s overall versus 28-31 s in the other runs. Its empty
advances also slowed down. The spread precludes a tight write overhead
estimate. Keep writes outside the interactive publication lock.

## Loading and restoring

Phoenix had 3,640 patches (41,649,647 encoded bytes) and Remote (R-PC-167)
had 3,162 (50,175,986 bytes). Total includes RestoreProjection.

| Run | Input | SQLite read ms | Total ms | Allocated MiB | Held MiB |
|---|---|---:|---:|---:|---:|
| A1 | Phoenix | 231.2 | 396.8 | 247.8 | 86.6 |
| A1 | Remote | 277.0 | 451.9 | 295.1 | 101.5 |
| B1 | Phoenix | 378.9 | 549.1 | 383.0 | 86.6 |
| B1 | Remote | 422.2 | 591.8 | 403.5 | 101.5 |
| B2 | Phoenix | 342.4 | 484.9 | 383.0 | 86.6 |
| B2 | Remote | 793.4 | 1301.3 | 403.5 | 101.5 |
| A2 | Phoenix | 240.2 | 404.2 | 247.8 | 86.6 |
| A2 | Remote | 273.8 | 456.5 | 295.1 | 101.5 |
| A3 | Phoenix | 272.6 | 476.5 | 247.8 | 86.6 |
| A3 | Remote | 358.2 | 561.3 | 295.1 | 101.5 |
| B3 | Phoenix | 496.1 | 669.4 | 383.0 | 86.6 |
| B3 | Remote | 444.4 | 614.6 | 403.5 | 101.5 |

For each read we keep both the decoded view and its restored projection alive.
Allocation is the synchronous managed thread counter delta across both stages.
Held memory is the process managed heap delta after forced collections outside
the timed section. Neither is peak working set. Read timings are warm medians
of three repetitions after discarding one per fixture. No OS cache flush.
One remote B run slowed down markedly, including projection and the following
rotation benchmark. We keep it in the table. These samples do not isolate
background load or establish a production latency bound.

## Growth

SQLite page_count times page_size, including free pages, excluding WAL and
temporary files. With an idle base A starts at 274,432 bytes and B at 282,624.
After 1,024 empty advances A stays flat and B adds 155,648 bytes (152 per
advance for these short keys). B ends 81,920 and 69,632 bytes above A for
Phoenix and Remote respectively, including the initial schema difference.

For eight host replacements we issued a fresh GUID and route token and
installed the same synthetic 1 MiB base per host, with no tail. A grew from
1,323,008 to 9,728,000 bytes and B from 1,331,200 to 9,736,192. Each retained
generation costs roughly another snapshot. The 256 MiB default is a database
budget shared by roots. A few tens-of-MiB generations could exhaust it.
This fixture measures archival growth, not a recovery guarantee for a host
that cannot supply a valid cut.

## Decision

Keep verification. Measure retention of retired views and reserve headroom for
replacement before enabling broad capture. Coalesce empty advances at the source
only if it can prove the combined range. Avoid repeating a full verified replay
for each scroll. Measure incremental reads against an immutable verified prefix
and the current attachment before committing to a paging design. These two
workloads justify a replay experiment, with no extrapolation to full history
or interactive search latency.
