# Native storage endurance and shared capacity (#207)

Phoenix-PC, 2026-12-26. Windows x64, .NET 10 Release, local SQLite.
The experiment uses the opt-in archive policy from 3371c50. The service
configuration and capture defaults remain unchanged.

## Concurrent writers and host rotation

Two runs, each with 24 cycles of 48 synthetic turns on each of three roots
(3,456 commits, 10,368 patches). Each cycle starts three independent synthetic
hosts, installs their new idle bases and launches three concurrent writers.
There are 23 replacements per root. Each turn commits running, a completed
tool carrying a copied journal row in rawOutput, and idle together. Busy
takes a Phoenix row with a large Remote row every twelfth turn. Medium
takes Phoenix rows and quiet takes short Remote rows. The sources are the
offline [tool payload samples](native-proof-cost.md). The experiment reuses
samples and accelerates turns without simulating wall-clock expiry.

Each run starts four separate test processes in sequence. A process reads
the last generation from disk before replacing it. The fixture checks
verified checkpoints, payload order and projection counts after each cycle,
as well as orphaned archive ranges and patches. These are storage process
restarts. The independent Conductor test below exercises service lifecycle.

The hard limit is 16 MiB including schema with 2 MiB reserved for replacement.
The fixture deliberately starts new generations with small bases, so it
measures bounded active data with accumulating archives. It cannot establish
a bound for a single growing conversation.

| Cycles | Run 1 file max MiB | Run 2 file max MiB | Retired views at cycle ends | Run 1 flush ms | Run 2 flush ms |
|---|---:|---:|---:|---:|---:|
| 1-6 | 14.42 | 14.33 | 0-10 | 12.92 / 60.58 / 147.86 | 12.11 / 55.07 / 122.02 |
| 7-12 | 15.96 | 16.00 | 10-11 | 10.97 / 56.70 / 148.22 | 13.63 / 60.97 / 124.96 |
| 13-18 | 15.96 | 16.00 | 8 | 14.24 / 54.20 / 136.46 | 14.22 / 65.05 / 142.70 |
| 19-24 | 15.97 | 16.00 | 8-11 | 12.23 / 60.42 / 141.02 | 14.34 / 53.30 / 109.53 |

Each timing column gives medians of six per-cycle nearest-rank p50, p95 and
p99 values over 144 calls per cycle. The clock includes host reply, JSON
round trip, decoding, contention and commit. It excludes ingress append,
network and rendering. Concurrent scheduling and background load varied.
Both runs completed all turns. Neither showed a consistent rise in p95 or
p99. The second file reached the hard bound and continued reusing pages.
Both ended at 13,742,080 occupied bytes and 11 retained generations.
File size excludes WAL, SHM and temporary space.

## Active data pressure and recovery

On a separate 8 MiB database with a 1 MiB reserve, three roots started
with no archives. Busy committed nine large Remote payloads followed by
15 Phoenix payloads before its next commit was refused. Medium's first
Phoenix write also failed. Quiet's smaller write still fit. Reopening the
store did not unblock either failed writer. Their checkpoints held.

In the second run the original producer supplied a full cut including
its pending turn. Occupied pages went from 7,331,840 bytes before the
neighbor probes to 7,319,552 after the cut. Medium still failed. In both
runs a separate synthetic generation with a minimal base reduced occupied
space to 282,624 bytes. Medium could then retry and busy could write again.
This control does not authorize discarding live history or manufacturing
a smaller base on a gap. A cut must come from the authoritative producer.

[The service test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeCapacity.cs)
uses InProcessHosts, a scripted v2 adapter and two actual Conductor restarts.
It drives TakeCapture and NativeWriter explicitly with a small store budget.
The same host retained the pending tool. A restart while capacity was still
exhausted produced Stop.Capacity again. Releasing space alone did not make
the route eligible for a second discovery attempt. After another restart
and attachment the pending row committed once, then returned Unchanged.
This requires a retained source window. A gap still needs a proven base.

## Pilot decision

Archive eviction protects the file bound. Active roots still compete for
a single budget. Before widening capture, test guaranteed headroom for
small writers with a shared overflow pool, and surface capacity stops per
root. A retry should require new evidence of space and a fresh authorized
attempt, with the original checkpoint and route checks. Avoid a tight retry
loop. The initial measurement used no per-root reservations or automatic restart.

Runtime branch 98d98dd adds SaveDialogueData. Its hard capacity check alone
would allow dialogue writes to spend the replacement reserve if these
branches were combined. Cover that path with the ordinary reserve policy
and rollback tests before enabling both features. The two endurance runs
excluded that branch's dialogue table.

## Per-root space experiment

[Admission and charging](../src/Gorynych.Service/SqliteNativeIngressStore.Budget.cs)
are opt-in. Use a fresh, isolated capture database with one policy across all
writers. Set a positive replacementReserveBytes and rootReserveBytes on the
store. Default rootReserveBytes is zero. No service option enables this
policy. The 128 KiB amount below is a test parameter.

- A new route reserves the configured amount rounded up to whole SQLite
  pages. A registration that cannot fund its promise rolls back, including
  any archive deletions. The key is (adapter, root). A new attachment over
  an existing registration retains its balance. A fenced revocation releases
  the remaining pages. An unregistered writer has access to shared space only.
- Each ordinary transaction measures occupied pages, including schema and
  indexes, as page_count minus freelist_count. Its shared ceiling is the
  file limit less replacement space and all outstanding promises. Patches,
  empty advances, diagnostic tails and input snapshots use the same policy.
- Spend shared capacity first, then reclaim whole retired views oldest first.
  Only the remaining page growth may debit this writer's reservation.
  Commit data, balance and evictions together. If a replacement has already
  used part of the replacement reserve, an ordinary writer can still spend
  funded pages. It cannot increase the unfunded debt.
- Installation can spend replacement space while preserving all promised
  pages. The hard bound remains on page_count. An ordinary batch that
  crosses that bound before eviction still fails. A reservation buys page
  growth, so an input of the same size in serialized bytes might not fit.

The balance survives reopen. Once spent, it does not refill during that
registration. A subsequent registration after revocation can fail if the
database is full. A crashed owner may leave a reservation behind until a
fenced takeover or revocation. No TTL reclaims it. Older writers and
writers with the option disabled do not enforce this policy. Do not mix
them or enable it mid-capture and assume existing routes are funded.

### Workload

Repeat the procedure below on separate directories with
`GORYNYCH_ROOT_RESERVE_KIB` set to 0 and 128 respectively. The comparison
includes Runtime ae18149. An earlier design charged private pages before
using shared space. That left all three balances at zero by the end of the
rotation workload and was discarded.

Both final runs completed 3,456 turns with 11 archived generations left.
The 16 MiB files finished at 16,773,120 and 16,752,640 bytes respectively.
With reservations enabled, all three routes retained their 32 pages
each after 24 cycles. Archives absorbed the pressure in this workload.

| Separate 8 MiB pressure probe | Busy turns committed | Medium first write | Quiet first write |
|---|---:|---|---|
| Shared only | 24 | refused | committed |
| 128 KiB per root | 17 | committed | committed |

The busy writer borrowed most of the pool. Its next batch was refused
earlier to protect both peers. This tests space admission only. It gives
no scheduling guarantee or steady-state throughput allocation.

[Admission tests](../tests/Gorynych.Tests/NativeRootReserveTests.cs)
also cover a previously active peer, concurrent admission, rollback on
capacity, transfer of a route, stale revocation and installation while
space is promised. [The dialogue test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeDialogueBudget.cs)
uses a scripted ACP v2 session with a prompt and a Steer. It checks that
an oversized input save restores the previous inputs and retired patches,
a successful neighboring write can evict that archive, and a stale digest,
checkpoint, attachment or connection cannot overwrite the saved input.

A verified empty advance still changes the dialogue chain. Between the
two commits the historical reader returns unknown until inputs are saved
against the new checkpoint. The reservation does not make these commits
atomic. Keep ordinary journal reads enabled until that boundary and
handoff to a new live connection are addressed.

## Reproduction

Use a fresh disposable directory per run. Put Phoenix.jsonl and Remote.jsonl
there, with tool rows matching the sampling thresholds in
[NativeEnduranceTests](../tests/Gorynych.Tests/NativeEnduranceTests.cs).
Treat generated databases as transcript copies. The fixture writes only
aggregate metrics to rotations.txt. Input selection affects capacity outcomes.

```powershell
$env:GORYNYCH_ENDURANCE = 'D:\tmp\unique-offline-run'
foreach ($segment in 0..3) {
    $env:GORYNYCH_SEGMENT = "$segment"
    dotnet run -c Release --project tests/Gorynych.Tests -- --filter FullyQualifiedName~NativeEnduranceTests --minimum-expected-tests 1
    if ($LASTEXITCODE) { throw "Segment $segment failed" }
}
```
