# A surviving host and a missing journal (#207)

A host cursor answers which notifications the previous conductor took.
A client position names a point in one local journal. Neither establishes
that the current file still contains the history the client saw.

## Reproduction

[HostJournalLossWithSavedPosition](../tests/Gorynych.Tests/ClientV2FaceTests.HostJournalLoss.cs)
runs a scripted ACP v2 adapter through a real in-process AdapterHost and
two successive conductors. The adapter returns distinct message IDs for
two identical prompts and identical replies. A v1 client obtains a mark
after each completed turn. The test stops the conductor cleanly, keeps the
host, SQLite database and sidecars, and changes just one test JSONL. It
runs both journal writers, with the session open or unloaded in the host.
A second session displaces all frames from the first in the eviction cases.

Two new public v2 clients request `replayFrom: {type: "start"}`. Two v1
clients request `gorynych/after` at the saved marks. The latest mark is
tried either before or after the v2 reads. Native resume can therefore run
first on either path. The probe checks the roles, IDs, order and text of
the scripted chunks, the replay marker and the subsequent output. It counts
actual submissions at the adapter. There were **zero new prompts or Steers**
during recovery. The shadow writer is off.

```powershell
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~HostJournalLossWithSavedPosition' --report-trx
```

The ordinary run checks the fixtures, healthy controls, independent file
checks and absence of resubmission. Each TRX `HOST` line reports both v2
readers followed by the v1 readers at the latest and earlier marks. Set
`GORYNYCH_REQUIRE_HOST_HISTORY=1` in the test process to **fail** any
damaged case where a reader gets neither the expected history at its
boundary nor an explicit refusal. Late appended text and a returned mark
behind the requested one fail that check. This switch affects tests only.

## Observations

The two writers agreed. These positions and counts belong to the fixture.
The script supplied both full turns on native resume unless a row specifies
a refusal.

| Primary file on restart | Session still open in host | Session unloaded, adapter available |
| --- | --- | --- |
| Intact | Both v2 readers got all four messages | Both got all four |
| Absent | Both got a marker and no messages | Both got all four. Old position 4 now named the new end, so the second turn was skipped on incremental resume |
| Rolled back to turn one | Both got only turn one and a marker | When v2 opened first, its second turn followed the marker as two chunks. The second reader got both turns before its marker. When v1 opened first, both v2 readers got both turns before their markers |
| Only turn two retained | Both got only turn two | Both got only turn two despite the adapter returning both |
| One letter changed at the same byte length | Both got altered text | Both got altered text despite the adapter returning the original |

The table describes `e823e25`. An open session made zero native resume
calls. Keeping the full host buffer gave the same missing-file and rollback
outcomes as eviction. In the unloaded case a successful native resume
rebuilt a journal ending at 4 (missing) or 6 (rollback), behind the old
end of 7. A request after 7 succeeded and returned the smaller value.
If the adapter refused to open a rolled-back session, the first v2 reader
received the old prefix, a marker and a later notice about the failed open.
The second got an RPC error. With no file and the same refusal, all readers
got an error.

| Strict check | Intact cases passing | Fault cases passing |
| --- | ---: | ---: |
| `b10d4ee` | 8/16 | 16/56 |
| `e823e25` | 16/16 | 4/56 |

The matrix deliberately exercises faults. Counts do not estimate failure rates. In the 56 damaged
runs on `e823e25`, both v2 readers got the correct text at the marker in 12
cases, both refused in 4, and in 4 the first client got the remainder after
the marker. In 36 at least one v2 reader kept incorrect or incomplete text.
In all 12 cases with correct v2 history the latest v1 position still moved backwards.
Every v1 outcome, including the returned marks, agreed across builds.

Repeating the 72 cases with `DOTNET_PROCESSOR_COUNT` set to 2, 8 and 24
gave identical outcomes on `e823e25`. The process and host stayed in the
test harness. This exercise cannot establish a real adapter's persistence
on acknowledgement or measure the frequency of damage on a machine.

The difference is confined to unloaded sessions after full eviction.
`b10d4ee` omitted such sessions from the cursor request, so it marked
a gap even with a complete file. `e823e25` includes them. That fixes
eight false refusals but also removes incidental protection for a missing
prefix, altered text and an unavailable source after rollback. For an
open session the silent loss reproduced on both builds. A v2 gap marker
alone does not protect a v1 client with a stale position.

## Limits of detection

One complete turn followed by five command-list updates and two turns
rolled back to the first produced the **same three values** on reopen.
The host receipt was 10, the last journaled host number 5 and the file
position 4. Lowering the host cursor just because those numbers differ
can replay updates already taken.

The test kept independent evidence outside the service at the clean stop.
A lower end position on reopen detected deletion and tail rollback. A smaller
file also detected the missing prefix. Only the byte comparison by digest
caught the same-length edit. These comparisons assume a quiescent file.
Legitimate append, compaction, replacement and the absence of a clean stop
need separate handling. A matching file cannot prove native completeness.

Before trusting a restored cache, establish that it belongs to the saved
position. If continuity is unknown, avoid certifying the cached prefix or
reusing an old numeric mark in a rebuilt history. Recovery should read
from the source or explicitly decline the requested replay, without
submitting input. No new receipt format or recovery policy is enabled by
this experiment.
