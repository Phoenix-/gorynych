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

Next compare isolated real resumes for both long transcripts against
these historical reads. Check repeated opens, changed IDs and service
inputs independently before choosing which aliases need durable storage.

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
