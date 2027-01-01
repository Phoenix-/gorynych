# Prompt keys on a new native session (#207)

## Decision

The adapter can own `idempotencyKey` for one explicitly created session.
Use the [ACP v2 prompt lifecycle](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle#retrying-a-prompt).
Forward each attempt with the original key, including a retry during an
outstanding request. Only the adapter knows whether that key is still
associated with a message. The conductor has no key table on this path.

This experiment extends [native sessions](native-session-integration.md).
The standard service still owns its existing prompt receipts. There is no
deployment switch or client extension.

## Scope of a write

* Use an isolated conductor with `FollowNativeHistoryForTests = true`,
  `NativeNewAdapterForTests` set to `claude-acp` or `codex-acp`, and
  `NativePromptKeysForTests = true`. The dedicated host and its upstream v2
  projection share one `NativeIngress`. The conductor only uses the host RPC.
* The host must have no live or unloaded roots. The conductor rejects a
  reused root, a pre-existing catalog entry, a journal, a trim marker or a
  prompt receipt file. Checking file metadata can veto a creation. An empty
  directory alone cannot grant permission.
* A direct ACP v2 client must have an active subscription on the original
  live opening. A second client may join it after the creator's successful
  response. Losing the last active reader ends permission even if a different
  client is partway through replay.
* Accept one plain text block. Keep commands, steering, the resumable bridge
  and requests with extra payload outside this experiment. The ordinary v2
  parser checks key length and type. Omitted or null keys use the unkeyed
  path.

## Private exchange with the host

The conductor and host exchange control data for `_gorynych/host_state`,
`session/new` and `session/prompt` under
`_meta["gorynych/nativeRead"]`. The projection strips the private fields
before writing to the adapter. The conductor removes them from the client
response. Neither public endpoint needs a new capability.

1. The conductor asks for `beforeNew` with `promptKeys`. The host returns a
   source connection ID, a starting position and a fresh `keyOpening` bound
   to this conductor connection. A host that only returns a cursor cannot
   participate.
2. On `session/new`, the projection consumes that reservation once. It binds
   the actual adapter response's root to the same source and returns the
   opening ID. An adapter-supplied field cannot confirm the reservation.
   The conductor checks the reply and the local catalog before registering
   the creator.
3. Only after writing the successful reply to the creator does the conductor
   request `activateKeys`. A keyed sender waits for the matching `activeKeys`
   response. The one-time activation is shared by the readers.
4. For each explicit attempt, [the conductor](../src/Gorynych.Service/Conductor.NativeKeys.cs)
   refreshes the source and requests `authorizeKey` for the opening and the
   reader's exact root, connection and position. Only one permission can
   be outstanding. The next replaces it. The conductor checks the route,
   reader and cancellation again at the private write, under the same
   ordering gate as `session/cancel`.
5. [The host](../src/Gorynych.Service/Hosts/NativeHostRead.Keys.cs) consumes
   the matching `keyPermit` once on its ordered RPC reader. It checks the
   retained range again. The upstream projection verifies ownership and
   coverage under the adapter write gate. Those range checks consume no
   history. Each explicit retry requires a fresh permission.

[The host's state](../src/Gorynych.Service/NativeIngress.Keys.cs) holds
one opening and at most one unused permission. It contains no prompt key,
body or receipt. A failed creation can send `revokeKeys` with the opening
ID even if the conductor never received the new root ID. The conductor
withdraws local permission immediately on teardown. The remote revoke is
best effort with a one-second limit. Losing the host connection invalidates
the opening at the host independently. A later connection to the same host
and a [resume from the beginning](https://agentclientprotocol.com/protocol/v2/session-setup)
cannot restore the permission.

With the experimental key option set, the conductor also rejects keyed
submissions on an unselected feed. This matters when the catalog survives
a restart and the old root opens through the compatibility reader. The
request cannot allocate a service receipt. Looking up an existing service
receipt remains a separate read.

## Response and history

[The upstream connection](../src/Gorynych.Service/UpstreamV2Connection.NativeKeys.cs)
orders prompt writes ahead of a following `session/cancel`. Pending requests
may overlap. A request withdrawal follows the specific RPC that the client
cancelled. The adapter decides the shared outcome for pending attempts
with that key. The adapter receives the session ID, the text block and the
case-sensitive key. Its response supplies the public `messageId`. A retained
retry may complete with just that ID. It needs no new idle event. The host
does not synthesize a turn end for such a response.

Only native events supply the displayed message, including any normalization
by the adapter. An early user echo cannot acknowledge the RPC. Losing the
client response leaves the outcome uncertain for that client. The conductor
never resends on its own. A surviving reader can explicitly retry the same
submission while this opening remains active.

[Closing a reader](../src/Gorynych.Service/SessionFeed.NativeKeys.cs) waits
for outstanding submissions, then checks each acknowledged user ID against
the root transcript and a subsequent terminal state. An earlier turn can
satisfy this check for a retained ID. This covers an acknowledgment that
arrives before the first running state. The existing close deadline applies
if the adapter never supplies the expected evidence. The transient set of
acknowledged IDs and in-flight submissions has the same row limit as the
shared transcript. All distinct IDs together have a separate 64 MiB UTF-8
limit. Exceeding it invalidates the opening.

## Reproduction

Run the scripted cases with both live switches unset.

```powershell
dotnet test --project tests/Gorynych.Tests -c Release --filter "FullyQualifiedName~NativeSessionKeys"
```

[Scripted inputs](../tests/Gorynych.Tests/ClientV2FaceTests.NativeSessionKeys.cs)
and [opening boundaries](../tests/Gorynych.Tests/ClientV2FaceTests.NativeSessionKeysBoundary.cs)
exercise concurrent retries, ordering with ordinary prompts, cancellation,
lost replies, stale routes, old files, ingress gaps on each side of the
private host connection and closing a reader. A scripted adapter that
forgets a key can return a fresh opaque ID on the next explicit attempt.

[Host tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeSessionKeyHost.cs)
use the private RPC over test pipes. They replay an already consumed frame,
delay creation, activation and permission replies, and restart the conductor
with the original host and catalog. They check the number of calls received
by the adapter and the absence of local prompt receipts. Both the selected
native reader and an unselected compatibility reader reject the old and a
fresh key after restart. A captured internal prompt fails on both the
private host link and the public client connection. A client can still
retry with the original ACP parameters on a valid opening.

[NativeSessionKeysLive](../tests/Gorynych.Tests/ClientV2FaceTests.NativeSessionKeysLive.cs)
requires `GORYNYCH_LIVE=1` and one profile per process. Set
`GORYNYCH_LIVE_NATIVE_KEYS` to `codex-acp` with `GORYNYCH_CODEX_DIALOGUE_ENTRY`
or `claude-acp` with `GORYNYCH_CLAUDE_PROCESSING_ENTRY`. The entry points
refer to the corresponding built adapter. This test creates a disposable
session and requests two short replies.

| Opening | Explicit prompt calls at the adapter | Upstream resumes | Messages per reader |
| --- | ---: | ---: | ---: |
| New with one reader replaced | 4 | 0 | 4 |
| First cold read | 0 | 1 | 4 |
| Second cold read | 0 | 1 | 4 |

In the earlier in-process experiment both installed adapters produced this
result twice in isolation. Codex used `2.17.0-gorynych.1` and Claude used
`0.119.2-gorynych.2`. Two different keys
with the same text produced distinct user IDs. The other reader retried the
first submission. The test intercepted the second acknowledgment on its
way to the client and broke that connection. A surviving reader explicitly
retried it and got the intercepted ID. Both readers matched the source by
message kind, ID, order and text on each opening. Both user IDs survived the
two fresh hosts. The service retained the catalog entry without creating a
local transcript or receipt file.

These runs cover retained keys. They establish neither crash durability at
acknowledgment nor behavior after the adapter forgets a key. A forgotten key
can start new work and requires a fresh ID on reinsertion. A switch back to
service-owned receipt handling would need evidence of prior ownership before
sending anything. Successful replay, matching IDs and absence of a local
receipt are insufficient. Keep the two paths isolated.
