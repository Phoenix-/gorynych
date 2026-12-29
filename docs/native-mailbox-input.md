# Identifying a queued input on a shared conversation (#207)

The [mailbox client](native-mailbox-client.md) can be racing a person
using the same conversation. A person can paste the entire visible letter,
including its mailbox ID. A child conversation can reuse a message ID.
Neither fact lets the sender claim a particular insertion.

## What the sender can verify

1. The sender records the destination, sequence and submission key in its
   own queue before writing the request. The runtime has no access to that
   store in the isolated process profile.
2. Only the response to that request can provide its ACP user message ID.
   The response may arrive on either side of the visible input or the
   terminal state. An observed question or a recovered session supplies
   no missing response.
3. The sender compares the complete expected envelope with user updates
   for the saved ID at the exact destination. Live observations start
   after the initial attachment. A cold comparison starts at the beginning
   and requires exactly one replay marker on the root. A live suffix cannot
   repair an incomplete replay.
4. Only then can the sender mark this insertion observed. A missing match
   cannot initiate a resend. This test makes no claim about model consumption
   or crash durability when the adapter answers.

### Text and stream boundaries

[ACP v2](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle)
supports a full message or a stream of chunks with a common message ID.
The [test predicate](../tests/Gorynych.Tests/NativeMailboxEvidence.cs)
recognizes one full text block, a first text chunk, or an initial empty
header followed by text chunks. Each nonempty fragment must match the next
part of the expected text in order. Comparison is ordinal with no trimming,
normalization or concatenation of arbitrary incoming content.

The predicate checks the whole supplied observation. An extra fragment,
a second header, a replacement, a non-text block or a missing tail leaves
the claim unresolved. Some of these are legal edits in an ACP renderer.
The sender deliberately lacks a rule for attributing an edited letter.
Equality at a live observation describes that point only. Later edits can
change what a subsequent reader sees.

## Reproduction

```powershell
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~CoordinationInput|FullyQualifiedName~NativeMailboxEvidence|FullyQualifiedName~NativeProcessMailboxEvidence'
```

* [Competing inputs](../tests/Gorynych.Tests/ClientV2FaceTests.NativeCoordinationInput.cs)
  exercise both arrival orders with a real SQLite queue in the test client.
  The simulated recipient can accept both inputs in one turn, answer before
  or after its echo, or refuse a letter after a user starts work. The test
  also drops a successful response on the way to the sender. Observing the
  same body and ID on a child cannot substitute for the root input.
* In the separate process control, the creator, queue client and stdio
  bridge attach to one conversation. The sender claims the letter while
  idle and the human submits a copy through the bridge. Both get their own
  IDs. The queue makes no retry. A separate explicit probe on the authorized
  connection resubmits the key and receives its retained ID without a third
  insertion. The same request could insert again after key loss. The bridge
  cannot use a key. After restart a direct client and a bridge read from
  the beginning. An observation deliberately left pending can now settle,
  though neither reader can submit the old key.
* [Offline checks](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessMailboxEvidence.cs)
  use `GORYNYCH_RECORDED_CLAUDE_TURN` and `GORYNYCH_RECORDED_CODEX_TURN`.
  Each directory contains `manifest.json`, `source-{0,1,2}.jsonl` and
  `wire-{1,2}.jsonl` from an earlier unkeyed test. The original response
  ID and live text are compared with both cold captures. A separate service
  and a scripted host replay each wire file to a direct reader and a bridge.
  The captures test message representation only. No queue entry is created
  for a recorded conversation and no model runs.

## A question and a reply across two runtimes

[Four process cases](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessMailboxRoundTrip.cs)
use two scripted adapters, each on its own pipe with one created session,
and one mailbox in a separate directory. The test plays the role of both
senders. It repeats the same body in both directions. After the first input
is observed, the coordinator reopens its queue and resolves the return
address using the original mailbox ID. The ACP submission key and adapter
message ID do not resolve that address. The visible reply header contains
the original mailbox ID. The submission key stays out of the text.

The test stops both runtimes after accepting the reply. In one case per
direction it also sent the reply and stored its ACP response ID before
shutdown. A new read-only service and a fresh adapter then replay the
original sender's session to two clients. That replay can confirm the
stored insertion. In the other case the reply is still queued without a
claim. Both readers see an empty history and the queue keeps the letter.
Recovery sends no prompts. The four cases ran on Windows with both a
managed service lacking `e_sqlite3.dll` and a Native AOT service. In each
run the adapter traces and the independent SQLite queue agreed on six
insertions and two replies still waiting for a writer.

Run the four cases with `--filter FullyQualifiedName~NativeProcessMailboxRoutesAReply`.
The fixture controls both local addresses. It exercises queue routing and
ACP transport without giving the service a peer tool or testing a model's
decision to respond.

## Recorded boundaries

The Windows managed and Native AOT runs used the same two earlier test
conversations. Each service opened the original capture twice in separate
runs with a fresh process directory each time. The table counts history
updates before the marker for each address, excluding cursors.

| Adapter | Live user input | Cold user input | Root rows | Child rows |
| --- | --- | --- | ---: | ---: |
| Claude | Full text message | Empty header and one chunk | 8 | 2 |
| Codex | First chunk | Empty header and one chunk | 12 | 3 |

Both readers received the same history updates in the same order. For
Codex one reader could see four session information updates after the
root marker while the other saw two. Applying the patches produced the
same current state. Each pair of readers shared a single upstream resume.
No opening sent an input.

These fixtures exercise the matching and routing rules for a complete
observation. They do not prove that the real adapter retained any mail,
that an editor will show sender attribution or that input can be injected
into ongoing work. Production coordination remains unchanged.
