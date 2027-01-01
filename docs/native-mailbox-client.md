# Mailbox as an ACP client (#207)

This isolated probe runs the second [architecture check](ideal-architecture.md#tests-for-the-boundary).
The test process owns a real SQLite [mailbox](messaging.md#persistence-and-failure).
A separate process runs [Session Runtime](native-process-integration.md) with peer tools
disabled, its own empty directory and no coordination store. Only the test
harness knows both paths. The queue client uses the same ACP v2 requests
and notifications as any other direct client. No private host API, journal
or service receipt participates in its decision.

## Choosing the writer

The original test submits through the `new-keys` profile on the creation
connection's live opening. The [recovery test](native-mailbox-recovery.md)
uses the multi-session [pilot](native-pilot.md) after a service restart.
There the coordinator keeps its attempt ID in its own queue and sends
plain text without a key. Both paths use the same insertion check. A
[delegation and report test](native-delegation-client.md) adds explicit
parent and child permissions to the pilot path.

## Delivery on a fresh opening

* The fixture authorizes one local address before selecting the writer.
  That address consists of this machine, one adapter and a native root.
  An ordinary user client creates the root on `new-keys`. A separate
  direct connection attaches to that opening. Only this connection gets
  a submission callback. A new read-only opening can supply evidence without a writer.
* The [queue](../src/Gorynych.Service/MailboxStore.AcpQueue.cs) inspects
  the first pending letter for the recipient. The current experiment
  supports ordinary local queued letters on an idle recipient. Unsupported
  work at the head blocks this client. There is no implicit conversion of
  a hold, delegation, notice, remote letter or Steer into a new prompt.
* The sender's request ID deduplicates mailbox acceptance. A claimed letter
  gets its own random [ACP submission key](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle).
  The mailbox saves the key, agent and started flag together before the
  first request. The key stays out of the visible envelope. Mailbox history
  and the key are subject to the existing mailbox retention limits.
* The [client](../tests/Gorynych.Tests/NativeMailboxClient.cs) issues one
  `session/prompt` containing the normal letter envelope. The reply binds
  the agent's user message ID to the claim. A notification can arrive
  before or after that reply. A missing reply leaves the attempt uncertain
  even if a matching envelope appears in the transcript.
* For this probe, successful delivery requires both the reply ID and the
  corresponding user input on this root. The [matcher](../tests/Gorynych.Tests/NativeMailboxEvidence.cs)
  accepts a single text block in a complete `user_message` or consecutive
  nonempty text pieces in `user_message_chunk` frames, optionally preceded
  by one empty header. It compares the exact envelope after matching the
  address, entity type and ID. Interleaved updates for other entities are
  ignored. A repeated header, replacement or additional text for this
  input in the same snapshot fails the check. A cold check also requires
  the root replay marker after the entry. An update from a child, a later
  live update or an assistant message with the same ID cannot complete
  that check. The stored observation says nothing about a model reading
  or acting on it.
* With the original writer stopped, an interrupted claim with no saved
  reply can be closed as uncertain. The mailbox writes that disposition
  and one failure notice together. Its legacy `delivered` flag closes a
  queue entry on both success and failure. Check `error` and
  `handoffUncertain` to distinguish the two. A saved reply awaiting
  observation remains pending. Neither outcome authorizes automatic resend.

The external test client and the [automatic coordinator](native-automatic-coordination.md)
share the queue operations and [input matcher](../src/Gorynych.Service/Coordination/NativeInputMatch.cs).
They use separate databases. The automatic coordinator keeps the claim
in its own queue and sends plain input through the existing opening.
The original service delivery path, policy and reports are unchanged.

## Reproduction

On Windows the [two-phase probe](../research/probes/windows/native_isolation.py)
runs the standalone transport checks first and the queue checks second.
Build the managed Release binaries in this checkout, then run the probe.

```powershell
dotnet build tests/Gorynych.Tests -c Release
python research/probes/windows/native_isolation.py
```

The probe makes a pair of disposable service directories under
`TestResults`. It expects a successful SQLite smoke test in the control
and a missing-library failure in the runtime copy. Both test phases use
the second copy. The queue retains its own SQLite library. The probe
selects scripted inputs only and leaves the two TRX reports and smoke logs
in the printed directory. The transport phase covers 213 cases.
There are 31 discovery checks, 78 [pilot checks](native-pilot.md),
57 [steering checks](native-steering.md) including six denials outside
the pilot, and 47 [peer opening checks](native-peer-resume.md). These
last checks exercise authorization, idle admission, closing and recovery
before mail can be delivered.

The queue phase has 112 cases. The original 26 cover delivery, interruption
and the [round trip between two services](native-mailbox-input.md#a-question-and-a-reply-across-two-runtimes).
Another 44 exercise authorization after restart, competing input,
[mail to created tabs](native-mailbox-recovery.md#mail-to-a-created-tab),
delegation and recovery of report notices on the pilot. They include
[ten coordinator interruption points on each adapter](native-delegation-client.md#exiting-inside-the-coordinator).
The coordinator [retains the assignment and report](native-delegation-client.md#retention-and-notification)
while the notice needs them. With no room for the notice, the queue
refuses it and preserves the assignment for recovery. Ten
[peers tool cases](native-peer-tools.md) exercise both directions of
a delegation, early tool calls, lost receipts, a change to the command
list and loss of either creator before and during dispatch. Two further
[editor bridge cases](native-peer-editor.md) attach to both sides of the
delegation and replay it again after replacing the services and hosts.
Twenty-two [steered mail cases](native-steering.md#steered-mail) check
the opening and dispatch, interruption, two existing roots and an open
tool call on a newly created pair. Eight further checks exercise two
[reopened roots](native-peer-resume.md) with separate permissions,
including two sessions on one adapter host.

Both phases require every selected case to pass. The check compares
the number of cases per method and rejects duplicate case names, missing
variants, skips and extra cases. A failed transport run stops before the
mailbox phase.

For just the queue tests with the normal service build, run

```powershell
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativeMailbox|FullyQualifiedName~NativeProcessMailbox|FullyQualifiedName~CoordinationInput|FullyQualifiedName~NativeProcessDelegation|FullyQualifiedName~NativeAssignmentClientTests'
```

[Store tests](../tests/Gorynych.Tests/NativeMailboxTests.cs) use an in-memory
ACP endpoint and an on-disk mailbox. They interrupt each of three writes
before commit and after commit with an unavailable verification read.
Only rollback of the initial claim leaves the original submission eligible
for a first send. A retained claim cannot produce a second request.
The interruption tests also fail the transaction that creates the
uncertainty notice. The disposition and the sender's notice appear
together, including after a lost commit response.

The [process tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessMailbox.cs)
use the real executables and a scripted upstream under each adapter name.
The original runtime shuts down, then a different pipe, service directory
and adapter start with copies of only the synthetic root ID and native
transcript. Two readers check the same replay. The coordination database
stays at its original path and the client opens it again.

| Interruption | Original prompts | Cold prompts | Mailbox result |
| --- | ---: | ---: | --- |
| Two letters with equal bodies | 2 | 0 | Separate keys and user IDs, both observed |
| Service lost with the adapter paused before its response | 1 | 0 | Entry visible on replay, missing reply ID, one uncertainty notice |
| Client stops settling after it persists the response | 1 | 0 | Entry confirmed on a complete replay by ID |

The last case deliberately withholds the observation from coordination.
The user connection can still see the turn finish. These cases measure
insertion into the conversation, with no assertion about disk flush at
response time or later consumption. The live writer is scoped to the
created opening and the experiment assumes a single authorized local
queue owner. It does not expose a production worker, run a model or
enable peer tools. AHP, active-turn delivery, holds, assignments and
cross-machine routing remain outside this check.

## Losing the coordinator alone

The [interruption tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessMailboxCrash.cs)
keep the user's connection, Session Runtime, adapter host and scripted
adapter alive. A [separate process](../tests/Gorynych.ReportHostProbe/NativeMailInterrupt.cs)
runs the same queue client. It exits immediately inside the SQLite writer
before or after one of three commits. Reopening its database and attaching a
new writer to the original session exercises a route that can still send.
The service never receives the mailbox path. An owner that loaded the
queue before the interruption cannot overwrite another process's committed
claim. The mailbox rejects the stale write before dispatch.

| Commit | Exit before commit | Exit after commit |
| --- | --- | --- |
| Claim queue head and key | No claim. First send permitted. | Claim only. No request reached the adapter. |
| Save reply ID | Claim only. The adapter already inserted the message. | Replay can confirm the saved ID. |
| Complete delivery | Replay can confirm the saved ID. | Already complete. Repeating the check is harmless. |

The two claim-only cases are indistinguishable from the mailbox alone.
The recovered writer sends nothing in both cases. One notice tells the
sender the outcome is uncertain. This deliberately sacrifices automatic
progress after a crash between the claim and the first send. The intended
guarantee is no blind repeat. The experiment cannot promise exactly-once
execution.

Across both adapter fixtures these twelve exits produced ten initial
requests, eight confirmed letters and four uncertainty notices. No letter
was submitted twice. A separate set of six fresh-runtime cases produced
eight requests, six confirmed letters and two notices. The two cold readers
shared one upstream resume per case and never submitted work.

On Windows the same eighteen process cases passed with a managed copy of
the service missing `e_sqlite3.dll`. The control `--internal-sqlite-smoke`
on this copy failed to load that library before creating a database.
A second directory contained the same 29 executable, library and
configuration files, verified byte for byte, plus `e_sqlite3.dll`. The
same command passed the SQLite WAL check there. Only the service copy
and its host lacked the library. Coordination kept its own working SQLite
and the replay fixtures used their own synthetic source files.

The [competing input checks](native-mailbox-input.md) use the same
boundary with three clients. In four races on each build, a person submits
a copy of the complete letter and the queue submits the original. An
explicit retry of the queue key exercises the scripted adapter's retained
response. Each race produced three requests and two user IDs. The new
reader sent nothing on reconnect. These counts distinguish a deliberate
probe of a known retained key from the queue's interruption policy.
