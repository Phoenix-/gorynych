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
For a previously unknown root the service searches the upstream pages on
one connection, checks for cycles and stops after 256 requests. Concurrent
readers of the same root share the first successful resolution. Opening
an existing row creates no synthetic list addition.

## Concurrent reads and reconnection

* The client binds activation to the answer for each root on its RPC.
  Closing or reopening a tab does not release the other subscriptions.
* The host keeps one pending opening per root and one live ring for the
  connection. Pending openings share a total of 65,536 rows and 64 MiB.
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
  validate an input cursor or grant a write.
* A surviving host can retake a busy tab only from its own retained opening,
  reply and contiguous updates. Two live terminals with the same ID in
  different roots remain independent. Ending one cannot release the other.
* A fresh list fails explicitly while a selected route is occupied. No
  partial page or invented cursor is returned. An idle tab next to a
  returning background task can use its own workspace from the same
  surviving host if that host still owns both routes. It still needs
  a fresh successful native resume. Missing proof fails the open.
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

Stay in Restricted Mode. Open **Amber report** and **Blue report** in the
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

In Zed Gorynych 1.33.0-gorynych.2, a managed service using the Claude
fixture served three list pages to the editor. Opening either existing
dialog sent no synthetic list addition. Service replacement on the same
host required four further list requests inside the service and a second
resume per dialog. The editor received 14 updates in all. Both answers
were visible under the correct titles before and after the replacement.
The service directory contained no session database, journal or receipts.

These checks cover this isolated read-only ACP v2 profile. The adapter
names in the editor runs select fixtures. They do not measure the latency
of live agents, establish durability or enable the profile by default.
