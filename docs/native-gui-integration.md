# Native sessions in Zed Gorynych (#207)

This is the GUI check for the [isolated process experiment](native-process-integration.md).
The editor uses ACP v2 over the stdio bridge. A separate service owns a private
pipe and data directory. Its adapter host owns the upstream connection.
No editor patch, service setting, account change or conversion of a native
transcript is required.

For an isolated delegation across two agents in the same workspace,
see [observing the pair in Zed](native-peer-editor.md).

## Reproduce the scripted case on Windows

Build the service and the scripted agent together. With Zed Gorynych installed
in its normal per-user location, run these commands from the repository root.

```powershell
dotnet build tests/Gorynych.Tests -c Release
python research/probes/windows/native_gui.py --adapter claude-acp --open
python research/probes/windows/native_gui.py --adapter codex-acp --viewer --open
python research/probes/windows/native_gui.py --adapter codex-acp --two-sessions --open
python research/probes/windows/native_gui.py --adapter claude-acp --pilot --open
python research/probes/windows/native_gui.py --adapter codex-acp --pilot empty --open
```

Without `--open` the [probe](../research/probes/windows/native_gui.py) only
prepares the temporary files. Each run creates a new editor profile, workspace,
pipe and catalog. `ZED_STATELESS=1` keeps the dedicated process separate from a
running editor. The test server always runs the scripted executable, including
when its adapter name is `codex-acp`. It never runs a model or a shell command.
The fixture retains its local inputs and outputs for inspection. Use sample
text only.

For `--two-sessions`, follow the [two-tab restart check](native-multi-session.md#reproduction).
For `--pilot`, use the [pilot procedure](#pilot-tabs). To try creating both
tabs from scratch, follow the [empty selection check](#starting-with-no-selected-dialogs).
The other profiles use a single dialog.

1. Choose **Stay in Restricted Mode**. If the threads sidebar is hidden,
   open it with the lower-left button. Select **same question**. The two
   previous messages should appear once.
2. With `--viewer`, check the lock and the explanation in place of the
   composer. With a writable profile, send one sample line. Wait for
   **Review sample report?** and choose **Reject once**.
3. Check that the tool shows a failure, a separate terminal shows `start`,
   and the background count is two even after the answer. About five seconds
   later, check for `finish` and the end of both tasks.
4. Close the test editor. The launcher requests shutdown on the generated
   pipe and prints the retained fixture directory. `calls.jsonl` lists the
   adapter requests. `decision.json` contains the answer it received.

To check both restarts in one run, add `--background-seconds 40` to the
writable command. Run the exact restart command printed by the launcher
from a second PowerShell window while the question is open. Leave the card
unanswered until the new service takes the host back. Choose **Reject once**
and repeat the same restart command while the terminal shows `start`.
Use only the printed test pipe. The fixture times out after 60 seconds
of waiting for background release.

The [process tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessWork.cs)
use the same scripted agent without a GUI. Its [restart tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessRetake.cs)
cover both graceful and abrupt service loss. Only the scripted agent runs
in the abrupt-stop checks.

## Quick bridge check

After the Release build, run the [standalone check](../research/probes/windows/native_pilot.py)
from the repository root. It needs Python and the test executables. It
runs without Zed, a model or the installed service.

```powershell
python research/probes/windows/native_pilot.py
python research/probes/windows/native_pilot.py --empty
```

By default it runs both adapter names against the scripted agent.
Use `--adapter codex-acp` or `--adapter claude-acp` to run just one.
Each run creates a new editor profile and starts its generated stdio
command. The client uses ACP v2 to perform the four-tab exercise below
or the two-tab exercise with `--empty`. It verifies the selection, message
IDs and text, a new service PID on the same adapter process, and the
destination of each resume, prompt and close. Each created tab rejects a
keyed request after restart. Only plain text submissions reach the adapter.
A failed check exits with an error. The printed directory holds the fixture
and the call log. Use the manual procedure for editor rendering, focus and
keyboard input.

## Steering an active tab

In a disposable profile run the [native steering check](native-steering.md#editor-check).
The adapter holds Amber's first turn open until the user steers a
second line. The automatic variant exercises the profile command and
checks the recorded adapter input. The window variant also checks the
editor's queue, Steer button and rendering.

## Pilot tabs

Use `--pilot` with either adapter name. The fixture supplies the
[selection](native-pilot.md#access) to the bridge. It includes the IDs
of two writable dialogs and one viewer.

1. Locate the test window by the printed workspace path and
   `PILOT-207.txt`. A person handles any trust prompt. Prefer **Stay in
   Restricted Mode**. Open the threads sidebar at the lower left. Check
   for **Amber**, **Blue** and **Locked**. **Outside** must be absent.
2. Open all three. Each shows the same question. The answer names
   the dialog. Only Amber and Blue should allow typing. Check for the
   lock and the viewing-only explanation in Locked.
3. Send the same short line in Amber and Blue. Look for `Amber reply 2`
   and `Blue reply 2` in the respective tabs. Use the thread panel's
   **+** and select **Gorynych Test 207**. Send one line in the new
   dialog and expect `New sample 5 reply 1`.
4. Leave an unsent second line in that tab and switch to Locked. Keep
   all four open. Run only the restart command printed by the launcher.
   Check the viewer restriction and each tab's history. Back in the new
   dialog, the draft should still be unsent. Send it once and check for
   `New sample 5 reply 2`.
5. Quit the test window and wait for the launcher to report shutdown.
   [Check its fixture](#verify-a-completed-pilot) in mixed mode.

## Starting with no selected dialogs

Run the launcher with `--pilot empty --open`. The scripted adapter still
has four existing conversations. The initial selection grants access to
none of them.

1. Identify the test workspace as above. Open the threads sidebar and
   check that no existing dialog is listed. If the panel opens with Zed's
   own agent, use **+** in its header and select **Gorynych Test 207**.
2. Create two dialogs with that test server. Submit one sample line in
   each. Try non-ASCII input in the first. Look for `New sample 5 reply 1`
   and `New sample 6 reply 1` in the corresponding tabs.
3. Restart the test service using its printed command while both tabs
   remain open. Only those two dialogs should return. Send the same
   second line in both. The message IDs will also match. Each tab
   should show only its own `reply 2`.
4. Quit the test window and [check the fixture](#verify-a-completed-pilot)
   with `--empty`.

## Verify a completed pilot

Use the directory printed for the run. Pick the command matching its layout.

```powershell
python research/probes/windows/native_pilot.py --check "<mixed fixture directory>"
python research/probes/windows/native_pilot.py --empty --check "<empty fixture directory>"
```

The [offline checker](../research/probes/windows/native_pilot_check.py)
reads the scripted catalog, adapter calls, stored messages and service
logs. It starts no service or editor. It requires two service processes
on one test pipe, one ACP v2 adapter process, the expected openings, exactly
four plain prompts and no cancellation. It compares every stored input
and reply with its expected address, message ID, text and position.
Extra requests to list sessions are allowed. The editor can disconnect
without explicitly closing the tabs. The [quick bridge check](#quick-bridge-check)
also runs this check after each automated scenario.

A passing fixture establishes the adapter and service observations. Check
the actual editor separately for rendering, input focus, unsent drafts
and duplicate rows. The checker has no access to the editor's screen.

## Interactive pilot observations

Windows, Zed Gorynych 1.33.0-gorynych.2, service sources at `4e99e20e`.
Two disposable editor profiles used the real stdio bridge and scripted
ACP adapters. No model was called. The operator handled workspace trust.
These results do not establish restricted-mode behavior.

| Profile | Before service restart | After service restart |
| --- | --- | --- |
| Managed Release, Codex fixture | Two writers, one viewer and one creation. The fourth original row stayed hidden. | All four open dialogs returned. The viewer retained the lock and the created tab retained its unsent draft. One click sent it once. |
| Native AOT, Claude fixture | No old threads. Two new dialogs, including a Cyrillic line entered from the keyboard. | Both histories returned. Identical second inputs received `input-2` on different roots. Each reply stayed in its own tab. |

The editor sent eight prompts in total. The response preceded the
user-message echo four times and followed it four times. Each input
appeared once in its dialog. On the six returning tabs, all 16 historical
messages matched the scripted source by address, role, ID, text and
order. The bridge kept the reconnect replay markers internal. Captured
history regions matched across restart, including the read-only notice
and the unsent text in their respective tabs. In this build Zed used
the first line as the provisional title of a new tab. The scripted agent
returned its own title in `session/list` and sent no live title update.
Compare session IDs when matching the two.

## Editor observations

These earlier single-dialog checks used Zed Gorynych 1.33.0-gorynych.2 on a separate
Windows desktop. Each observation paired the rendered window with JSON-RPC
traffic at the editor boundary and the corresponding source. A second ACP v2
client issued the scripted input on the same conversation with requests
disabled, leaving only Zed eligible to answer. The GUI checks cover actual
permission clicks and rendering. Typing in the composer remains a manual step.

| Source | What reached Zed | Check after service restart |
| --- | --- | --- |
| Installed Claude ACP 0.119.2-gorynych.2 | Four messages, 23 update frames across both deliveries | Both views matched the source by role, ID, order and full text. The two window captures matched byte for byte. |
| Installed Codex ACP 2.17.0-gorynych.1 | Four messages, 27 update frames across both deliveries | The same checks passed, including the lock on the composer. |
| Scripted agent, completed work | One question, a rejected tool, a background tool and its terminal | All eleven history rows matched the live delivery and the subsequent replay. The completed window captures matched byte for byte. |
| Scripted agent, question pending | One question across the original and returning connections | The card stayed visible and the agent received one explicit rejection under its original RPC ID. |
| Scripted agent, second restart in the same window | Two background entries after the foreground answer | The terminal kept `start` and received `finish` once. The badge cleared only with the final empty list. |

We repeated the two installed-adapter checks with managed Release and
win-x64 Native AOT service builds. Each run opened an existing test
conversation in `read` mode. Zed sent a single resume from the start
and no prompt requests. The bridge resumed internally on the replacement
service and exposed one root `replay_complete` to Zed. Both deliveries
contained exactly one header per original message. Each message appeared
once in the rendered transcript. The read-only explanation remained in
place of the composer. For each adapter and build, the before and after
window captures matched byte for byte.

After shutdown the isolated service directories contained no transcript
journal or prompt receipt, and the checked IDs and message text were absent
in UTF-8 and UTF-16LE. The fixture and test captures are outside those
directories.

The managed Release and win-x64 Native AOT builds each passed the
two-restart test in a single window. In each run the same host and
scripted adapter survived three service processes. Both clients received
the same eleven source events plus two replayed prefixes of four and eight
events respectively. All 23 deliveries matched in order and content.
The adapter saw one resume, one prompt and one decision per run.

The `read` profile never offers a permission card to the viewer. The
adapter receives a cancelled outcome. A writable profile also respects a
read-only response to creation or resume and subsequent root
`session_info_update` changes. Joining clients receive the current reason.
Only an explicit `full` from the source can lift an upstream restriction.
It cannot turn a viewer into a writer or recover a creation grant.

The [scripted permission checks](../tests/Gorynych.Tests/ClientV2FaceTests.NativePermission.cs)
also change access while a write is between processes and while a user
considers an open card. The host checks for an intervening restriction on
its own stream before dispatch. A subsequent unlock allows a fresh request.
It does not validate the answer to an older question. Closing a session
still follows the ACP lifecycle.

The profile omits the service archive capability. Zed can still display its
own local archive control. The experiment did not exercise archiving.

## Closing a viewer

A viewer has no turn to cancel. This includes a `read` client and a reader
returning to `new` or `new-keys` after the last original reader left.
The [pilot](native-pilot.md#closing-a-tab) checks access per tab. Its
published writers can accept a new reader even while work continues.
An adapter's temporary restriction on new prompts alone does not remove
the existing writer's ability to cancel its turn.

Before the fix, two viewers each sent `session/cancel` and closed their
tabs. Each scripted adapter received four cancellations, including the
implicit ones at close. The same test now records zero cancellations
and a single `session/close` to release the idle session. The writable
control retains its cancellation behavior.

A successful [ACP v2 close](https://agentclientprotocol.com/protocol/v2/session-setup)
would stop outstanding work. While a viewer observes foreground work,
an unanswered turn or listed background work, the service refuses the
close and keeps the reader attached. After the work ends, closing the
last viewer uses the position of its verified idle snapshot.

On the private service-to-host link the follow pages must explicitly
advertise `guardViewerClose`. The close carries the existing cursor under
`_meta.gorynych/nativeRead`. The projection removes the private field and
checks the cursor at the upstream write gate. A gap or a later row for
the root or its children blocks the close. A confirmed refusal before
dispatch keeps the route and reader active. A failed or lost upstream
response still follows the normal ambiguous-close path. The check covers
updates received by this host up to write admission. It cannot cover work
that the adapter has not reported yet.

The [tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativePermission.cs)
hold the change notification while the host observes new work during close.
They also cover a missing or malformed capability, returning to a created
session and retrying close after the source reports idle.

## First action on a new subscription

In the GUI profile a prompt can arrive as soon as the peer reads the
complete `session/new` or `session/resume` reply. At that instant the
service can still be finishing the write or attaching the reader. A
premature rejection previously happened even with the two processes on
the same machine. Checking only at handler execution could also admit an
earlier request whose handler ran late.

On this profile the [connection](../src/Gorynych.Service/ClientConnection.cs)
tracks the last inbound position just before it writes the result line
delimiter. A request already read by that point cannot use this opening.
A later first prompt or close waits for the successful write **and** the
activation of that opening. The wait is cancellable and precedes session
locks. A session cancellation received during that wait keeps its position
relative to the prompt. The position is local to this RPC connection and
carries no claim that the peer actually received the result.

The [ordering tests](../tests/Gorynych.Tests/JsonRpcTests.cs) pause the body
and delimiter separately and exercise a failed write. The
[activation tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeActivation.cs)
delay handlers on either side of the response, including keyed input,
withdrawal, session cancellation and close.

## What survives a restart

Follow the [ACP v2 prompt lifecycle](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle)
and the [tool call protocol](https://agentclientprotocol.com/protocol/v2/tool-calls).
A permission RPC can arrive while the root still reports `running`. The bridge
keeps the adapter's question and waits for an explicit decision. Only the
agent's state updates change foreground state. An idle foreground can still
list a running terminal and tool. An explicit empty list clears that hold.

The [active reader](../src/Gorynych.Service/SessionFeed.NativeFollow.cs)
continues to pull while a question, a foreground turn or known background
work remains. Disconnecting the last viewer cannot answer the question.
A following reader gets the prior events and current state. Only a client
attached on the correct route can answer. A returning bridge reuses the
displayed question only when the request key and the full parameters agree.

When the service restarts, the host may need an answer before the adapter
can process any further calls. A second upstream resume could block behind
that question. In the isolated existing-root experiment the service can
use the original opening on the surviving host under these conditions.

* The host has the same upstream connection, the accepted start marker,
  the original reply boundary and all the intervening native updates.
  The original follow reader finished paging its opening. The host can
  keep one open response of at most 512 KiB in memory. All history rows
  still share the normal ring's budget.
* For an active unkeyed turn in `continue`, the host verifies its pending
  attempt, turn number, input position and prior disconnected owner.
  An already idle root with work needs the background hold reported to
  the new connection. That signal alone cannot fill in any content.
* The reader validates the original replay at the exact position of the
  open reply and then reads the live changes up to a fixed boundary.
  Only then does it send the joining reader's snapshot. A numbered end on
  the adopted link releases the corresponding foreground turn. Individual
  terminal outputs, exit status, tool status and background state still
  come from the upstream stream.

A missing boundary, incomplete page, new opening, unavailable original
response or gap fails the retake. A fresh client receives an error before
history output when the opening cannot be established. The bridge counts
only restored sessions. The experiment adds no automatic input retry.
It leaves the owner of existing receipt keys unchanged. The single-creation
profiles have no original native resume to use here. For a published
[pilot tab](native-pilot.md#reconnecting-during-an-approval), the same
host can instead attest to the creation response and its covered interval.
These checks do not establish durability after the adapter itself exits.
