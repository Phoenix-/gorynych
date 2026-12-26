# Two-turn Codex handoff experiment (#207)

This isolated test starts from a verified dialogue with one shell invocation
and an insert-only Steer. It checks a concurrent text turn during join and
one subsequent text turn on the same connection. Runtime supplies both
host bindings, ordered source events, actual client frames and range ends.

## Storage boundary

CommitHybrid writes one immutable native_hybrid_v1 row per scope in the
experimental capture database. Its payload holds the replacement replay,
idle suffix and both turns. The final position belongs to this snapshot
only. A single immediate transaction checks the active attachment,
connection, predecessor checkpoint and digest, revalidates the original
dialogue and both turns, charges the ordinary growth budget and commits.
An identical retry under the current attachment returns Unchanged.
A stale owner or a different result returns Conflict. If the process
dies before commit, neither turn is stored here. The interval between
the two turns has no new durable hybrid prefix.

ReadHybrid verifies the checksum and predecessor in one read snapshot
and returns historical evidence even after another route takes over.
It grants no authority to attach, send input or advance a recovery cursor.
The service journal, native checkpoint and strict continuation stay
independent. A missing pair is never evidence that a prompt needs retrying.

## Verification

Run the following on a stopped two-replacement fixture.

    python tools/Gorynych.JournalProbe/check-native-pair.py DIRECTORY

The probe checks the joined-race artifacts, SQLite payload against source
and client frames, and restart-history, restart-client, restart-suffix and
journal-before-restart JSONL files. It checks ordered message identities
and text in their respective ID spaces. The native prefix must match
exactly. For this client fixture it expects two extra terminal references
to the same tool. It compares execution identity, outcome and work order,
treating missing and null exit signals alike. It does not certify identical
terminal frame order or independent evidence of the original host cursor.

NativeHybridSnapshotTests uses GORYNYCH_HYBRID_PAIR_COPIES, a path-separated
list of stopped joined-race directories from before snapshot storage.
It supplies synthetic positions and bindings on disposable copies. This
tests transaction rollback, lost responses, stale owners and corruption.
Only the integrated live experiment exercises the actual host bindings.

NativeHybridProcessTests takes GORYNYCH_HYBRID_RESTART_COPY pointing at
one stopped two-replacement fixture. It reuses both captured turns on a
disposable backup with a fresh attachment. The parent detects the commit
through a separate SQLite reader and kills only its own test writer before
acknowledgement. Reopening and retrying must return Unchanged. This tests
loss of the writer process, without simulating a machine power failure.

## Incremental experiment

The separate native_hybrid_turns and native_hybrid_heads tables support
one completed text turn per transaction. They do not import a legacy
pair or authorize ordinary native recovery. Each row includes the scope,
original checkpoint and dialogue digest, attachment, prior row digest,
source range, host binding and delivered frames. The first turn of each
segment also carries the full replay sample. A segment after the first
records the preceding end cursor. These bytes are hashed in storage
order. A separate head records the expected length and final digest so
a missing suffix cannot silently shorten the result.

AppendHybrid requires the current attachment and the previous digest
(null only at creation). AppendHybridSegment also requires a fresh
attachment and connection, an exact prior end, and replay matching
the original tool and Steer followed by every saved question and answer.
The first new turn must start at the new sample boundary. Empty reopens
do not by themselves change the stored prefix. Exact last-write retries
with their original predecessor can return Unchanged under the active
owner. Earlier retries conflict. Losing the response does not justify
resubmitting the prompt.

ReadHybridPrefix validates all rows in a single SQLite snapshot. Preview
is the initial overlap, LatestPreview the most recent segment. A corrupted
prefix is unavailable. Historical reads confer no live authority. A read
or append currently rechecks the full chain, and each replacement stores
a full sample. Limits still apply. Measure long sessions before considering
the implementation for ordinary use.

NativeHybridPrefixTests uses the same GORYNYCH_HYBRID_RESTART_COPY as the
process tests. Its extra turns and later host identities are synthetic.
The process tests also kill the writer after each of the first two
incremental commits in separate runs.

Run the following on a stopped incremental fixture with numbered
turn-N-source, turn-N-live, journal-after-N and restart-N-history,
restart-N-suffix and restart-N-client JSONL files.

    python tools/Gorynych.JournalProbe/check-native-prefix.py DIRECTORY

This checks frame identities against the original traces, ordered work
and message text against replay, and the digest chain against SQLite.
It does not prove that the host emitted all events or that an omitted
turn was executed. Terminal links may be repeated by client projection.

### Incremental Runtime experiment

NativeHybridPrefixLive uses the isolated Codex setup from the pair test.
AppendTurnAsync is an explicit step between finished text turns. The first
turn can arrive during delivery of the hybrid history. Each append checks
the observed host range, the frames sent to the subscriber and the
service/native ID binding. Calling it with no new turn returns Conflict
and leaves the head unchanged. A retry of the identical storage write
after a lost acknowledgement returns Unchanged.

After a host change the ordinary journal still serves the client.
ObservePrefixAsync requires a single quiet v2 subscriber, a fresh route
and a resume matching the full saved conversation and tool outcome.
It arms capture for subsequent turns only. The first append on the new
connection checks the previous digest and end before opening a segment.
The probe grants no authority to resend inputs or recover in-flight work.

In an isolated Codex 2.17.0-gorynych.1 run the original tool and Steer
produced 25 source events (17 in the cut and 8 later). The joined client
saw 20 history frames, one marker and six suffix frames. One concurrent
turn was saved on this host. A fresh host resumed and saved two more
turns with identical questions and distinct IDs. A final cold resume
checked all three without sending another prompt. The offline check
matched ten messages across two recording segments. Native resume still
placed the tool later and displayed the command differently. The saved
publication order remains necessary.

## Append cost on a warm writer

An ordinary append can reuse verified identities for one scope per store
instance. The hint keeps only IDs, cursors and hashes. The transaction still
checks the route, predecessor, preview, head, ordered positions and hash of
every stored row. A miss, a retry, a new segment or a new store instance
takes the full decode path. Historical reads always decode all rows.
The hint is published after commit and bounded to 4096 turns with IDs of
at most 256 characters. These limits only govern caching.

Run MeasureHybridPrefix in Release with GORYNYCH_PREFIX_BENCH=1 and
GORYNYCH_HYBRID_RESTART_COPY pointing to a stopped pair or incremental fixture.
Use --report-trx to collect stdout. The benchmark copies the SQLite file,
then replays the pair and repeats the second turn with fresh IDs.
For an incremental fixture it preserves the prefix and uses the final
recorded replay to open a new segment with a synthetic connection and
positions. It repeats the last saved turn with fresh IDs. One variant
adds 16384 ASCII bytes to each synthetic answer.
Both source and wire retain the extra text. One writer appends and then
reads the entire prefix after each turn. The median covers the last 15
operations ending at each reported length. Allocations are current-thread
managed allocations during append, not resident memory. Database size is
page count times page size, including pre-existing tables and excluding WAL.

One local Windows run before and after the change, at 256 turns, gave
the following observations. Treat these as workload examples, not latency
targets. No provider, network or simultaneous writers were involved.

| Additional bytes per answer | SQLite bytes | Append ms before / after | Allocated MB before / after | Full read ms after |
| --- | ---: | ---: | ---: | ---: |
| 0 | 1,765,376 | 28.57 / 9.41 | 13.49 / 1.74 | 25.32 |
| 16,384 | 10,088,448 | 57.47 / 22.42 | 29.68 / 9.86 | 36.72 |

Append still scales with stored bytes. Repeated host changes also store
additional full samples. This does not establish a bound for production.

A separate check used three real Codex turns across two connections,
followed by 253 synthetic turns on a third connection. At 256 turns
with 16 KiB extra per synthetic answer the database used 10,731,520
bytes. One comparison measured median append at 73.83 ms before and
32.60 ms after, with 32.02 and 10.05 MB allocated respectively.
ReadHybridPrefix still took 45.84 ms after the optimization. A repeat
on the integrated branch measured 28.72 ms for append and 45.55 ms
for readback. These measurements exclude the host RPC.

## Runtime cost on a long scripted dialogue

Run NativeHybridRuntimeBenchmark alone in Release with
GORYNYCH_RUNTIME_BENCH=1 and --report-trx. No provider is needed.
The scripted host resumes after a tool call and Steer. The first new
turn arrives during the join. The remaining 255 turns use the joined
client. Each answer has 16 KiB of ASCII text. The ingress window is
4096 events and 8 MiB. The test reopens SQLite and checks the ordered
service IDs against all 256 prompt responses.

The timer covers AppendTurnAsync, including host RPC, validation,
SQLite append and, in the original implementation, full readback. It excludes prompt generation. Managed
bytes are process-wide allocations across the asynchronous operation.
Each run reports the upper median over the last 32 turns at each
checkpoint. The table gives the median of three runs per version on
one Windows machine, comparing the storage implementation from 2508293
with 763d02e under the same test. Run order was old/new/new/old/old/new.

| Turns | Runtime ms before / after | Allocated MB before / after |
| ---: | ---: | ---: |
| 64 | 46.45 / 39.81 | 27.83 / 26.00 |
| 128 | 44.66 / 45.51 | 61.24 / 55.65 |
| 192 | 66.08 / 58.17 | 104.04 / 95.28 |
| 256 | 85.59 / 79.91 | 129.72 / 117.41 |

At 256 turns the three times ranged from 84.47 to 96.66 ms before
and 75.89 to 172.81 ms after. The allocation reduction was consistent.
The timing ranges overlap, so the data cannot establish a reliable
latency improvement. Both versions in this comparison requested the
whole resume sample and reread the full saved prefix after each commit.

### Returning the committed digest

AppendTurnAsync now takes the digest of the serialized row directly
from AppendHybrid. The transaction verifies the predecessor, requires
one turn insert and one head update or insert, and rejects additional
row changes during those writes. A new digest is returned after commit.
An exact retry receives the stored digest only after verifying the
prefix and matching the original request. A failed operation does not
advance the collector. No additional full read follows success.

This digest identifies the collector's own write. Another writer may
advance immediately afterwards. The next append still compares the
expected digest and attachment inside the transaction. Reopening a
session still validates the full prefix and the replacement replay.

Using the same scripted benchmark, a fresh baseline on 3e94425 and
three runs with direct digest return gave these results. The new column
is the median of the three upper medians over the last 32 turns.

| Turns | Runtime ms baseline / new | Allocated MB baseline / new |
| ---: | ---: | ---: |
| 64 | 42.87 / 24.95 | 26.35 / 21.16 |
| 128 | 43.99 / 29.28 | 55.99 / 45.88 |
| 192 | 63.31 / 43.31 | 95.28 / 80.60 |
| 256 | 84.85 / 57.28 | 117.39 / 96.78 |

At 256 turns the three new times ranged from 53.09 to 58.49 ms.
Each run independently reopened SQLite and checked all 256 IDs in
order. These timings describe one machine and scripted workload.
Host RPC still returns the complete resume sample, and the warm SQLite
path still hashes the stored rows. Both costs grow with history.

## Cold reconstruction of the three-turn Codex fixture

[NativeColdPrefixReplay](../tests/Gorynych.Tests/ClientV2FaceTests.NativeColdPrefix.cs)
takes GORYNYCH_COLD_PREFIX_COPY pointing to the stopped three-turn directory
checked by check-native-prefix.py. The experiment replays recorded ACP v2
events through ScriptedAdapter, V2Upstream, an in-process host, Conductor
and a normal v2 subscriber. It makes no new provider calls. The adapter
models the transcript, not the original configuration options.

Each run starts in a fresh directory with a SQLite backup of gorynych.db
and the original prompt receipt sidecar. This single-root fixture has no
pending host prompts or active mailbox or report deliveries. The test
clears HostSeen and OtherHostSeen and removes the old attachment because
the original hosts cannot reconnect. No journal, shadow, capture.db,
native-capture.db, replay positions or reference traces are supplied to
the service. The test adapter supplies restart-3-history, replay_complete
and restart-3-suffix. The warm client trace stays outside the service.

| Native input | Client messages | Exact Steer receipt matches | New prompts / Steers |
| --- | ---: | ---: | ---: |
| Complete recorded history | 10 | 1 | 0 / 0 |
| Steer header and chunk omitted | 9 | 0 | 0 / 0 |
| Same Steer text with a different native ID | 10 | 0 | 0 / 0 |

Only initialize and session/resume reached the adapter. Complete replay
preserved role, order and text of all messages, the five assistant IDs,
the tool ID, completion and exit code 0. Both identical questions remained
distinct. All five user messages now had native IDs. The rebuilt journal
lacked the four original end_turn records, the in-progress tool transition
and the Steer annotation. The tool result followed the assistant reply.
The native timeline cannot establish the original order of insertion
relative to the active tool.

The stored Handed receipt survived byte for byte in every run. It ties
one service Steer ID to a scoped native ID and the original dispatch.
The parent service prompt ID is present in that dispatch, without a
native prompt binding. The other three prompts have no retained mapping.
The receipt can identify a matching native input but cannot supply an
omitted body or prove consumption. Current journal reconstruction does
not substitute the service ID even for that exact match.

At updatedAt + 24 hours, both warm and rebuilt journals return the
original receipt for its key. One millisecond later the warm journal
still pins it by service ID. The rebuilt journal contains only native IDs,
so a reservation creates a new Pending receipt. Each lookup uses a fresh
copy and an explicit time. The test never submits the new reservation.
This is a loss of incidental retention beyond the guaranteed window.

Treat transcript text as reconstructible only to the extent supplied by
the harness. Keep retry guarantees independent of cache retention. A
consumer that promises stable service message IDs needs retained exact
bindings. A consumer that promises the original turn boundaries and tool
chronology also needs durable ordering evidence. Neither promise follows
from a full native resume alone.
