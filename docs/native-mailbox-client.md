# Mailbox as an ACP client (#207)

This isolated probe runs the second [architecture check](ideal-architecture.md#tests-for-the-boundary).
The test process owns a real SQLite [mailbox](messaging.md#persistence-and-failure).
Another runs [Session Runtime](native-process-integration.md) with peer tools
disabled, its own empty directory and no coordination store. Only the test
harness knows both paths. The queue client uses the same ACP v2 requests
and notifications as any other direct client. No private host API, journal
or service receipt participates in its decision.

## Contract under test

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
  corresponding `user_message` on this root. The fixture accepts one
  complete text block. It checks the body only after matching the address,
  entity type and ID. A cold check also requires the root replay marker
  after the entry. An update from a child, a later live update or an
  assistant message with the same ID cannot complete that check. The
  stored observation says nothing about a model reading or acting on it.
* With the original writer stopped, an interrupted claim with no saved
  reply can be closed as uncertain. The mailbox writes that disposition
  and one failure notice together. Its legacy `delivered` flag closes a
  queue entry on both success and failure. Check `error` and
  `handoffUncertain` to distinguish the two. A saved reply awaiting
  observation remains pending. Neither outcome authorizes automatic resend.

There is no new wire method, schema migration or startup switch. Only the
test client uses the extra fields in the mailbox entry. Ordinary service
delivery, policy, reports and peer routing keep their existing behavior.

## Reproduction

```powershell
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativeMailboxTests|FullyQualifiedName~NativeProcessMailbox'
```

[Store tests](../tests/Gorynych.Tests/NativeMailboxTests.cs) use an in-memory
ACP endpoint and an on-disk mailbox. They interrupt each of three writes
before commit and after commit with an unavailable verification read.
Only rollback of the initial claim leaves the original submission eligible
for a first send. A retained claim cannot produce a second request.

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
