# Mail after a runtime restart (#207)

This isolated experiment extends the [queue client](native-mailbox-client.md)
to [pilot](native-pilot.md) sessions. The service runs on a private test pipe,
with a scripted ACP adapter and no mailbox. The coordinator opens its own
SQLite queue in a different directory. No setting enables this in a running
installation.

## One authorization for one connection

The fixture supplies the trusted local machine, pipe and permitted sender
and recipient. Both queue addresses contain the machine, adapter namespace
and native session ID. The [client](../tests/Gorynych.Tests/NativeMailboxOpening.cs)
uses a compact JSON array as the opaque participant key in this separate
test database. Only the native root is used as the ACP session ID. Changing
one component changes the participant, even when the displayed text and IDs
match. There is no import of unqualified letters or inference of identity
from a pipe, process, title or replay. The fixture assumes a trusted local
endpoint and one namespace per adapter. It does not authenticate a machine.

The queue connects directly to that endpoint with client requests disabled.
It scopes initialization to the expected adapter and requires a single
matching offer. A new [ACP v2 opening](https://agentclientprotocol.com/protocol/v2/session-setup)
must replay from the beginning, supply the root marker and answer successfully.
A read-only opening can check an existing response. A fresh send additionally
requires an idle state with an empty background list, a writable opening
and an explicit decision for the exact unstarted head and its sequence.
Another input, work, a restriction or a connection change invalidates that
decision. A subsequent idle update cannot restore it. This idle delivery
probe declines to write into trees and bounds its user evidence to 8,192
frames and 8 MiB. A separate [observer for the next turn](native-steering.md#steered-mail)
can follow the root after a completed replay of its children.

A single direct writer checks the permission again under the RPC write
gate, commits the claim, then checks again before writing. There is no
transaction across the queue and the network. A person can still submit
after that last check. The runtime independently verifies the current
subscription and adapter cursor. Only the response to the queue's request
can identify its insertion. See [the evidence rules](native-mailbox-input.md).

| State on reopening the queue | Action |
| --- | --- |
| Unstarted head | A new authorization can permit its first send |
| Started without a saved response | No send. After the writer stops, close as uncertain with one sender notice |
| Saved response and matching addressed replay | Confirm the insertion without sending |
| Saved response and absent or conflicting evidence | Leave pending without sending |
| Already settled | No further send |

The existing claim's random key is a **local attempt ID** here. Pilot input
uses a single ordinary text block, without an
[ACP idempotency key](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle).
Reopening a session grants no rights over an old key. The stdio bridge can
be used by the human observer. The coordinator never reconnects through it.

## Mail to a created tab

A [process test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessPilotMail.cs)
creates a tab through the bridge. The queue opens it on a separate direct
connection and approves an unstarted letter. A service restart invalidates
that approval. If the original host survives, the new queue reader can be
the first client to reopen the new tab. If the host is also replaced, the
reader must wait for the user to select that ID explicitly. Either path
requires fresh approval before submitting the letter.

A person sends a copy of the exact envelope to another tab before the
queue sends its message. Both tabs receive `input-2`. After a second full
restart both are read-only. Only the addressed tab can confirm delivery.
The test checks the saved attempt and the actual adapter calls, including
the absence of a retry or a submission key on the wire.

## Process checks

[Recovery tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessMailboxRecovery.cs)
use both scripted adapters. They compare the actual request trace with the
reopened queue and check the service directory separately.

* Stop the service and host together, or terminate the isolated service
  while retaining its host. The old authorization cannot send. Two fresh
  applicants race for one letter. A single input reaches the adapter.
* After another full replacement, make the first recipient read-only.
  Its replay can confirm that input. A reply to the original sender uses a
  separate authorization. Both sessions issue the same user message ID.
* Change the machine, adapter or root. Reject stale store writes and hold
  the queue while the user is active. Only a fresh opening with a new
  approval sends after the user's cancellation.
* Hold the return from the SQLite claim. Withdraw the permission or have
  the person paste the exact envelope. Neither case sends a queue input.
  A separate fault loses the response write after a real insertion. All
  three leave a started claim with no saved response and no automatic retry.

```powershell
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativeProcessMailbox'
```
