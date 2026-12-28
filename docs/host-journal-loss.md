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
| `4ab44a3` with #251 and checkpoint recovery off | 16/16 | 16/56 |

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

[PR #251](https://github.com/Phoenix-/gorynych/pull/251) supersedes that
unconditional cursor extension. On idle unload a supporting host retains
the conductor's stream position and digest of the cached primary. After
full eviction, the returning conductor requires a matching host receipt,
the same position, the same primary bytes and the same prefix retention
marker. A missing or changed copy still receives a gap. This check covers
a subsequent unload on a supporting host. It cannot certify open sessions,
repair old gaps or detect edits in the harness.

On the combined branch, all eight fully evicted intact cases passed,
including unjournaled command updates. Both v2 readers explicitly refused
all 24 fully evicted damaged cases. In eight of those, a v1 client still
received a position below its saved mark. The remaining 32 damaged cases
had an open session or retained frames. All 32 failed the four-reader
strict check. The local checkpoint experiment below covers a different
recovery policy. Its extra checks remain disabled on the normal route.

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
submitting input.

## Checking a clean handoff in isolation

`ConductorOptions.VerifyHostJournalForTests` is internal, off by default and
has no settings or command-line entry. It exercises one clean handoff with
a surviving host. The baseline above stays available as a control.

On clean shutdown the conductor saves an optional `journalCheckpoint` in
the session's existing SQLite row alongside the host receipts. It contains
the last local position, the upper bound of retired positions, a SHA-256
digest of the prefix retention byte followed by the primary file bytes,
the message count and an optional second digest for plain text. Its size
is independent of the number of messages except for the integer widths.
It stores no message contents or per-message ID mapping.

On the first use of a feed the file digest checks the exact cache copy.
A match permits normal replay, including legitimate gaps between journaled
and taken host numbers. A missing or changed file blocks progressive output,
fallback to cached text, positive client positions and ordinary prompt
dispatch. A legacy receipt with no independent checkpoint leaves the
session unavailable in this mode.

A full eviction with a damaged primary needs two separate checks in this
experiment. The host's unload digest must match the clean checkpoint saved
before the damage. Only then can a feed already blocked for repair confirm
the previous host's position. A different host, position or digest, an
existing gap or trim, or a missing text proof prevents that exception. The
older experimental file hash omitted the retention byte and cannot serve
as this proof. The normal service has no checkpoint exception. The direct
native reader uses neither the checkpoint nor the damaged file.

When a reader opens the session from the beginning, the experiment requests
a full ACP v2 replay from the adapter. A second reader waits for the same
opening. Only idle, untrimmed root text qualifies. The ordered digest covers
the role, the exact text of each message and the IDs of user messages.
Following [ACP v2 session setup](https://agentclientprotocol.com/protocol/v2/session-setup),
assistant IDs delimit the chunks in each read and may change between reads.
The saved prefix must match even when the adapter has more messages.
A repeated ID, changed user ID, reordered pair of identical prompts,
different text, inserted synthetic reply, incomplete prefix, unsupported
work or overflow causes refusal before any replay text or completion
marker. This holds even when the adapter sends its marker and then
fails the resume RPC. A new explicit read can still succeed. A matching
prefix only proves agreement with the saved text. The adapter may itself
retain less than the original activity.

After checking that the route, primary bytes and idle state still permit
replacement, the conductor rebuilds from that replay alone. It uses the
journal's normal atomic replacement and backup mechanism. The first new
position exceeds both the saved position and the observed file end.
The service verifies the rebuilt text and saves the new checkpoint and
host receipts in one SQLite transaction before admitting readers. JSONL
and SQLite have separate commit points. If SQLite aborts or skips the row,
the service refuses the read. On restart the old checkpoint still detects
a mismatch, even if the file replacement succeeded.

If the file changes again before a later shutdown without a position
advance, the previous checkpoint stays in force. This covers a rollback
and a same-length edit with the old timestamp. Recovery never rewrites a
native transcript or submits a prompt or Steer.

### Replay outcomes

`HostJournalVerifiedRecovery` uses the same damage and reader orders as
the baseline, with the checkpoint enabled before the first stop. Both
adapter routes use scripted ACP responses (`codex-acp` and `claude-acp`). No model runs.
The Release checks include 144 matrix cases, 122 boundary cases and three
independent checkpoint tests.

| Cases per adapter route, both journal writers | v2 readers from the beginning | v1 readers at saved marks |
| --- | --- | --- |
| 16 intact controls | Both complete | Both incremental positions work |
| 48 damaged copies with a complete source | Both complete before their markers, one upstream resume | Both old positions refused |
| 8 damaged copies with the source unavailable | Both explicitly refused without text or marker | Both old positions refused |

[HostJournalRecoveryBoundary](../tests/Gorynych.Tests/ClientV2FaceTests.HostRecovery.cs)
also covers simultaneous opens, a file changing during native replay,
background work, a real SQLite trigger failure, a second restart and
a second loss. Sixteen rows at the limit succeed. Eighteen with the same
sixteen retained rows fail because the import dropped a pair. Byte-budget
truncation also fails. With a fresh position the next explicit prompt
produced exactly the new pair on incremental resume. With shadow
capture enabled alongside the v1 primary, restoration still required a
full adapter read.

With the real `ResumableLink`, a v2 reconnect requests history from the
beginning and forwards the restored messages. It hides the private
`replay_complete`. A v1 reconnect using a retired mark logs the refusal
and drops that subscription. An explicit `session/load` gets the complete
history. When the source returns a short prefix, neither link stays
subscribed. The error on a private reconnect has no pending client RPC.
A visible indication that the session needs reopening remains a client
issue. The link test inspects the messages delivered to the consumer,
without assuming any GUI behaviour.

```powershell
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~HostJournalVerifiedRecovery|FullyQualifiedName~HostJournalRecoveryBoundary|FullyQualifiedName~HostJournalCheckpointTests' --report-trx
```

### Cost of the checkpoint

Before the retention byte was added, a local Release microbenchmark
used four synthetic primary files with alternating user and assistant
messages, unique IDs and one ASCII text chunk per row. It timed `HostFileDigest()` on a fresh journal and
`Checkpoint(0)` and `Checkpoint(0, previous)` on a loaded journal.
The table gives the median of seven runs after a warm-up, with cached OS
reads. The allocations are per operation on the calling thread, measured
with `GC.GetAllocatedBytesForCurrentThread`. They exclude fixture creation,
RPC, SQLite and whole-process startup.

| Rows | Text per row | JSONL bytes | Check file | Save first proof | Recheck unchanged | Allocated on first save, before → after streaming |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 128 | 8 KiB | 1,069,911 | 1.06 ms | 5.27 ms | 1.08 ms | 8.69 → 3.61 MiB |
| 2,048 | 512 B | 1,392,560 | 1.45 ms | 38.17 ms | 1.45 ms | 18.42 → 12.53 MiB |
| 320 | 64 KiB | 21,025,015 | 23.18 ms | 60.35 ms | 23.15 ms | 161.89 → 61.50 MiB |
| 4,096 | 5 KiB | 21,660,592 | 23.82 ms | 56.27 ms | 25.26 ms | 180.87 → 79.06 MiB |

Streaming the compact JSON for each message preserves the ordered digest
from `920a0b8` on all four generated files. The [unit test](../tests/Gorynych.Tests/HostJournalCheckpointTests.cs)
also checks an empty response, escaping, non-ASCII text and a surrogate pair spanning
a 4,096-character split. Reuse requires matching file bytes, position and
retired range with no trim or gap. It avoids parsing the text again on a
loaded journal and allocated about 0.01 MiB per repeat. Hashing still reads
the whole file. These figures are local costs for synthetic inputs and
depend on the runtime, file cache and machine load.

### Limits

The experiment assumes SQLite survived independently, the previous stop
recorded a valid boundary and the primary was quiescent at that stop.
It does not detect coordinated rollback of both stores, prove durability
on prompt acknowledgement or establish completeness for tools, children,
Steer, background tasks or another writer changing the file during normal
operation. Reading and hashing the whole file adds work on shutdown and
first use. Rollout would also need to accommodate unclean stops and clients
that cannot reset an old position automatically.

For a legacy receipt, even a successful full adapter replay says nothing
about the largest local mark issued before the loss. Hashing whatever
JSONL survived the upgrade could certify a damaged copy. The separate
[direct ACP v2 reader](native-history-open.md) takes its history from the
adapter on each explicit start, leaves the local files and key receipts
alone and refuses old numeric marks. A matching checkpoint also cannot
detect an external change in the harness.
