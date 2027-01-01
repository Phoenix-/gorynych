# One delegation through the peers tools (#207)

This is a test of the [independent coordination client](native-delegation-client.md).
Two new sessions each have a separate service, host and adapter. The
coordinator runs in the test client with a SQLite mailbox and report store
in its own directory. The two services run in the isolated `new` profile
with built-in peers and channels disabled. The interactive pilot keeps its
existing admission rules. The [daily pilot TODO](native-pilot-todo.md)
tracks extending this test to two existing interactive sessions.

## Boundaries

The creator supplies one [ACP v2 stdio server](https://agentclientprotocol.com/protocol/v2/session-setup)
in each `session/new`. Each runs the existing `Gorynych.Service peers`
command using [MCP tools](https://modelcontextprotocol.io/specification/2026-07-28/server/tools)
over [stdio](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports).
Its private pipe terminates at the [coordinator](../tests/Gorynych.Tests/NativePeerCoordinator.cs).
The stock server still advertises its usual tools. The coordinator accepts
only discovery, one directed send, child assignment queries and completion,
and the parent's report read. Unsupported operations have no route to a
regular service.

* The creator requests carry different random tokens. Discovery can run
  during creation. Both original connections must receive a successful
  creation answer before the test supervisor can authorize a pair and
  one exact task. Each creator connection is dedicated to its session.
* The parent uses `send_message` with the child's exact session ID. The
  coordinator checks the approved body, both creator connections and the
  request ID. The same receipt can be read again after a lost response.
  A second invocation with another request ID cannot start another task.
* The supervisor explicitly releases each queue head on a new direct ACP
  subscription. The [opening](../tests/Gorynych.Tests/NativeMailboxOpening.cs)
  requires full replay, current idle state with empty background, and a
  successful answer. A command list between the marker and answer is part
  of the opening snapshot. It carries no authority. A later change still
  withdraws the grant. The sender checks both creators again at the write
  boundary after committing the claim.
* The child can read its task after the coordinator observes the exact user
  input and the correlated native ID. The child calls `read_assignment`
  and `update_assignment`. The latter records an explicit completion against
  the original generation and revision. Its operation ID permits an exact
  retry. Task completion alone does not publish a report.
* [Turn capture](../tests/Gorynych.Tests/NativePeerTurn.cs) takes the live
  interval of the child's dedicated creator subscription. The interval must
  have one matching user input, visible assistant text and a successful
  terminal with empty background. It excludes other users, nested sessions,
  interrupted turns and ambiguous edits. It preserves text across chunks
  and separates distinct assistant messages with a newline. The limits
  are 8,192 updates and 16 KiB of UTF-8 output.
* The coordinator publishes that result through the existing reservation
  and notification path. The parent receives a short notice referencing
  the original task. Its `read_report` is scoped to the retained result
  for this exact attempt. After both hosts stop, two read-only clients
  reopen each root from the start. They compare user IDs, input contents
  and the result against the live exchange. The openings supply no MCP
  servers. No lease is restored or prompt retried.

This probe has one trusted supervisor and an explicitly enrolled local
pair. The test owns the bindings for the lifetime of those two direct
connections. It does not discover relationships from ordinary user tabs,
expose a daemon, start another session on demand or restore tool
permission from a retained message. A separate [conversation test](native-steering.md#steered-mail)
admits one steered letter and one linked reply. Existing coordinator
[interruption tests](native-delegation-client.md#exiting-inside-the-coordinator)
cover storage recovery separately.

## Reproduction

Build the Windows Release tests in the isolated checkout. The default
cases use scripted agents and the stock peers executable.

```powershell
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativeProcessPeers|FullyQualifiedName~NativePeerTurnTests'
python -B research/probes/windows/native_isolation.py
```

The scripted adapter accepts a pinned test executable and the exact
`peers` argument layout. Its early call during creation must fail. The
positive cases run with either adapter as parent. The two fault cases
start the child's assignment lookup and the parent's report lookup before
the corresponding ACP insertion response. At each barrier the store must
still show an unconfirmed attempt and the requested read must not have
succeeded. The test also drops the first tool responses after the two
durable writes. The peers processes retry using the original request and
operation IDs. An explicit replay of the completion returns the same
revision. A new task request, a different body, another target, a stale
revision or generation and reuse of the operation with a new summary fail.

The creator loss cases keep an independent subscriber connected. A new
client successfully opens the same root after the original creator leaves.
The old tool authorization stays invalid even if the disconnect occurred
inside the claim commit. The tests count adapter requests to detect any
unsolicited send. The command catalog cases deliver a late change to an
idle subscriber and require fresh approval on a new opening.

The [editor bridge checks](native-peer-editor.md) also join both sides
from stdio clients before delivery. They can run with two disposable Zed
windows or with the same editor commands driven by a test client.

### Opt-in live check

This creates two real test conversations. Use a fresh private workspace
and pass absolute paths to the compatible v2 adapter entry points in
`GORYNYCH_CLAUDE_PROCESSING_ENTRY` and `GORYNYCH_CODEX_DIALOGUE_ENTRY`.
Set `GORYNYCH_LIVE=1` and select the parent with
`GORYNYCH_LIVE_NATIVE_PAIR=codex-acp` or `claude-acp` for the one test
process. Run only `NativeProcessPeersLive`. The two roles open through
direct ACP v2. Claude uses the per-request Haiku option. The parent
receives a short arithmetic challenge to delegate. If the child has no
initial state, only its creator sends a preparation turn. The test then
requires independent idle evidence before it submits the actual task.
The parent receives the report notification as its second input.

The runner prints the two test directories. To verify the recordings
without launching either model, pass the parent directory first.

```powershell
python -B research/probes/windows/native_peer_trace.py $parent $child --check-guards
```

The verifier uses the observed adapter requests, ID replies, live stream
and replay for each session. It compares the ordered transcript by role,
message ID and full text, including intermediate answers. It also compares
all four pair tool calls with their replayed arguments and results.
The checks cover the task identity, generation and revision, the exact
notification link and the bytes of the answer returned by `read_report`.
The verifier solves the challenge independently. The optional negative
controls change a reply ID, remove a marker, insert a cold prompt and
replace both copies of the report text. Three more controls change an
assistant ID, append text to a correct answer or move answers ahead of
their questions while preserving the order within each role. They work
on in-memory copies.

### Observations on Windows

The live run used the bundled Codex ACP 2.17.0-gorynych.1 as parent and
Claude ACP 0.119.2-gorynych.2 as child. The first attempt exposed a false
refusal after a Claude command catalog update. The parent had received
acceptance, and the task never reached the child. Adding only that
snapshot to the scripted case reproduced both refusals. The corrected
run used a new pair and a new assignment.

| Step | Evidence at the adapters |
| --- | --- |
| Parent submits | One accepted `send_message` to the new child |
| Child works | One `read_assignment` after insertion and one `update_assignment` from revision 1 to 2 |
| Child answers | The summary was `58`. The visible answer included the challenge token and was 13 UTF-8 bytes |
| Parent reads | One `read_report` returned the full 13 bytes. The parent repeated the token and sum |
| Cold reads | One resume per adapter for two readers, two user IDs per root and zero additional prompts |

The four inputs include the child's preparation turn. The two readers
of each root saw the original user IDs and text. The adapter traces also
matched all six assistant messages after replay, four from Codex and two
from Claude. Only the four calls to the private MCP servers count as pair
tools. The traces also contained two Codex Guardian reviews and a Claude
tool search. This run covers one direction on live models. Both directions
and the injected failure windows use the scripted processes.
