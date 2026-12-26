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
