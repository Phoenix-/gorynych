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

* Select `FollowNativeHistoryForTests` and `NativeNewAdapterForTests` with
  `claude-acp` or `codex-acp` in an isolated conductor. Supply the dedicated
  in-process host's own `NativeIngress` as `NativePromptKeysForTests`. The
  connection ID must match the one read from the host before `session/new`.
* Reject a reused root, a pre-existing catalog entry, a journal, a trim marker
  or a prompt receipt file. The file check reads only metadata. It can veto a
  creation. An empty directory alone cannot grant permission.
* Prepare a disabled grant for that root. Activate it when the creator
  becomes a reader after writing the successful creation response. A direct
  ACP v2 client must have an active subscription on that same live opening.
  A second client may join it. Losing the last reader revokes the grant at
  the host as well. A valid cursor alone cannot reactivate it. A subsequent
  [resume from the beginning](https://agentclientprotocol.com/protocol/v2/session-setup)
  cannot restore it, even on the same host RPC with a matching transcript.
* Accept one plain text block. Keep commands, steering, the resumable bridge
  and requests with extra payload outside this experiment. The ordinary v2
  parser checks key length and type. Omitted or null keys use the unkeyed
  path. A rejected keyed request never falls back to local receipt handling.

## Response and history

[The conductor](../src/Gorynych.Service/Conductor.NativeKeys.cs) refreshes the
source and checks the original route, subscription, cancellation and retained
range at the host write gate. A delayed wakeup cannot make an already evicted
range valid. The host advertises cursor checks on the page. A private
`_meta["gorynych/nativeRead"]` carries the root, connection and position to
the host. The projection removes this field and verifies coverage again at
the adapter write gate. Both checks are local and never consume a page.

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

Both installed adapters produced this result twice in isolation. Codex used
`2.17.0-gorynych.1` and Claude used `0.119.2-gorynych.2`. Two different keys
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
