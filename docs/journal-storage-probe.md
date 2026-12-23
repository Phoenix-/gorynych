# Journal storage experiment for #207

Keep JSONL for the session event rollout. Keep the event model independent of
its storage. The existing snapshot cache helps repeated full loads, and moving
journal writes into gorynych.db exposes mailbox admission to long delays under
contention. A separate SQLite WAL avoids most of that interference but leaves
cross-store recovery to the service. Revisit indexing if real resume profiles
show suffix lookup dominates. Compare an indexed JSONL offset with a separate
database, including the cost of restoring terminal and patch bases.

## Reproduction

Run [JournalProbe](../tools/Gorynych.JournalProbe/Program.cs) in Release with
an isolated directory of offline *.jsonl copies. Use short anonymous filenames.
It prints timings and scratch paths and leaves derived copies in temporary
storage. Keep those directories private and outside the checkout.

```powershell
dotnet run -c Release --project tools/Gorynych.JournalProbe -- $copies
dotnet run -c Release --project tools/Gorynych.JournalProbe -- $copies --reads-only
dotnet run -c Release --project tools/Gorynych.JournalProbe -- $copies --stagger
```

Measured on Phoenix-PC, Windows, Ryzen 9 7900X, local C: temporary directory,
.NET 10, SQLite 3.55.0, service revision 072f8e9. Four inactive local sessions
(roughly 20th percentile and median by size, high tool and image marker counts)
and two inactive R-PC-167 sessions (median and largest by size). All timings
are local. This is a deliberately varied sample, with no production traffic.

## Replay

Each scratch file receives one session_info_update through SessionJournal to
initialize its revision sidecar and enable warm caching. The small legacy file
also needs position repair. Sizes and counts below include that append.
SQLite stores identical JSON text in a WITHOUT ROWID table keyed by session
and position. Each sample has its own checkpointed database including empty
service tables. Both SQLite layouts use this read path.

| Sample | Rows | JSONL bytes | DB bytes |
|---|---:|---:|---:|
| media | 889 | 9707066 | 10731520 |
| median | 1315 | 932989 | 1347584 |
| remote-large | 3951 | 46780136 | 50597888 |
| remote-mid | 3818 | 3086767 | 4833280 |
| small | 27 | 34661 | 258048 |
| tools | 4900 | 5186405 | 7159808 |

All ordered model digests matched across JSONL, a materialized SQLite snapshot
and a streaming SELECT using the same terminal decoder and model reader.
Times in ms to first model row and full enumeration exclude client projection
and transport. Fresh uses a new reader or connection once, after validation
has warmed the OS cache. Warm columns are medians of six runs with alternating
order. Allocation is managed bytes on the calling thread. I/O is Windows
process transfer bytes, including cached file reads. The suffix column times
only raw retrieval of the last 64 rows (all 27 for small), scanning positions
from disk via the file API or seeking by key. Both SQL modes use the same
suffix query. All suffixes matched. This omits reconstruction and does not
estimate reconnect latency or the best possible cached JSONL lookup.

| Sample | Reader | Fresh first/full | Warm first/full | Warm allocated B | Warm read B | Warm suffix |
|---|---|---:|---:|---:|---:|---:|
| media | file | 69.038/97.412 | 0.407/35.397 | 16969520 | 24 | 31.663 |
| media | sql | 21.688/50.223 | 14.819/49.969 | 36339880 | 18506457 | 1.319 |
| media | stream | 0.757/45.387 | 0.074/48.623 | 36315808 | 18506457 | 1.250 |
| median | file | 28.007/45.756 | 0.438/10.711 | 6005956 | 24 | 5.463 |
| median | sql | 10.819/25.067 | 2.002/9.794 | 7877364 | 1241937 | 0.176 |
| median | stream | 0.788/17.944 | 0.061/8.585 | 7833476 | 1241937 | 0.121 |
| remote-large | file | 149.055/179.456 | 0.410/32.243 | 68377496 | 24 | 80.003 |
| remote-large | sql | 69.730/106.751 | 63.965/105.384 | 162071136 | 91922098 | 0.123 |
| remote-large | stream | 0.802/114.786 | 0.122/108.239 | 161973368 | 91917321 | 0.093 |
| remote-mid | file | 23.486/39.541 | 0.401/17.136 | 24197064 | 24 | 12.055 |
| remote-mid | sql | 13.970/31.824 | 6.586/24.562 | 30212552 | 3110000 | 0.144 |
| remote-mid | stream | 0.715/32.498 | 0.023/24.314 | 30115848 | 3110000 | 0.095 |
| small | file | 0.972/1.142 | 0.395/0.542 | 157736 | 24 | 0.231 |
| small | sql | 9.018/9.196 | 0.130/0.291 | 214888 | 53238 | 0.130 |
| small | stream | 0.879/1.203 | 0.026/0.254 | 213704 | 53238 | 0.105 |
| tools | file | 46.304/75.328 | 0.439/37.425 | 95956224 | 24 | 18.724 |
| tools | sql | 17.419/63.165 | 11.840/50.255 | 106541408 | 8662614 | 0.177 |
| tools | stream | 0.880/47.886 | 0.067/51.636 | 106370488 | 8658518 | 0.146 |

## Concurrent writes

Four rounds with rotated order, each using 400 evenly sampled pre-serialized
rows (1,458,235 UTF-8 bytes) and 400 real MailboxStore.Accept calls with
synthetic text. Each pair starts at a barrier. Each round starts with one
warm-up mail and an open main connection. All journal sequences and mailbox
counts matched. JSONL opens, writes and closes per row, optionally flushing
to disk. SQL uses StorageDatabase.Open (WAL, FULL), a persistent connection,
prepared insert and immediate transaction per row. Compare flush with SQL
for durability. Buffered is a lower bound. These timings omit journal locks,
encoding of the model, sidecars and compaction.

Nearest-rank p50/p95/p99 in ms across 1,600 pairs per mode. BEGIN p99 measures
journal transaction acquisition including overhead. Mailbox timings include
the whole call, with no attribution to individual lock waits. Written bytes
cover both writers per round, including WAL traffic. Peak is the largest
sampled sum of logical file lengths including WAL and SHM.

| Mode | Append | Mailbox | BEGIN p99 | Written B | Peak B |
|---|---:|---:|---:|---:|---:|
| buffered | 0.272/0.410/0.569 | 7.017/9.572/11.668 | - | 10285819 | 5943283 |
| flush | 1.281/1.494/2.965 | 6.945/9.497/17.100 | - | 10285819 | 5943283 |
| shared | 1.111/2.184/4.194 | 11.201/63.555/121.635 | 0.179 | 15652792 | 6020624 |
| separate | 1.045/1.257/4.110 | 7.040/9.458/11.069 | 0.064 | 15730616 | 10345528 |
| shared stagger | 1.081/2.035/4.151 | 6.801/13.609/91.861 | 0.157 | 15652792 | 6020624 |
| separate stagger | 1.051/1.497/4.352 | 2.588/4.244/6.381 | 0.060 | 15730616 | 10345528 |

The stagger run requests a 2 ms sleep before timing each mailbox call.
Windows scheduling can extend the delay. The shared database still shows a
long tail. These are collision stress tests. Production percentiles depend on
actual overlap, transaction size and connection lifetime.

## Retention and interruption

One cut per sample drops the first quarter by row count. JSONL rewrites,
flushes and replaces the file. SQLite deletes and checkpoints with TRUNCATE.
Times in ms are cumulative. Both retained sequences matched. SQLite can reuse
pages after deletion, but the database retained its footprint without VACUUM.
This isolated cut excludes production retention transformations and cannot
establish bounded growth over repeated cycles.

| Sample | Rewrite | Delete | With checkpoint | File peak B | SQL before checkpoint B | SQL after B |
|---|---:|---:|---:|---:|---:|---:|
| media | 23.207 | 4.142 | 11.409 | 18114980 | 10896160 | 10764288 |
| median | 3.885 | 3.152 | 5.969 | 1188596 | 1495744 | 1380352 |
| remote-large | 88.425 | 13.460 | 23.247 | 85873360 | 51285192 | 50728960 |
| remote-mid | 14.752 | 6.836 | 14.969 | 5496413 | 5199800 | 4866048 |
| small | 2.271 | 2.045 | 3.727 | 58746 | 303208 | 290816 |
| tools | 14.062 | 7.270 | 12.272 | 9799860 | 7707608 | 7192576 |

Six child processes exited without disposal. SessionJournal retained one
complete row after a partial tail and two after a flushed complete append.
SQLite recovered the baseline before commit and both rows after commit,
during a reader-blocked checkpoint and after checkpoint completion.
All four integrity checks passed. This covers process exit only. Power loss,
cross-store atomicity, live takeover and migration rollback remain untested.

## Reader rollback rehearsal

Run `dotnet run -c Release --project tools/Gorynych.JournalProbe -- $copies --rollback`
on offline inputs. This mode uses two scratch copies per session. Both undergo
normal legacy position repair. The control appends three v1 messages with
identical text and distinct IDs. The other copy appends v2, receives a torn
tail, appends v1 through the original reader instance, then switches to v2
again. At each step a fresh reader checks the position, row count, original
lines after repair, last marker and ordered digests of both the v1 projection
and the internal model against the control.

All 18 comparisons passed on the six samples above at service revision
c0219fe including main through #231. The entry limit was raised to isolate
writer changes from eviction. Both writer modes use the same compatible
reader build. This exercise cannot validate rollback to a binary predating
that reader. Keep v1 writes enabled by default through the reader release.
