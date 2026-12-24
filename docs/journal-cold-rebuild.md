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
