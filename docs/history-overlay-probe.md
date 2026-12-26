# Partial history overlay probe, 2026-12-26

This is an offline feasibility check for [history overlays](history-overlay.md).
No change to the reader, writer or recovery path. Do not remove the journal.

## Space on two machines

On each machine copy primary journals to an empty scratch directory per
adapter. Match sessions by catalog agent, omit other agents, preserve the
presence of each adjacent .trimmed file. Reject copies whose size, mtime,
file identity or trim status changes during copying. This gives per-file
observations, not a simultaneous database snapshot. No copies were rejected
for these groups. Run `python tools/Gorynych.JournalProbe/history_overlay.py
inventory DIRECTORY` once per directory. The output observations.db must
not already exist.

| Machine | Adapter | Journals | Trimmed | JSONL bytes | SQLite bytes |
|---|---|---:|---:|---:|---:|
| Phoenix-PC | Claude | 66 | 3 | 62,984,906 | 2,494,464 |
| Phoenix-PC | Codex | 190 | 145 | 1,342,438,169 | 7,847,936 |
| R-PC-167 | Claude | 50 | 30 | 267,504,715 | 5,132,288 |
| R-PC-167 | Codex | 29 | 21 | 190,841,095 | 2,289,664 |

The four fresh databases use 17,764,352 bytes, 0.95% of 1,863,768,885
bytes. This includes pages and indexes, excludes WAL and obligations.
The inventory retains local sequence, message IDs, selected input metadata,
changes in tool status, explicit child IDs and turn boundaries including
legacy agentTurn. It omits transcript bodies and tool payloads. Of the Claude
observations 2,338 lack a direct anchor. Keep them unbound. A non-null key
alone does not demonstrate a match either.

This candidate set includes some reproducible IDs and misses facts absent
from the surviving journals, including some identity mappings. It is
neither a lower nor an upper bound on lifetime storage. 199 of 335 files
are trimmed. Measure incremental growth before setting any safety limit.
No conclusion about replay latency follows from the size ratio.

## Native sources and historical reads

On Phoenix-PC use one long inactive transcript per adapter. Copy the native
file and compare with root updates from a fresh ACP v2 process using
`_session/read` from start and the corresponding trimmed service journal.
Both reads reached replay_complete. No prompts or Steers were sent.
This avoids opening a writer on an existing conversation. These are
historical reads, not live session/resume or a shared atomic cut.

* Codex 2.17.0-gorynych.1, session 01a1e601…, 142,497,043 native
  bytes and 17,002 root updates.
* Claude 0.119.2-gorynych.2, session ded3d923…, 23,666,987 native
  bytes and 7,649 root updates.

Run the same script with `compare NATIVE_JSONL UPDATES_JSONL JOURNAL_JSONL`.
The five output columns count distinct non-null candidate IDs in each role.
The middle file contains bare updates for one root. Intersections compare
exact strings only. They do not prove content parity or assignment.

| Entity | Native | Read | Journal | Native ∩ read | Read ∩ journal |
|---|---:|---:|---:|---:|---:|
| Codex user | 562 | 562 | 64 | 562 | 64 |
| Codex agent | 1,298 | 1,189 | 196 | 1,189 | 188 |
| Codex tool | 4,764 | 4,764 | 901 | 4,764 | 833 |
| Claude user | 432 | 393 | 100 | 383 | 2 |
| Claude agent | 487 | 571 | 126 | 487 | 126 |
| Claude tool | 1,272 | 1,272 | 460 | 1,272 | 455 |

Codex uses completed items, client_id when present for user messages
and item.id for the selected tool kinds. A separate response-item
call_id comparison matched only 79 tool IDs. Claude candidates are
text-bearing user UUIDs, assistant message.id and tool_use IDs. Assistant
row UUIDs matched zero agent IDs. Counts vary with native event types,
synthetic inputs, compaction, filtering and the period retained. Especially
for Claude, do not infer missing prompts from unmatched service IDs.
Have each adapter identify its stable native keys. Retain proven aliases
when an ID was already exposed to a client. Never join by equal text.

## Assembly with missing evidence

Run `experiment DIRECTORY` on a quiescent copy of the
[three-turn Codex fixture](native-hybrid-pair.md). This separate live
experiment recorded a real resume. Read the initial dialogue and three
hybrid bindings from capture.db, then try the Handed receipt alone,
then no evidence. Keep the stream from restart-3-history.jsonl intact.
Annotate only unique user headers in scope. Compare the resulting service
IDs against journal-after-3.jsonl in order. Order checks the result and
does not select the binding.

All three views preserved ten messages. They recovered five, one and
zero of five service user IDs respectively. The full case uses diagnostic
data that a cold service cannot assume it still has. The receipt is
evidence of an alias in this fixture, not permission to retry. Unknown
or contradictory identities remain unbound. This checks identity only,
not restoration of tool chronology, pending work or turn ends.

## Repeat opens on native forks

On 2026-12-26 the same two long sessions supplied whole-session forks
through ACP v2. Each test used a new adapter process for each operation,
one _session/read and two session/resume calls from start on the fork,
without prompts or steering. Use the same native executable paths as the
service. The initial Claude fork request failed during launch without
CLAUDE_CODE_EXECUTABLE. The SDK had already written the copy. Its 4,784
forkedFrom links confirmed the source before opening that copy.

For each fork save the three root update streams in read.jsonl,
resume.jsonl and repeat.jsonl. Run
`python tools/Gorynych.JournalProbe/check-resume-ids.py DIRECTORY`.
It compares parsed headers and chunks for user and agent messages, tool
updates and terminal updates before replay_complete. It excludes child
streams, session messages, cursors, compactions, notices and runtime state.

| Fork | User headers | Agent headers | Selected events per open | Changed events |
|---|---:|---:|---:|---:|
| Codex | 562 | 1,189 | 16,401 | 0 |
| Claude | 42 | 57 | 747 | 0 |

All 562 Codex user IDs appeared in both original and fork, but session
messages fell from 27 to 11. None of the 42 Claude user header IDs appeared
in the source read. Identity must stay scoped even when a fork reuses IDs.
Both Claude opens faithfully repeated an incomplete historical read.

### Claude compaction counterexample

The original Claude read has 393 user and 571 agent headers. Both native
files have six compaction boundaries. At the fifth the original has a
string logicalParentUuid absent from the file. The adapter can follow
compactMetadata.preservedSegment.tailUuid to an earlier record.
The SDK copy has a null logicalParentUuid and a remapped tail pointing
to the preceding record. The string guard in linkCompactBoundary skips
that case. The four earlier boundaries disappear from replay.

With SDK 0.3.355 and the installed Claude adapter run
`node tools/Gorynych.JournalProbe/check-claude-fork.mjs NODE_MODULES CWD SOURCE_UUID FORK_UUID`.
The probe loads both existing histories without opening an agent. It
supplies that single candidate edge in memory to the installed adapter
helper. SDK history grows from 474 to 4,345 messages. At every position
role and message content match the original, 4,333 identities match by
explicit forkedFrom and 12 by unchanged UUID. These are SDK records,
not ACP headers. The experiment checks one known fork against its source.
It does not grant permission to infer links across rewinds, missing
segments or arbitrary branches. No adapter fix has been installed.

### Consequences for ownership

In the Claude journal, 48 of 50 report delivery IDs, 11 of 11 mailbox
IDs and all 39 remaining user IDs were absent from the original read.
In Codex, all 64 matched, including two marked Steer. These are surviving
journals potentially rewritten during catch-up. They cannot establish
what ID a client originally saw. Capture that ID and the acknowledged
native identity at submission before any replacement. Recheck after
cache loss. A successful repeated read cannot certify completeness.

On the same inventory, filtering SQLite copies in memory by trim marker
and vacuuming each group separately gave 4,464,640 bytes for 136 unmarked
journals (310,874,355 bytes) and 11,526,144 for 199 marked journals
(1,552,894,530 bytes). Page packing differs from the original measurement.
Even the unmarked group cannot establish that the history was never
replaced. The observed size ratio is not a two-month growth rate.

### Isolated adapter check

Claude ACP branch fix/fork-boundary-207 at 057a9a6 (base 6f1d1cc)
tested the candidate inside the shared parent lookup used by replay
and rewind. A null logical parent can use a unique earlier preserved
tail when both records carry fork evidence from the same source.
The adapter did not need any additional storage or service changes.

On the same existing fork, the local build restored 393 user headers
and 571 agent headers. The read returned 7,649 root updates and the
two fresh resumes returned 7,650 each. All 7,248 selected events matched
in both comparisons. This is a local experiment, not a released adapter.

## Public identity across a cold reopen

For the isolated Codex 2.17.0-gorynych.1 run 323d94f1… use
`python tools/Gorynych.JournalProbe/check_input_identity.py DIRECTORY`.
The original prompt started a tool, a Steer arrived during that tool
and another prompt repeated the Steer text. The probe checks three
explicit pairs from pairs.jsonl against live.jsonl and source.jsonl,
then checks the root replays cold-1/2 and client-1/2. It expects exactly
one block per input in this fixture. It never uses text to form a pair.

On each cold open the client received all three adapter IDs and zero
of the three originally published service IDs. Applying the recorded
bindings offline recovered all three prior IDs. This is a counterexample
to treating the current cold path as transparent to a second client.
It does not prove a binding was durably available after cache loss.
It also explains why matching a rewritten journal to a later native
read alone cannot establish continuity. The adapter and service can
agree after replacement while the original client saw different IDs.
See [identity across clients](ideal-architecture.md#identity-when-another-client-takes-over).

## Retry identity at the insertion boundary

On 2026-12-27 the Codex 2.17.0-gorynych.1 source tests for prompt
idempotency and steering passed (14). The Claude fork at 057a9a6 passed
six ACP v2 idempotency tests. Gorynych passed 116 tests covering mailbox
storage, SQLite, hosted restarts and delivery. These are isolated suites,
not a demonstration of end-to-end delegation.

Both adapters can recognize an earlier keyed session/prompt by reading
retained native identities. Codex rejects a failed lookup in the tested
case. The Claude PromptKeys implementation treats a rejected history read
as an empty map. A cold instance with a retained ID skipped submission.
A cold instance with a failed read invoked the simulated submission once,
as did an empty history. All returned the same ID. Run
`node tools/Gorynych.JournalProbe/check-prompt-retry.mjs PATH_TO_CLAUDE_ACP`
against a built adapter. This exercises the real key lookup and a simulated
send. It does not establish a duplicate execution in Claude Code.

An insert-only steering acknowledgement cannot inherit these guarantees.
Before delegating retries, test both a failed lookup and a successful but
incomplete read. Count actual dispatches independently of response IDs.
Require an explicit guarantee for the selected operation, recipient and
retention window. A key forgotten by the agent may start a new submission.

### Failures during a Claude retry

In the Claude adapter experiment at 3e0693f on top of 057a9a6, an explicit
read failure, a missing logical parent reported by the compaction reader,
or a rebuilt chain that cannot reach the active leaf rejects the keyed
prompt before dispatch. The failed lookup is discarded. On retry after
recovery the ACP test client gets the original ID without sending input
to the SDK. These tests use a simulated SDK. The standalone probe above
now reports zero additional sends for both retained and unavailable
history. A successful empty result still permits one send. Silent data
loss that appears as an ordinary empty history remains indistinguishable
without further evidence.

### Reusing IDs and preserving the acceptance boundary

On a second Codex fixture (f70647cd…) a test adapter honored the existing
service ID for unkeyed prompts. The same check_input_identity.py probe
found two unchanged public IDs out of three on both cold opens. Applying
the recorded bindings recovered the third, an insert-only Steer. No
production contract changed.

Before dispatch the current service can already have acknowledged and
published an input. An immediate cancellation can leave no recipient
record at all. The feature accepting the input owns that visible fact
and its cancellation outcome. A transport-only core cannot replace it
with a native alias or redeliver it during reconstruction.

### Reopening an adapter-owned transcript without service IDs

The isolated test in
[ClientV2FaceTests.NativeOwnedInput.cs](../tests/Gorynych.Tests/ClientV2FaceTests.NativeOwnedInput.cs)
supplies an adapter history to NativeIngress. One input precedes the
SQLite base cut. A second input with identical text and a different ID
may follow in the tail. No service input, receipt or alias is supplied.
After reopening the store the diagnostic ACP v2 replay returns exactly
the supplied IDs, with one header and chunk per input. The service journal
position stays fixed and the test agent receives zero prompts. A stored
checkpoint without range proofs cannot produce a verified view.

This establishes the storage side only. Cancellation before dispatch
and an unobserved insertion can both leave no second row. An observed
insertion followed by loss of the adapter response can produce the same
history as loss of the downstream response after the service saw success.
Replay cannot by itself decide which party received a response or whether
an uncertain request can be retried.

The live replay guard with a current attachment still refuses root user
rows without service input evidence. Retain the guard until Runtime can
prove the publication boundary and exclude omitted local inputs. Never
fall back to the unbound diagnostic reader for a live subscription.

## Identity before journal replacement

NativeInputIdentityLive is an opt-in ACP v2 test on a new root. Set
GORYNYCH_LIVE=1 and GORYNYCH_CODEX_DIALOGUE_ENTRY or
GORYNYCH_CLAUDE_PROCESSING_ENTRY to the corresponding adapter entry.
Use the same native executable as the service (CLAUDE_CODE_EXECUTABLE
for an SDK install without a bundled CLI). Capture test stdout with
--report-trx to find the directory. Keep traces local.

The first prompt requests one five-second sleep. While the tool runs,
the test submits a Steer. After settlement it sends the identical text
as an ordinary prompt. The harness records the acknowledged prompt IDs
and the insertion result, then checks the service IDs against the warm
journal before reopening. Each of two independent copies keeps the
session database and receipt, clears host ownership and positions,
and starts without transcript files, capture or client cursor. A test
stream logs RPC method names and blocks prompt and steering writes.

On Codex 2.17.0-gorynych.1 the three service IDs differed from all three
adapter IDs. The latter matched the completed UserMessage client_id
fields in the original rollout in order. Both cold clients received
those same three adapter IDs. The two identical texts retained distinct
IDs. Each restart issued initialize, _session/read and session/resume
only. A prior trimmed journal matching 64 of 64 user IDs cannot establish
that service IDs survived from initial submission.

Run the offline check on the stopped test directory and its own native
rollout. It assumes this small single-incarnation fixture with one text
chunk per user input. The evidence file is test instrumentation.

    python tools/Gorynych.JournalProbe/history_overlay.py identity DIRECTORY ROLLOUT_JSONL

On each pass the complete observations recovered three service aliases,
the independent receipt alone recovered the Steer, and the empty set
recovered none. Giving the Steer a second contradictory target left
only the first prompt mapped. All four views preserved native events.
The offline check does not change client output or establish consumption.

The installed Claude adapter 0.119.2-gorynych.2 reported -32000
(expired login) before tool use. The Claude live case remains unverified.

## Service-issued prompt IDs on the isolated Codex adapter

The [ACP v2 prompt lifecycle](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle)
identifies user messages and their chunks by messageId. The service
already supplies its own ID to the adapter in _meta["gorynych/messageId"].
The test uses this existing private field on a trusted local link.
No client capability or ordinary adapter behavior changes.

Use a clean checkout of the Codex fork at 28a88dd with its build
dependencies installed. From the repository root, choose a fresh
output file and run the following in a disposable PowerShell process.

    $entry = Join-Path $env:TEMP ("prompt-" + [guid]::NewGuid() + ".mjs")
    node tools/Gorynych.JournalProbe/build-prompt-id-probe.mjs CHECKOUT $entry
    $env:CODEX_PATH = (Get-Command codex.exe).Source
    $env:CODEX_CONFIG = '{"model_reasoning_effort":"low"}'
    $env:GORYNYCH_TEST_PROMPT_ID = '1'
    $env:GORYNYCH_LIVE = '1'
    $env:GORYNYCH_CODEX_DIALOGUE_ENTRY = $entry
    dotnet test --project tests/Gorynych.Tests -c Release --filter "FullyQualifiedName~NativeInputIdentityLive" --report-trx

The builder replaces one unkeyed prompt branch in memory. It requires a
service-issued UUID and deliberately fails if missing or malformed. It
does not authenticate callers, handle collisions or negotiate support.
Never install or expose this adapter. Keyed requests and the independent
Steer control retain their existing handling.

Run the offline identity command above on the resulting directory and
the matching Codex rollout. The explicit evidence counts stay 3/1/0.
The public counts include messages whose ID already matches. Both cold
copies agreed in each run.

| Adapter | Directly preserved public IDs | With offline Steer receipt |
| --- | ---: | ---: |
| Installed 2.17.0-gorynych.1 | 0/3 | 1/3 |
| Isolated unkeyed prompt change | 2/3 | 3/3 |

Both ordinary prompts kept their IDs through submission, live updates,
the adapter's native recording, and two independent cold client replays.
The second prompt repeated the exact Steer text. The actual cold client
still saw the adapter's separate Steer ID. Applying the receipt is only
an offline comparison. The only observed upstream methods during each
recovery were initialize, _session/read and session/resume.

UnkeyedPromptCancelledAfterPublicationKeepsServiceIdWithoutDispatch
holds ForwardGate until the client has received both the response and
the input, then sends session/cancel. The adapter receives zero prompts.
A second client sees the same ID from the retained journal. This is a
journal-backed reopen. Without an adapter event, an alias cannot recover
the body after eviction. Keep the original acceptance boundary and
preserve such entries separately before considering cache removal.

## Alternative acceptance point for a transit prompt

TransitPromptAcceptance exercises a different policy for one unkeyed
ACP v2 text prompt on a dedicated connection. It keeps the installed
adapter contract. Only a successful response to this request with a
nonblank messageId proves insertion. The transport forwards the session
and text without supplying a public message ID. The adapter ID is used
for the journal, the attached viewer, the response and journal replay.

The test connects an isolated request handler to a scripted ACP v2
adapter over two JSON-RPC links. It uses the service's ForwardGate,
SessionFeed.PublishV2PromptAsync, journal and two real ACP v2 viewers.
The request handler runs only in the test assembly. It bypasses the
ordinary Conductor.PromptV2Async and adapter host compatibility path.
Run the ten cases with the filter FullyQualifiedName~TransitPromptAcceptance.

| Event | Observed outcome |
| --- | --- |
| Cancel while waiting for dispatch | Request cancelled, zero adapter prompts, no public input |
| Cancel in flight, then successful insertion response | Cancel forwarded, confirmed ID retained |
| Cancel after insertion response but before publication | Same confirmed ID published once |
| User echo before or after response | No early publication or duplicate input |
| Adapter response lost after echo | Uncertain outcome, no public ID or automatic retry |
| Only injected or blank ID in response | No insertion acknowledgement |
| Caller disconnect after acceptance, before or after journal write | Viewer and journal replay retain one confirmed input |

The barriers separate adapter acceptance, journal publication and the
caller reply. The dispatch decision and cancellation share a lock. Once
dispatch is admitted, the write precedes a forwarded session/cancel.
A caller disconnect cannot cancel completion of the accepted operation.

The single-use handler observes only user echoes. It does not sequence
early agent output, terminal updates or concurrent producers, handle
a service crash between acceptance and persistence, or reconcile an
unknown result on cold resume. Journal replay here uses the retained
journal. Before changing the real path, carry the insertion response
through the host independently of turn completion and verify ordering
against early output and route changes. Keyed requests, local commands,
queued work and Coordination keep their own acceptance rules.

## Three cold clients on a native thread

`NativeColdClientHandoffLive` is an opt-in control for the proposed-ID Codex
experiment. Use the isolated entry built with `build-prompt-id-probe.mjs`,
set `GORYNYCH_CODEX_DIALOGUE_ENTRY` to it and enable both `GORYNYCH_LIVE=1`
and `GORYNYCH_TEST_PROMPT_ID=1`. The test creates a native session and spends
two real prompts. It uses in-process host links and a real adapter process.

Each ACP v2 client gets a fresh Conductor, host, adapter and data directory.
Only the service database is copied. The test clears the host route and both
host cursors and checks that the journal starts empty. Native history remains
available. The first client supplies a random word. The second resumes and
requests the word without repeating it. The third resumes for reading only.
The adapter input guard permits each planned prompt once and blocks Steer.
The evidence directory contains the method logs, client updates and native
replay rows. It contains prompt text.

On the Codex probe both cold opens preserved the IDs, roles, message order
and text of all preceding turns. The two identical answers retained distinct
IDs. The adapter saw one prompt, one prompt and zero prompts respectively.
The replay assertions use this adapter's empty headers and single text blocks.
Live answer chunks may split arbitrarily.

This checks continuity after completed turns. The service still acknowledges
before dispatch and the probe adapter adopts the proposed ID. To establish
upstream acceptance, repeat with the ordinary adapter and the upstream reply
as the source of the ID. Loss before that reply must remain uncertain without
automatic resend. Loss on the client side after that reply must preserve the
accepted ID on a subsequent native open.

## Adapter-issued IDs on a dedicated host

`TransitColdHostLive` uses the stock Codex ACP entry specified by
`GORYNYCH_TRANSIT_CODEX_ENTRY` with `GORYNYCH_LIVE=1` and the proposed-ID
experiment disabled. It creates a native session and spends two prompts.
Each pass starts a fresh AdapterHost and process. The test speaks v2 directly
through that host, using the single-request TransitAttempt and a fresh
SessionFeed for each prompt. The normal Conductor and UpstreamV2Adapter
translation path do not participate. The test reads replay at the host link.

With codex-acp 2.17.0-gorynych.1 the first caller received the adapter ID.
The second caller disconnected after publication and before receiving
its response. Each live echo carried the ID from the corresponding adapter
reply. On two cold resumes, the native history before replay_complete
contained the expected IDs, roles, text and ordering, including the second
input on the final read. The second answer reproduced the first code word.
No service database, journal or identity map was supplied on resume.
The three processes saw one, one and zero prompts and no Steer.

This demonstrates recoverability after completed native turns and downstream
response loss. It does not show durability immediately at acknowledgement,
prove provider consumption, or settle a lost upstream reply. The test waits
for idle before stopping each process. The ordinary service still publishes
early. Its client fanout and cancellation need separate integration checks.

## Insertion through the compatibility host

TransitAdapterHost and TransitStockHostLive opt in only inside the test
process. They use the normal client connection, Conductor, InProcessHosts
running AdapterHost, UpstreamV2Adapter and SessionFeed. No public setting
enables this path. Scope is one dedicated Codex root, one unkeyed text
prompt at a time and publication tracking enabled at both ends.

The service passes a private attempt identifier over the host link.
The compatibility adapter removes it before sending the prompt upstream.
It returns the adapter-issued ID over the private prompt binding channel
before waiting for idle. The service checks the attempt, root, source RPC,
connection and current route before journaling the input. The public ID
in the response and user updates comes from that binding. The attempt
does not authorize retries. Only the test path changes acceptance.

Early root updates wait in order for the adapter response. The queue
holds at most 512 frames and has a 1 MiB cumulative staging budget.
Overflow detected before binding, a missing ID and a lost host before
confirmation all failed without publishing user input. An echo and
agent output before confirmation, including an early idle, produced
one user input followed by the answer after confirmation. Another test
held idle until after the client received the ID. Cancellation before
dispatch produced zero adapter prompts. This does not cover approval
interleaving, child sessions, concurrent producers, host adoption,
overflow during drain or durable recovery of an uncertain insertion.

To repeat, use GORYNYCH_LIVE=1, GORYNYCH_CODEX_DIALOGUE_ENTRY pointing
to the installed Codex ACP entry, CODEX_PATH pointing to codex.exe and
GORYNYCH_TEST_PROMPT_ID unset. Run TransitStockHostLive with --report-trx.
Each run creates two new roots and submits three text prompts in total.
The interruption case kills only the test adapter process tree and drops
the in-process host connection. Each restart uses a fresh service, host,
adapter and client. Only the catalog database is copied, with host routes
and cursors cleared. No journal, capture, or separate ID map is copied.

Two runs on 2.17.0-gorynych.1 with low reasoning effort gave the same
results. After two completed turns and two restarts, the four message
IDs, roles, order and text matched. The second answer reproduced the
random word. Adapter prompt counts were 1, 1, 0.

In the interruption case the client initiated shutdown as soon as it
received the first ID. Process tree termination and link drop took 44.82
and 48.72 ms locally. Neither run observed an end-of-turn update before
shutdown. The second run additionally checked at notification ingress
before staging. Each fresh resume returned just the user header and text
chunk with the accepted ID. The new adapter received initialize,
_session/read and session/resume, with zero prompt or Steer requests.
These observations do not establish an fsync boundary, survival of power
loss, provider consumption or completion of the interrupted turn.

## Losing the echo or the adapter response

TransitPromptFaultLive uses the TransitStockHostLive setup with a
test-only NDJSON filter between the stock adapter's stdout and
UpstreamV2Adapter. Each run creates two new roots and submits one
ordinary text prompt per root. The filter records the order of updates
for that root and matches the response by the actual JSON-RPC request
ID. Only the test can see the dropped frame. The replacement adapter
has no filter and the fresh service receives only the catalog copy
described above. The test compares the withheld ID to replay after the
fact. It never supplies that ID to the recovering service.

Two runs of each variant on Codex ACP 2.17.0-gorynych.1 gave the same
source order in all four cases. A user_message_chunk preceded the
successful prompt result, both carrying the same ID.

* With the echo suppressed, the response reached the service. The
  journal and client received the adapter ID without seeing the echo
  at ingress. The test stopped the adapter tree and broke the host link
  on client acknowledgement. This models a missing echo at the service.
  It does not show the adapter persisting a prompt before emitting echo.
  A separate scripted TransitAdapterHost case sent the echo only after
  the client acknowledgement and verified a single input before the answer.
* With the result suppressed, the test observed the echo at ingress,
  verified the client was still waiting, then stopped the adapter tree
  and broke the host link. The client received an explicit uncertain
  insertion error. There was no journal input or live user publication.
  The echo did not authorize success or a second dispatch.

All four fresh resumes showed the original user header and text chunk
once with the original ID. The replacement process saw initialize,
_session/read and session/resume only. No turn end was observed before
shutdown. The test establishes what these transcripts retained. It does
not prove durability at acknowledgement, completion, safe automatic retry,
or correlation of an unknown attempt by matching text.

Use --report-trx to locate the local evidence directory. Compare
adapter-order.txt, accepted.json or uncertain.txt, calls-0.txt and
calls-1.txt with source-1.jsonl and client-1.jsonl.
