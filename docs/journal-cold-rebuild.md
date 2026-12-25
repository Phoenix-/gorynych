# Cold recovery of keyed receipts

First storage experiment for [#207](https://github.com/Phoenix-/gorynych/issues/207)
against `2c213a6`. See [the ownership proposal](ideal-architecture.md) and
[the receipt implementation](../src/Gorynych.Service/SessionJournal.PromptReceipts.cs).

## What a caller can rely on

For an outstanding reservation in the same session and operation, preserve
the receipt file across a cache rebuild. With that file intact, retrying
through the receipt store within **24 hours inclusive** of the last update
returns the existing message ID and state. A hit advances the timestamp
when time moves forward. Explicit abandonment releases a reservation.
A pending reservation is inconclusive. A caller must not infer that a
missing response means the input was never delivered.

Beyond that window, reserve sweeps old receipts against the active journal.
An old receipt can disappear on a reservation for *another* key, even
before the original caller retries. A later rebuild cannot recover a swept
receipt merely by restoring the old transcript. Do not promise deduplication
beyond the window or retry automatically on cache loss.

| Cold history | At 24 h minus 1 ms and at 24 h | At 24 h plus 1 ms |
| --- | --- | --- |
| Original rows | Existing | Existing |
| Only the receipt file | Existing | Fresh |
| Original rows trimmed out | Existing | Fresh |
| Replace preserving message IDs | Existing | Existing |
| Replace with identical text and new IDs | Existing | Fresh |

Existing means the same ID and state, including Pending. Fresh means a new
ID and a new Pending reservation. Neither result by itself proves the
number of native executions.

## Reproduce

Run from the repository root with the .NET SDK.

```powershell
dotnet run --project tests/Gorynych.Tests -- --filter "FullyQualifiedName~JournalColdRebuildTests"
```

[JournalColdRebuildTests](../tests/Gorynych.Tests/JournalColdRebuildTests.cs)
uses synthetic data and real v1 and v2 journal writers. Each source reserves
a bare prompt digest and a candidate internal insert-only key
(`steer:` plus the same digest), then records identical text with distinct
IDs. One receipt is Handed and the other Pending. The test swaps roles and
checks both. These are storage keys supplied by the test. Public steering
support cannot be inferred from this experiment.

Each time sample opens a separate copy to avoid refreshing the next sample.
The test checks that trim and Replace leave the receipt bytes intact and
that reserving a key does not append transcript rows. It copies only active
history when needed, excluding backups and native marks. The receipt-only
case copies just `.prompt-receipts.json`. Never use `SessionJournal.Delete`
to simulate eviction, since it removes the receipts too.

## Remaining recovery work

A real cold rebuild also needs to invalidate stale host and client cursors
and native marks, then request available history without submitting input.
Compare live, replayed and rebuilt views and count native insertions and
executions independently. Keep mailbox delivery evidence separate. This
storage test does not exercise a host, native history or the public wire.

## Cursor invalidation and Claude history on Phoenix-PC

[JournalColdReplayTests](../tests/Gorynych.Tests/JournalColdReplayTests.cs)
adds two deterministic cases (v1 and v2) and an opt-in comparison on local
snapshots. This is a storage and replay experiment. It does not change
eviction behavior in the service.

The deterministic cases demonstrate three independent hazards.

- An empty journal can coexist with a stale native mark. Start native
  history from the beginning when its base is gone.
- Restoring either HostSeen or OtherHostSeen can suppress a resent event
  even on an empty feed. The test starts a new feed without those cursors
  and checks that each stamp is accepted once. A live takeover also needs
  to reconcile the host backlog against imported history before publishing.
- Two different histories can both end at position 2. Reading after the
  old position silently returns nothing. A client must restart replay if
  its position belongs to another history generation.

The test retains a pending receipt across the import. Reopening the
journal leaves it pending with the same ID. Resetting progress must never
authorize submission.

### Snapshot experiment, 25 December 2026

Matched local Claude project JSONL files to journal filenames by session ID
and filename hash. All 73 pairs had stable lengths and modification times
during copying. This check cannot prove the two producers were synchronized.
The sample covered 167,907,122 native bytes. No live agent was started.

Each trial reads the native file from the beginning through Claude's
TranscriptHistory, plans a full import with HistoryCatchUp, appends through
SessionFeed into an empty v2 journal (5,000 entries, default byte limits)
and reopens it. This bypasses host transport, conductor buffering, child
transcript discovery and client projections. The baseline uses the existing
mixed journal reader. Both sides use its v1 view for the comparison.

72 pairs yielded nonempty rebuilt histories. For each one, requesting
another replay from its resulting native mark returned zero updates.
The remaining file had seven meta inputs and fourteen local command
records filtered by the adapter. Its reference journal contained four
user chunks, three session info updates and two usage updates. An empty
native replay cannot certify that an old client view was empty.

The 72 nonempty imports took 9.46 s summed, with a median around 69 ms in
one local run alongside other tests. This includes parsing, import, writing
and reopening. It excludes copying, reading the reference, comparison and
the second native read. OS file caches were warm. These are diagnostic
timings, not session startup latency.

| Root view across 72 pairs | Result |
| --- | --- |
| Concatenated user and assistant text both equal | 29 |
| Only assistant text equal | 30 |
| Both different | 13, including all three trimmed references |
| Distinct message IDs, reference / rebuilt / shared | 4,581 / 4,271 / 2,609 |
| Distinct tool call IDs, reference / rebuilt / shared | 6,434 / 5,717 / 5,208 |
| Rows carrying a Steer flag, reference / rebuilt | 23 / 0 |
| Rows carrying peer origin, reference / rebuilt | 396 / 0 |

Root excludes rows with a routed subagent session. IDs are counted once
per file and summed across pairs. Rows are not delivery counts. Text is
concatenated per role in journal order, ignoring chunk boundaries. It
cannot prove turn alignment, tool semantics or attachment fidelity. A
difference can reflect adapter filtering, history changes or retention.
A missing flag does not establish that the text was lost.

**Decision:** keep the existing journal. Recoverable text alone cannot
reconstruct authorship or establish insertion acceptance. For any promised
view that needs these facts, identify durable evidence and a proven join
before eviction. Preserve unknown when the join is missing.

### Repeat on offline copies

Set `GORYNYCH_COLD_CLAUDE_COPIES` to a directory with one subdirectory per
pair. Place `native.jsonl`, `reference.jsonl`, the optional original
`reference.jsonl.trimmed` marker and an empty `ready` file in each. Only
mark stable copies ready. The test stages reference reads and new journals
in disposable directories. It prints metrics without transcript bodies.

```powershell
dotnet run --project tests/Gorynych.Tests -- --filter "FullyQualifiedName~JournalColdReplayTests" --output Detailed --show-stdout All
```

A passing comparison means the probe ran. Review the COLD lines for
unavailable history and differences. The probe makes no parity assertion
against arbitrary historical files. Host takeover, native execution counts,
Codex history and end-to-end ACP/AHP replay remain separate checks.

## Input differences and Codex cold reads, Phoenix-PC, 25 December 2026

The follow-up repeats the Claude sample and adds Codex. The diagnostic
compares ordered nonempty root user text chunks, preserving repetitions.
It keeps exact comparisons separate from candidate explanations. A match
after joining blocks, skipping an input or taking a suffix cannot establish
identity, delivery, causality or a safe retry. The tests never feed these
heuristics back into the service.

### Claude

Of 72 nonempty imports, 30 had equal concatenated assistant text and
different user text. The following categories partition those 30 by the
operations sufficient to align the text in order. The classifier gives
Steer precedence over peer origin when a row carries both.

| Difference | Sessions |
| --- | ---: |
| Extra native task notifications only | 13 |
| Reference peer or report input, sometimes with native notifications | 6 |
| One native input joins two reference blocks with two LF characters, sometimes with notifications | 4 |
| Reference slash command | 1 |
| Reference Steer, sometimes alongside other differences | 6 |

Five of the six Steer cases had no peer origin. In each, the missing text
occurred inside a longer text block in an api-request-blob in the native
file. The stock replay did not emit that input. The sixth was a peer
delivery also marked as steered. Searching request bodies for matching
text cannot safely reconstruct an insertion or its acceptance. The 13
pairs with different assistant text remain outside this classification.

### Codex

The test used 159 stable local rollout copies (884,414,522 bytes), excluding
three recently active pairs. Codex CLI 0.179.0 ran in an isolated temporary
CODEX_HOME. No prompt, thread start or thread resume was issued. With just
the rollout files, thread/turns/list returned turns for both legacy threads
and zero turns for all 157 paginated threads. Restarting with the complete
directory and checking thread/read on three samples also yielded no turns.

For the second pass we copied only history rows for matching thread IDs
from a read-only SQLite connection into the temporary thread_history_1.sqlite.
Each thread was read in a separate transaction. The projection's next
rollout byte offset had to match the copied file length. This is a coverage
check, not proof of an atomic snapshot across the harness and Gorynych.
One thread failed this check and was excluded. All 156 remaining paginated
threads returned turns. The result is specific to this build and export
path. It says nothing about whether a harness can rebuild its own index
by another route. A successful empty response alone cannot authorize
discarding existing history.

We replayed full ascending pages through CodexAgent.ReplayOf and the same
cold journal path as Claude. This uses the built-in adapter's root mapping,
without loading child histories or reproducing the external codex-acp wire.

| Root user text comparison, 158 nonempty pairs | Sessions |
| --- | ---: |
| Same ordered chunks | 28 |
| First reference spawn chunk equals two native blocks joined with two LF characters, all remaining chunks equal | 63 |
| Strict suffix of native chunks, all with trimmed references | 43 |
| Other, including 19 trimmed references | 24 |

124 references had a trim marker. The concatenated assistant text matched
exactly in 96 pairs. In another 53, all with trimmed references, it was a
suffix of the rebuilt text. Nine need further analysis. The rebuilt root
rows retained none of the 52 Steer flags or 432 peer origin tags. These
are row counts. Text can survive without its provenance.

The timed import of 223,448,310 bytes of exported pages took 34.8 seconds
summed across 158 pairs in the final run. The separate app-server page
export took about 10 seconds across 159 snapshots. The import timer excludes
SQLite staging and the app-server export. Retention and the different input
formats preclude a direct speed comparison with Claude.

### Repeating the Codex comparison

Set GORYNYCH_COLD_CODEX_COPIES to a directory of offline pairs with the
same ready marker and reference files as above. Replace native.jsonl with
turns.jsonl containing one JSON result object per line from thread/turns/list
in ascending order, full items, 50 turns per page, following nextCursor to
the end. Prepare the export separately. The test only reads the snapshots.
Use the same test filter as above. The difference field gives an ordered
text diagnostic. A missing or empty export is never a parity result.

**Storage implication.** Keep authored inputs, delivery evidence and
provenance available independently of native text until their owner can
reproduce them. Before replacing a view, require positive evidence of source
coverage and account for trimmed prefixes. Do not repair differences by
dropping notifications, parsing private request blobs or matching text.

## Ownership audit

The [storage obligations inventory](session-storage-obligations.md) maps
the observed gaps to recovery decisions, evidence owners and release points.

## Handoff and cold replay follow-up, 25 December 2026

The baseline for this follow-up includes the three commits in #242. The audit
above describes the earlier baseline. These tests run against temporary files.

### A client can miss host output even when execution and settlement succeed

In the [host test](../tests/Gorynych.Tests/HostTests.cs)
`ColdCursorWithAnActiveHostAfterTheJournalDisappears`, one client keeps its
resumable link across an orderly conductor restart. Its prompt runs in the
same in-process adapter host throughout. Delete only the temporary JSONL
between conductors. The host buffers the middle of the reply. The terminal
can arrive in the gap or after adoption.

Before the fix, the link remembered position 3. The next conductor received
both remaining pieces, wrote them below or at the old cursor, and returned
`end_turn`. The client saw only the first piece. Replaying all host events
could redeliver effects already accepted by Coordination.

The experiment persists a per-session lower bound for new positions with
the existing host handoff snapshot. The next writer takes the maximum of
that floor and the actual journal end before assigning positions. The
first append across a gap marks history trimmed. The host delivery cursors
stay unchanged. Both writers now deliver the tail once in both timings,
with one execution and one end. The missing prefix remains absent on disk.

This covers a clean hosted handoff with the new service on both sides.
It does not cover power loss before persistence, an old binary rewriting
the overlay, arbitrary file substitution, or deciding which part of a
native rebuild a returning client has already seen. A numeric floor cannot
identify a transcript. Do not enable eviction on the strength of this test.

### ACP v2

The public v2 resume path currently accepts replay from start or no replay.
The numeric link cursor above belongs to the compatibility path. The
[v2 test](../tests/Gorynych.Tests/ClientV2FaceTests.ColdCursor.cs) uses a
scripted adapter with native history. After JSONL loss with an orphaned
native mark it observes a request from start, one copy of both messages,
one replay completion and no prompt dispatch. Two independent host cursors
continue to reject old deliveries. The test runs with both journal writers.

### Fresh local Claude copies

The offline probe copied 73 native transcripts paired by session ID with
service journals. Length and modification time were stable across copying.
This does not establish a common instant across producers. One native
replay yielded no updates against 11 reference rows and is excluded.
For all 72 comparable pairs, replay using the final native mark against
an empty cache would have returned zero updates.

After removing child routes, ordered concatenated user text matched in
29 pairs, assistant text in 59, both in 29. Three references had a trim
marker. Of the 13 assistant differences, native text was a strict suffix
in five, the reference was a strict suffix in one, one side had a single
extra interior span in two, and five remained unclassified. Differences
are diagnostics only. They neither prove loss nor establish identity.
The fresh sample covers Claude only. The earlier Codex run is separate.
