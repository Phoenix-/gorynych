# Developing the AHP face

Engineering handoff, 24 December 2026. Baseline [e2d0a02](https://github.com/Phoenix-/gorynych/commit/e2d0a024065834d6dde6e311a8c02b997a2d0c87).
Use [external clients](external-clients.md#vs-codes-agents-window) to connect,
[the face specification](ahp-face.md) for individual methods and
[session events](session-events.md) for proposed changes to the conductor.

## What we want a user to be able to do

Start a task in Zed, follow a grandchild in VS Code, approve its tool from
either window and return to the same conversation after a disconnect. The
agent should run once. Both windows should agree on which session is working,
which question is open and what survived a restart. They may group the same
conversation into different visible turns.

That is why the service hosts AHP itself. The gateway trial could prompt our
agents but only listed sessions it had created. A generic ACP client can list
sessions but would need to understand our parent links to present the tree.
The built-in host translates them into standard AHP chat origins. We keep
one catalog, one request owner and one path to each agent.

## Follow one session through the code

```text
VS Code windows -- AHP 1.0.0 / WebSocket --> AhpEndpoint
                                               |
                                     AhpFace + ChatModel
                                               |
                                     one in-process ACP v1 client
                                               |
Zed ---------------- ACP v1 or v2 --------> Conductor
                                               |
                                     adapter host / ACP agent
                                               |
                                         native session
```

The bottom half can change independently of the client protocol. In
particular, enabling ACP v2 for an upstream adapter or a Zed connection
does not upgrade the face's internal connection. Microsoft's
[host protocol](https://github.com/microsoft/agent-host-protocol/releases)
and the [two NuGet references](../src/Gorynych.Service/Gorynych.Service.csproj)
have separate release cycles. We negotiate only 1.0.0. Check the actual
client's offered versions before proposing a pin change. A newer SDK alone
does not establish interoperability.

Start in [the AHP directory](../src/Gorynych.Service/Ahp). The following
walkthrough doubles as a guide to where a fix belongs.

1. **Connect.** [Program](../src/Gorynych.Service/Program.cs) starts the
   optional listener. [AhpEndpoint](../src/Gorynych.Service/Ahp/AhpEndpoint.cs)
   owns the WebSocket boundary. Check the pipe, listening port, path, origin
   and token before debugging negotiation. An HTTP rejection precedes AHP.
   A protocol version mismatch reaches `initialize` and returns `-32005`.
2. **List.** [AhpFace](../src/Gorynych.Service/Ahp/AhpFace.cs) manages clients,
   subscriptions, catalog, dispatch and replay. Initialization can finish
   before the first list. Watch `root/sessionAdded` as well as `listSessions`.
   [AhpNames](../src/Gorynych.Service/Ahp/AhpNames.cs) handles URI conversion.
   An AHP-created root retains the client's chosen URI through the conductor
   overlay. Deriving it again from the native ID can break saved links.
3. **Open.** Subscribing loads the relevant session through the internal
   connection. [ChatModel](../src/Gorynych.Service/Ahp/ChatModel.cs) consumes
   ACP updates in stream order. During load it builds state with `Emit` unset.
   Flush buffered input before returning the snapshot. Live updates produce
   actions and update local state through the pinned reducers. Mutating a
   field only in the snapshot leaves connected clients behind.
4. **Act.** [AhpFace.Work](../src/Gorynych.Service/Ahp/AhpFace.Work.cs)
   handles prompts, queues, steering and questions. Preserve per-session
   send order across asynchronous operations. A cancel overtaking a model
   change and its prompt can leave a supposedly cancelled prompt running.
   [AhpConfig](../src/Gorynych.Service/Ahp/AhpConfig.cs) maps configuration.
   [AhpFace.State](../src/Gorynych.Service/Ahp/AhpFace.State.cs) saves model
   and schema knowledge so a new draft has choices before an agent replies.
   Treat the agent's confirmed values as authoritative.
5. **Leave and return.** The face can retain a loaded session across a short
   disconnect. Its two-minute idle close excludes running work and pending
   questions. A service restart discards the AHP action log and unsent local
   queue. The model cache in `ahp-face.json` cannot recover either.
   See [connection semantics](ahp-face.md#connection).

### Which state owns the answer?

| Question | Authority | Common mistake |
| --- | --- | --- |
| Which sessions exist, who is the parent, is this chat writable? | Conductor list and load, native state plus overlay | Copy the root's interactivity to all descendants |
| Has the agent accepted this input? | Conductor and adapter delivery evidence | Infer acceptance from a local card or equal text |
| Which tool is awaiting a decision? | Pending conductor request, projected as AHP input state | Forward a second answer from a stale window |
| Which actions did this client miss? | Face replay window and subscriptions | Use a journal position as `serverSeq` |
| What conversation can be reconstructed? | Conductor replay of retained history | Read a shadow file or assume a trimmed prefix was empty |
| How does VS Code render a completed tool? | Client renderer applied to reduced state | Treat a hidden card as lost agent output |

## Three cases worth tracing before changing the mapping

### A grandchild asks for permission

Given A → B → C, the catalog lists A. Its session contains three chats.
The face adds a synthetic subagent card in A for B and in B for C.
C's tool origin points to **B's chat and B's card**. The parent relation
comes from `gorynych/parentSessionId`. A card ID is a presentation link,
never evidence that a harness executed a particular spawn tool. A prompt,
cancel or approval in C targets C's session. Check C's own read-only flag.
In 1.0 the displayed provider and options can still belong to A.

With C also attached in Zed, the conductor gives Zed and the internal ACP
client separate copies of the same question. Two VS Code windows share
one of those copies. Answer in Zed and watch the withdrawal clear the
confirmation and `inputNeeded` in both windows. Reverse the winner, then
try a late join and a simultaneous decline. Only one answer reaches the
agent. Distinguish an explicit cancel response from loss of one transport.
See [shared requests](ahp-face.md#step-3-one-approval-for-both-faces) and
[ConductorTests](../tests/Gorynych.Tests/ConductorTests.cs)
(`SharedQuestion_FirstResponseWithdrawsOtherCopy`).

### A steer splits the display while the agent keeps running

Take an open prompt P and a pending steering message Q. These labels denote
identities, not message text. For an accepted live steer the expected trace is:

| Observation | AHP view | Execution |
| --- | --- | --- |
| P starts | One open turn | P owns the running prompt |
| Q submitted while steering is supported | Pending steering entry, protected from queue drain | `_session/steering` targets P with `promptRequired` idle behavior |
| Q accepted during P | Remove Q, complete the previous segment, start a segment with `queuedMessageId` Q | P still owns the execution |
| P ends | Close the current segment with the corresponding outcome | No second prompt for Q |

A steer can have its own request ID and still inherit P as execution owner.
The same distinction matters when held mail arrives during a prompt. Losing
P leaves the last segment spinning. Reusing P as every visible ID collapses
distinct inputs. Test two identical texts with different IDs. Also test a
tool spanning the split. The AHP reducer cancels open tools on turn completion.
That local transition must never send a cancellation to the agent.

Follow `SendSteer`, `SteerAnswered`, `SteerRefused` and `SteerUncertain`.
A definite refusal can leave Q queued for the next turn. Unknown delivery
removes the pending entry and surfaces uncertainty without automatic retry.
A result for Q must leave its replacement alone. See the
[steering cases](../tests/Gorynych.Tests/AhpFaceTests.Steering.cs) and
[adapter semantics](steering.md).

### A disconnect, a restart and an older page

* **Same service, same client ID.** Reconnect after `lastSeenServerSeq`.
  The face replays retained actions for the subscriptions or supplies
  snapshots if coverage is insufficient. Root notifications have separate
  retention. Check missing channels after deletion.
* **New service process.** An unknown client gets `NotFound` on reconnect.
  Initialize and subscribe again. Compare visible inputs, response parts,
  outcomes and open requests after load. Timestamps and action sequence
  numbers need not match. Never resubmit the original prompt to rebuild UI.
* **Older conversation.** Today `fetchTurns` returns an empty result and
  the face supplies no `turnsNextCursor`. Backward paging is a separate
  [history proposal](session-events.md#scrollback-and-search). It needs
  stable route and history identity, byte bounds and an explicit distinction
  between more available history and a gap. Browsing must leave delivery
  and live replay cursors untouched.

## Working alongside the core migration

Read [#207](https://github.com/Phoenix-/gorynych/issues/207) in two layers.
[Session events](session-events.md) describes the target. The
[diagnostic decision](journal-replay.md#decision-record-for-207) records
the rollout boundary. The reader can handle mixed records. At this baseline
the authoritative writer still produces v1 JSONL. Opt-in shadow writing
is for offline comparison. The [writer switch](https://github.com/Phoenix-/gorynych/pull/233)
is a separate decision. Journal versions, ACP versions and AHP versions are
independent.

The goal is to classify a fact once at ingress and use the same meaning on
append, replay and recovery. Today's face already recognizes steered input,
standalone starts for unread redelivery and prompt end marks. The target
[projection](session-events.md#ahp-is-a-projection-with-its-own-turn-boundaries)
adds explicit execution and insertion identity through existing ACP updates.
Do not assume every adapter or historical row already carries those facts.

For example, two letters accepted in one insertion require individual
identities for sender links and a single combined display input on the
internal v1 path. Rendering both representations duplicates the mail.
Hidden service instructions stay hidden. A late link update changes the
existing message. A late acceptance must not reopen an ended execution.
For background work, consult [continuation semantics](continuation-semantics.md)
before inferring task completion from an idle chat. A later wake can begin
more work. An AHP automation run is a different concept.

When the face lacks information, write down the smallest failing trace.
Compare the internal ACP stream with a second observer. If both lack
a fact, agree on its meaning with the conductor maintainer, including
legacy fallback and replay. Use standard ACP fields where possible and
document any extension in [service protocol](service-protocol.md).
Keep AHP-specific grouping, reducer behavior and VS Code compatibility in
the face. Adapters should never need to know which window is watching.

## Suggested first contribution

Start with a regression test for a steer while a tool is open. It exercises
the migration boundary without depending on the writer switch. Capture
the ordered inputs and end mark, compare live state with a fresh load, then
reconnect a second AHP client. Assert one execution, one visible insertion,
no extra cancellation and no open turn after the end mark. If the legacy
stream cannot preserve an ID, document the missing evidence in the test
case before proposing a new field.

Other independent candidates, subject to user need:

- Map a structured ACP diff to AHP `fileEdit`. Compare approved and
  unapproved calls live and after reload. VS Code can hide a completed
  approved text-only card. Preserve a text fallback and keep
  [resource handling](../src/Gorynych.Service/Ahp/AhpFace.Files.cs) read-only
  for file contents.
- Check whether `multipleChats` is still required for navigation in the
  target VS Code build. Verify the root, child and grandchild before
  dropping a capability.
- Coordinate real spawn edges, mixed providers and history paging with
  the core maintainer. Keep synthetic edges when the real link is unknown.
  Treat a protocol upgrade as a separate review with negotiation, reducer
  and Native AOT checks.

A working shell, changesets, automations and arbitrary file writes are
outside the current scope. See [limits](ahp-face.md#not-in-the-face).

## Verify a change

From the repository root, with `GORYNYCH_LIVE` unset, run the contract suite
as described in [development](development.md).

```powershell
dotnet test --project tests/Gorynych.Tests
```

Use [ChatModel tests](../tests/Gorynych.Tests/AhpChatModelTests.cs) for
stream-to-state cases and [AhpFaceTests](../tests/Gorynych.Tests/AhpFaceTests.cs)
for a WebSocket client against the conductor. The partial test files cover
[tree](../tests/Gorynych.Tests/AhpFaceTests.Tree.cs),
[work](../tests/Gorynych.Tests/AhpFaceTests.Work.cs),
[models](../tests/Gorynych.Tests/AhpFaceTests.Models.cs) and
[lifetime](../tests/Gorynych.Tests/AhpFaceTests.Lifetime.cs).
For changes touching replay, cut the trace after each meaningful event,
load that prefix and continue live. Include a split input, duplicate start,
cancel with late output and an end mark after a newer prompt.

For a real UI check use a fresh service data folder, unique pipe, unused
loopback port and isolated VS Code profile. For example, with the built
service on PATH, run the first command in its own terminal and use the same
pipe in the second. Choose unused names for each run.

```powershell
Gorynych.Service serve --pipe ahp-dev-01 --data "$env:TEMP\ahp-dev-01" --ahp 18767
Gorynych.Service ahp address --pipe ahp-dev-01
code --user-data-dir "$env:TEMP\ahp-code-01"
```

Follow [setup](external-clients.md#vs-codes-agents-window) in that profile.
Isolation separates service state and editor settings. Native agents still
use the user's environment and real prompts can incur charges. Use a
disposable workspace and a mode that actually asks for approval.

Record the service commit, adapter, client build, negotiated version,
scenario and what each window showed. Check the same chat after reopening.
For a rendering defect compare the reduced snapshot with the visible card.
Keep tokens, personal paths and raw conversations out of the report.
The [December checks](ahp-face.md#mvp) are historical evidence for those
builds. They do not verify a new client or a new core revision.
