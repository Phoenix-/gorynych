# Observing an isolated delegation in Zed (#207)

This check connects the [pair coordinator](native-peer-tools.md) to two
additional ACP v2 clients in a single disposable Zed workspace. It uses
the ordinary stdio bridges. Each conversation has its own service, adapter
host, private pipe and data directory. Both use the same empty test project.
The coordinator and its SQLite files are outside both services. Only the
original direct clients create sessions and grant the two MCP endpoints.

The first window joins after the parent has submitted the assignment
and before the queue delivers it. The editor must discover one root
in the expected workspace on each server, open both from the beginning
and receive one
[`replay_complete` before each successful resume response](https://agentclientprotocol.com/protocol/v2/session-setup).
Current state must follow the marker and precede the reply.
The coordinator then delivers the assignment. The next input on the
parent is the notification of the child's retained report. The two
editor connections remain observers throughout. If a bridge has already
recorded its exit when the runner checks the openings, the test stops
before releasing the queue, even when both opening markers are present.

After the first window exits, the test stops both services and hosts.
It opens the original IDs in fresh `read` processes without the old MCP
endpoints, then starts a new editor profile. Two direct readers, a test
stdio client and the editor on each side must share one upstream resume.
No input, cancellation or new model turn is expected on either cold open.

## Reproduce on Windows

Use a separate checkout with the Windows Release build and Python 3.10+
on PATH. The first command builds the tests. The next two exercise the bridges
without a GUI or model calls. The last opens two successive windows of Zed Gorynych with
scripted agents.

```powershell
dotnet build tests/Gorynych.Tests -c Release
python -B research/probes/windows/native_peer_editor.py --parent codex-acp
python -B research/probes/windows/native_peer_editor.py --parent claude-acp
python -B research/probes/windows/native_peer_editor.py --parent codex-acp --open
```

1. In the temporary window containing `PAIR-207.txt`, choose **Stay in
   Restricted Mode**. Open the threads sidebar using the bottom-left
   button. Open both threads, one per test server. The scripted agents
   use the same title. Do not send a prompt or create a thread.
2. The runner releases the queued assignment when both connections
   acknowledge the opening. Check the result in both tabs. Wait for the
   runner to request that you close this test window. Focus this window
   before closing it. The runner waits for the actual process exit.
3. Repeat with the second window. Inspect the read-only composer and
   the complete result in each tab, then close that window.

To use real adapters, first set the two explicit bundle paths and
`GORYNYCH_LIVE=1` in the test shell as in the
[live pair instructions](native-peer-tools.md#opt-in-live-check). Add
`--live` to **one** chosen invocation. This creates two real test
conversations and consumes model requests. The launcher limits the live
filter to that single pair. Rechecking an existing run is offline.

```powershell
python -B research/probes/windows/native_peer_editor.py --check $pairDirectory --check-guards
```

Use the directory printed as `Pair evidence`. The two sibling fixtures
hold the adapter evidence. Keep these files private. The runner stores
the test log and TRX under `TestResults/peer-editor-<run>`. The verifier
checks the four openings against their actual sources, including role,
message IDs, text, full patch payloads and repeated tool states. The
expected stream includes an empty header when a new reader first sees
a chunk and drops unsupported tool `capabilities` as the service does.
The verifier compares the received data as recorded. For a live pair,
it also checks the live and replayed MCP calls, assignment, report
and arithmetic. The probe checks the stability of assistant and tool IDs
on these particular adapters. It builds each transcript from scratch
without using IDs to deduplicate across openings. Negative controls
mutate copies in memory. These include a wrong workspace in discovery,
a changed field inside a text block, a misplaced replay marker, a
request for permission routing and an extra prompt with a valid reply.

## Windows observation on 2026-12-29

Zed Gorynych 1.33.0+dev.40 (`72e664259a6b`) opened a live pair with Codex
ACP `2.17.0-gorynych.1` as parent and Claude ACP `0.119.2-gorynych.2`
(Haiku) as child. Both editor profiles stayed in Restricted Mode.
The parent submitted 20 + 15. The first tab showed `accepted` while the
assignment was still queued. After both tabs opened, the child read and
completed the assignment with the summary `35` at revision 2. The
parent's `read_report` returned the full 13-byte answer including the
challenge token and suffix `-35`. Its final message matched the child's
answer. There were four upstream prompts including the child's
preparation turn.

| Editor stream | Before the marker | New messages | Messages on a fresh opening | Upstream resumes on that opening | Further prompts |
| --- | ---: | ---: | ---: | ---: | ---: |
| Codex | 3 | 3 | 6 | 1 | 0 |
| Claude | 2 | 2 | 4 | 1 | 0 |

All ten messages retained their roles, IDs, order and text. Both calls
to each private MCP server survived with their original results. Each
fresh tab showed the read-only lock. A sessions-changed notification
caused an extra list request on the Claude connection. It did not cause
a second resume. Each of the four private pipes had one service start.

Two differences were visible.

* Claude sent the 1,095-character assignment in one `user_message` on
  the live stream and as an empty header followed by one text chunk on
  replay. The live screenshot highlighted the bracketed first line. The
  screenshot taken just after reopening showed plain text. Neither input
  had formatting metadata. The captures do not establish how long the
  visual difference lasted.
* The Codex adapter emitted two Guardian Review cards live and none in
  the cold source. The editor reflected each source. A count of all tool
  cards across visits would conflate these reviews with the four peer calls.

The editor also passed this sequence with scripted agents using identical
titles. Automated bridge checks cover both assignment directions. Only
the Codex-to-Claude direction used live models with Zed.

## Limits

* An unkeyed prompt can be valid on an ordinary bridge joined to a new
  stream. The probe limits its editor command to initialization, discovery
  and a single opening of the selected root, and opts out of permission
  requests. Unexpected input terminates that observer and fails the check.
  This guard is local to the test. The two cold services additionally
  enforce their own read-only policy.
* The direct clients and queue drive the inputs. This test cannot prove
  keyboard entry, Steer, or authority to resume a delegation after host
  replacement. The [pilot tab check](native-gui-integration.md#pilot-tabs)
  covers interactive input separately.
* A surviving bridge may start its service again after shutdown. The
  runner waits for its observers to disconnect first, checks the private
  pipe after shutdown and requires one service start per pipe in the log.
  It never shuts down a service by machine-wide process name.
