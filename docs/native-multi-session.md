# Several native dialogs on one connection (#207)

This experiment checks the [Session Runtime boundary](ideal-architecture.md#tests-for-the-boundary).
One isolated service starts one hosted ACP v2 adapter. The editor can open
several existing dialogs and another client can join any of them. The service
has no mailbox, assignments, peer tooling, session database or journal.
The [process profile](native-process-integration.md#storage-and-reconnection)
still needs a private pipe, host credentials, locks and logs.

## Scope

Add `--native-test-mode read-many` and repeat `--native-test-root ID` for two
to eight distinct roots of the same selected adapter. Use the same selection
on each launcher for the isolated pipe. These are test arguments. They cannot
reconfigure a running service. They grant read access only. The profile
rejects creation, prompts with or without a key, edits and explicit steering.
A viewer cannot cancel upstream work. No input receipt is reserved.

The scope follows [ACP v2 Preview session setup](https://agentclientprotocol.com/protocol/v2/session-setup)
and [session/list](https://agentclientprotocol.com/protocol/v2/session-list).
IDs are opaque, including commas. One request returns one native page. It
keeps only selected roots, preserves an exact workspace filter and passes
the cursor through unchanged. An empty page can have a successor. An empty
string is a cursor. Only null or absence ends the list. An error on a later
page is an error, never a successful end of history.

An editor page can supply the workspace for a subsequent open on the same
host connection. The in-memory hint contains only the ID and absolute path.
A fresh list replaces the corresponding hints. Neither the title nor a
client-supplied path grants access. A bridge can reconnect before listing.
With no prior list, the service looks for all selected workspaces in one
pass on the current upstream connection. It stops at the last selected
ID, the end of the list, a cursor cycle or 256 requests. The first resume
can occupy the adapter, so another tab may be unable to ask for a later
page after that point. Readers share this search and release its lock
before any resume. An error on an optional later page cannot prove that
a missing sibling exists. An already located root keeps its own evidence.
Only the requested root gets a service record. Opening an existing row
creates no synthetic list addition.

## Concurrent reads and reconnection

* The client binds activation to the answer for each root on its RPC.
  Closing or reopening a tab does not release the other subscriptions.
* In `read-many` the host keeps one pending opening per root and one live
  ring for the connection. Pending openings share a total of 65,536 rows
  and 64 MiB. The [pilot](native-streaming.md) streams pages during
  replay, so those totals do not limit its history.
  Reading a page or abandoning an opening frees its share. Overflow rejects
  the offending opening. Each reply seals its own snapshot.
* The selected roots reserve separate addresses. An adapter that
  [announces a child](https://agentclientprotocol.com/protocol/v2/subagents)
  at one of these addresses makes routing ambiguous. The service refuses
  the conflicting replay before its first frame. If the other root was
  already open, the host invalidates both streams before routing further
  packets. A normal child remains visible under its own ID.
* A quiet live reader can cross evictions of unrelated rows. The host tracks
  the last eviction for each root, including its children's updates. Losing
  an unread row in that tree, forgetting the root or replacing the connection
  invalidates the interval. This rule cannot recover an evicted opening,
  validate an input cursor or grant a write. An explicit close needs a
  position inside the ring. A live reader can take a fresh position.
  A timer cannot reuse the evicted position saved at disconnect.
* A surviving host can retake a busy tab only from its own retained opening,
  reply and contiguous updates. Two live terminals with the same ID in
  different roots remain independent. Ending one cannot release the other.
* A fresh list fails explicitly while a selected route is occupied. No
  partial page or invented cursor is returned. An idle tab next to a
  returning background task can use its own workspace from the same
  surviving host if that host still owns both routes. It still needs
  a fresh successful native resume. Missing proof fails the open.
* In the full catalog, a returning background task can finish after the
  service reconnects and before any reader can follow a long history.
  Before retrying, the service checks the surviving host for explicit idle,
  an empty background list, no outstanding requests and no turn on that
  route. This releases only the initial background hold. The reader still
  needs a complete replay. Unknown background state keeps the hold.
* The same idle check applies after losing a live reader mid-turn.
  The original work stays protected until a new full replay can start.
  A stop still requires an observed idle position and a guarded close.
* When requests remain on the host, a lost reader may reopen after
  verified idle only if the host confirms every outstanding request is
  a Codex async form. The private host report includes
  `_meta["gorynych/host"].onlyAsyncForms` alongside the unchanged
  request count. A host without this evidence still requires zero
  requests. The affected session also checks its local forms against
  the same live connection. Blocking questions, tool-bound requests
  and mixed sets keep the hold. Replay never answers a form or
  authorizes shutdown with pending requests.
* Codex ACP per-call `token_usage` samples do not enter the transcript.
  The separate `usage_update` continues to supply context use to the editor.
  The reader also ignores ephemeral `prompt_suggestions_update` events.
* [ACP v2 plans](https://agentclientprotocol.com/rfds/v2/plan-variants)
  keep their own IDs. The reader forwards replacements and removals in
  order on live input, full replay and join. A replacement needs
  `plan.planId` and a type. Items carry an entries array and Markdown
  carries a content string. A future plan variant with an ID can travel
  intact. A removal needs the top-level `planId`. Neither event needs
  a message header or a synthetic content reset. A missing ID, a rewind
  or a missing replay boundary still invalidates the opening.
* An automatic reconnect restores the client view by ID. The bridge keeps
  the second replay marker internal. The original viewer can receive the
  same headers again. Each new reader sees one complete replay per address.

## Reproduction

On Windows, start in the repository root with a Release build. The
[launcher](../research/probes/windows/native_gui.py) creates a disposable
Zed profile and a scripted upstream. Without `--open` it prepares files only.

```powershell
dotnet build tests/Gorynych.Tests -c Release
dotnet test --project tests/Gorynych.Tests -c Release --no-build --filter 'FullyQualifiedName~NativeProcessDiscovery|FullyQualifiedName~NativeDiscoveryTests'
python research/probes/windows/native_gui.py --adapter claude-acp --two-sessions --open
python research/probes/windows/native_gui.py --adapter codex-acp --two-sessions --open
```

For an offline check without the editor, the [two-phase probe](native-mailbox-client.md#reproduction)
runs 31 scripted discovery cases on a service copy without the native
SQLite library. Its eight two-tab restart cases used one adapter process
per case. The four idle pairs resumed both dialogs after the service
restart. The four pairs with active background tasks rejoined the existing
streams. Across all eight cases there were 24 resumes, 16 closes and no
creates, prompts, steering requests or cancellations.

For the editor check, stay in Restricted Mode. Open **Amber report** and **Blue report** in the
threads sidebar. Both have the same question and the same two message IDs.
Only Amber shows `Amber sample 207-A` and only Blue shows `Blue sample 207-B`.
Both composers are locked. The middle page's unselected dialog stays hidden.
Use the command printed by the launcher to restart only this test service,
switch between both dialogs again and close the test editor.

The [recorded pair tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessRecorded.cs)
use the same optional inputs as the [single recordings](native-process-integration.md#existing-recordings-across-the-process-boundary).
They alternate packets from a long export and a separate dialog with a
native child. A direct reader and a bridge open different roots, then each
joins the other stream. The comparison covers the replay order across
addresses within each dialog, the individual patches through each marker
and the resulting state after the marker. Live metadata can be folded for
the second reader. A matching raw packet count is unnecessary.

## Evidence and limits

A Windows Release run used the real service, bridge and host with a scripted
ACP v2 source. The two columns count all updates reaching each reader across
both dialogs. Each pair made two upstream resumes on one adapter process,
with zero creates, prompts or session cancellations.

| Inputs | Bridge | Direct | Result |
| --- | ---: | ---: | --- |
| Long Claude export plus a child tree | 7,275 | 7,275 | Both complete |
| Long Codex export plus a child tree | 24 | 26 | The export lacks four child markers. Its open failed before any frame. Both readers received the separate tree. |
| Same Codex pair with four empty markers supplied in the test | 16,477 | 16,476 | Both complete in this synthetic control |

The control changes the test input only. It cannot establish completeness
of the original export. Reconnecting with two busy roots, one busy and one
idle root, a lost service and a surviving host are separate scripted cases.

In Zed Gorynych 1.33.0-gorynych.2 the managed service with the Claude
fixture and the Native AOT service with the Codex fixture each served three
list pages to the editor. Opening an existing dialog sent no synthetic list
addition. Service replacement on the same host required a second resume
per dialog. The editor received 14 updates in all. Both answers were visible
under the correct titles before and after the replacement. Neither service
directory contained a session database, a journal or receipts.

These first two editor runs used independent cold lookups. Each made four
additional list requests after restart. A separate AOT test caught the
first background task occupying the adapter after page two of its sibling's
search. The staggered test forces that order on both fixtures. The shared
search reads the three pages once before opening either busy tab.

A second pair of Zed runs used the managed Codex fixture and the Native
AOT Claude fixture with the shared search. Each made three list requests
at startup and three after restart. Each adapter saw four resumes, no
creates, prompts or cancellations. The host process stayed the same,
the service process changed and each editor received all 14 updates.
The two answers remained in their own tabs even though both conversations
used the same message IDs and question.

The [ten-minute test](native-process-integration.md#disconnect-and-idle-unload)
ran separately on both fixtures. A managed service without the native
SQLite library closed the unattended tab after 600.56 seconds on both.
Native AOT observed the close after 600.02 seconds for Codex and 600.04
seconds for Claude. In all four runs the active tab kept its original
opening. Rejoining the unloaded tab required exactly one additional
resume and no new input.

These checks cover this isolated read-only ACP v2 profile. The adapter
names in the editor runs select fixtures. They do not measure the latency
of live agents, establish durability or enable the profile by default.
