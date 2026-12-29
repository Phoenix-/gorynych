# A delegation and a report over two ACP connections (#207)

This probe follows [mail recovery](native-mailbox-recovery.md). It exercises
two already registered sessions. The fixture provides their parent-child
relationship, the local endpoints and the decision to delegate. No agent
is spawned. The fixture acts as the authenticated caller when publishing
a result and choosing an assignment outcome.

The [peers tool probe](native-peer-tools.md) exercises the next step
with two dedicated MCP servers and native turn capture.

## Delivery

The coordinator uses the existing SQLite mailbox and report store in its
own directory. The two runtimes only see [ACP v2](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle)
requests on separate test pipes. The experiment adds no ACP fields or tools.

1. Accept the task and its assignment together. A normal letter permission
   cannot send a delegation. The [claim](../src/Gorynych.Service/MailboxStore.AcpQueue.cs)
   checks the enrolled parent and child, assignment ID, generation, revision,
   open status and unstarted head. It excludes spawns, holds and steering.
   The text comes from the same formatter as ordinary parent delivery.
2. Persist the attempt and start the assignment's delivery in one commit.
   Recheck the queue write identity and assignment on return from SQLite.
   A replacement coordinator may already have cancelled the assignment.
   An invalidated claim sends nothing. Its effect remains uncertain after
   a crash, even in the test where the upstream trace shows zero calls.
   A cancellation before the claim suppresses the entry directly.
3. Save the adapter's user ID. Confirm it against the exact addressed
   envelope, live or on a complete replay. Observation and the assignment's
   delivery state change together. Assignment status remains independent.
   Neither an idle update nor the last assistant text proves task completion.
4. The child explicitly publishes a result for this attempt and input.
   The coordinator checks UTF-8 validity and the smaller of 16 KiB and
   the configured body limit before reserving either store.
   The [probe](../tests/Gorynych.Tests/NativeAssignmentClient.cs)
   compares the identity, text and sealed outcome on recovery. It accepts
   an identical publication. A conflicting publication fails. The report
   is available to its two participants through the usual paged reader.
5. The report owner transfers a short reference to the parent queue. The
   mailbox owns actual notification delivery. The report body stays in the
   report store. The return input is an ordinary reply referencing the
   original assignment message. It requires its own current permission.
6. Only an explicit outcome operation with the matching generation,
   revision, actor and published report can complete this example.
   The ordinary assignment and report APIs keep their existing rules.

## Crash between the two stores

[Transfer](../src/Gorynych.Service/ReportStore.AcpQueue.cs) takes the report
manifest lock before the mailbox lock. The report is pending while the
mailbox admits a stable request ID derived from the report ID. The
coordinator reserves the `report-` request namespace for these notices.
A pending notice cannot be approved as ordinary mail. Once queue admission
succeeds, the report owner saves its exact queue sequence. Only then can
the queue sender approve the corresponding notice. If this second commit
fails, recovery reuses the pending entry by ID and checks the reverse route,
original message and body.

## Retention and notification

The report stays pending and pinned while its notice awaits a final queue
decision. A one-record capacity test reproduced two failures with early
release. Allocating another report could remove the body of a queued notice.
After eviction, another publication for the same attempt could obtain a
second report ID.

The mailbox must also keep the source. With room for only one entry,
accepting a notice could previously evict the task that authorized it.
After checking report capacity, the coordinator holds the original letter
before committing the reservation. It then binds the resulting report ID
to that letter. A competing writer cannot evict the task in between. If
that binding fails, the original attempt key locates the reservation on
recovery. A result that was never published still requires an explicit
producer. Refusal at the initial capacity check leaves no hold.

Assignments have their own capacity limit. A completed or cancelled task
can still have an unfinished report transfer. The same source hold also
protects its assignment by ID and sequence so recovery can verify the
generation. Admission can evict a different eligible assignment. Once
the hold is released, ordinary assignment retention resumes.

The outgoing notice also carries the report ID from claim to settlement.
When neither letter can be evicted, admission fails explicitly. A later
reconciliation can continue after capacity is available.

After delivery or an uncertain interruption, the coordinator reconciles
the exact sequence again.

1. The mailbox records the report ID on the original assignment attempt
   and releases the notice together. A lost commit response leaves the
   report body pinned until the receipt can be checked.
2. The report owner marks the result `retained`, which allows ordinary
   eviction. A recorded receipt is sufficient even if the terminal
   notification has already been evicted.
3. The coordinator releases the original letter. If interrupted here,
   the exact receipt can release this last pin even after body eviction.
   That cleanup cannot send or republish anything.

A later request for an evicted result cannot create another reservation.
The check runs under the manifest lock and requires a current mailbox
snapshot. Existing producers keep the original reservation path.

[Store cases](../tests/Gorynych.Tests/NativeAssignmentClientTests.cs) force
eviction in both stores with fresh and stale writers and interrupt
reservation, notification and cleanup independently. A missing result,
source identity or body provides no authority to send. If the producer
never returns or evidence disappears before reconciliation, the probe can
leave a pinned entry for investigation. It has no automated orphan cleanup
policy.

## Checks

```powershell
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativeProcessDelegation|FullyQualifiedName~NativeAssignmentClientTests'
```

[Process cases](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessDelegation.cs)
reverse the roles of the scripted Claude and Codex adapters. Both produce
`input-2` and the same answer. The queue checks the original input on a
read-only cold opening, then delivers one report notice on the other
endpoint and checks it after another full restart. The parent reads the
exact result in five-byte pages. A separate control cancels on either
side of the claim commit and checks actual adapter requests.

[Store cases](../tests/Gorynych.Tests/NativeAssignmentClientTests.cs)
cover stale authority, mismatched identities, failed writes and interrupted
publication. All tooling and admission decisions in the probe are local.
A real child deciding to publish a report, a live model's consumption,
and automatic delivery to production agents are outside these tests.

## Exiting inside the coordinator

[Twenty cases](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessDelegationCrash.cs)
start a [separate coordinator](../tests/Gorynych.ReportHostProbe/NativeAssignmentInterrupt.cs)
beside the test service, adapter host and human observer. Each uses one
scripted adapter and two local sessions. The coordinator exits inside
SQLite without unwinding its stores or ACP connection. The observer
checks the surviving host and the test then replaces the service and host
and opens both stores anew. Every case has one original task input.

| Coordinator exit | Parent inputs before / after restart | Recovery |
| --- | --- | --- |
| Source held, reservation absent | 0 / 1 | Producer supplies the result, then authorize the first send |
| Report reserved, ID binding uncommitted | 0 / 1 | Reuse the reservation when the producer supplies the result |
| Report published, producer acknowledgement uncommitted | 0 / 1 | Producer confirms the same result, then authorize the first send |
| Notice queued, transfer pending | 0 / 1 | Finish transfer and authorize the first send |
| Notice claim committed, no bytes sent | 0 / 0 | Uncertain, one sender notice |
| Parent input visible, reply write uncommitted | 1 / 0 | Uncertain, one sender notice |
| Reply ID committed, observation pending | 1 / 0 | Confirm from full replay |
| Observation committed | 1 / 0 | Preserve the decision |
| Receipt committed, report still pending | 1 / 0 | Finish the report disposition |
| Report retained, source release uncommitted | 1 / 0 | Release the last pin |

The same cuts run on both adapters. The service receives no cross-session
tools or queue data. The report remains readable and the assignment remains
open at all ten interruption points. The process probe never runs a model.
