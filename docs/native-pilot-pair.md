# Foreground coordinator for two existing Codex sessions (#207)

`tools/Gorynych.PilotPair` is a Windows companion for an explicitly
started local pilot. It keeps two ACP clients attached while their
operator wants inter-agent messaging. It never starts an adapter,
chooses a session, opens a desktop window or changes a service setting.
The pilot service and its ordinary editor bridge can use the same
verified executable as before. The companion needs .NET 10 and its own
new, private mailbox directory. Copy its complete publish directory.

```powershell
dotnet publish tools/Gorynych.PilotPair -c Release -o TestResults/pair
```

## Handoff

Use a private parent directory and a fresh pipe of the form
`gyn207-` followed by 32 lowercase hexadecimal digits from a random
GUID. Keep the service data and mailbox in **separate** directories.
Before using real sessions, follow the [switch checks](native-switch-rehearsal.md).
The operator needs a current backup and a review of incoming mail,
holds, incomplete submissions, handoffs, background work and unanswered
forms. Stop previous writers and their reconnecting clients first.
No other process may write to the same native sessions. A fresh mailbox
has no record of an earlier stop or delivery.

1. Start the coordinator with redirected standard input and output.
   Argument order matters. Give it the absolute path to the exact
   executable that will run the pilot service, both canonical lowercase
   session IDs and each session's actual workspace. The two workspaces
   may differ. The mailbox directory must not exist.

   ```powershell
   & $coordinator --service $exe --pipe $pipe --data $mailbox `
       --root $first --cwd $firstWorkspace --root $second --cwd $secondWorkspace
   ```

2. Read the initial UTF-8 JSON line. Require `ok=true`, `state=prepared`
   and two distinct entries in `pins`. Each digest covers one root,
   adapter, server name, tool pipe and fresh token. Only this first
   response includes the digests. The coordinator never prints tokens,
   message text or raw upstream exceptions. The private
   [MCP stdio declaration](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/stdio)
   and the local `peers` process arguments carry the token. Treat those
   as sensitive and disable raw traffic and command-line logging.

3. Start the isolated [pilot](native-pilot.md) directly on this pipe.
   Use only `codex-acp`, hosts on, upstream ACP v2, `--no-peers` and
   `--no-channel`. Use `--native-test-mode pilot` and exactly two
   `--native-test-write-root` arguments. Only the service's `serve`
   command gets a `--native-test-peer-pin` for each digest. The ordinary
   `acp --agent codex-acp` bridge uses the same service pipe, service
   data directory, pilot profile and root selection. Omit the pins on
   the bridge. Open **both existing** threads with the ordinary bridge
   and wait for both histories to finish. Do not start a turn.

4. Send `attach <pid>` with the service process ID. The coordinator
   checks the executable path, Windows pipe owner, service identity,
   adapter, complete [catalog](https://agentclientprotocol.com/protocol/v2/session-list)
   and both workspaces. Each dedicated reader then requests a fresh
   [session/resume](https://agentclientprotocol.com/protocol/v2/session-setup)
   with a single [pinned declaration](native-peer-resume.md). The
   original editor readers remain attached. A missing reader, an
   incomplete replay, a missing child marker, a read-only route, or a
   final state without explicit idle and empty background blocks binding.
   The attach limit is eight minutes. A failed attach spends this
   coordinator generation, including any pins already taken.

5. Require `bound` with both clients attached. Check the displayed
   histories, the two IDs and both workspaces. Send `enable` only after
   approval for this pair. It checks both roots are still quiet.
   Neither opening nor enabling sends a prompt. Only an explicit MCP
   message or reply can cause a mailbox submission.

## Controller pipe

Use one command per line and wait for its one JSON response before
sending the next. The only interruption during attach is `stop` or
closing stdin. The pending attach answers first. There are no
unsolicited output lines after the initial response.

| Command | Result |
| --- | --- |
| `attach <pid>` | `bound` after both complete openings, or `faulted` |
| `enable` | `ready` from a quiet, connected `bound` state |
| `status` | Current snapshot, without a service restart or a new turn |
| `stop` | Revoke both grants, release the private readers, return `stopped` and exit |

On EOF the same release runs without an extra response. Stopping the
coordinator leaves the service and its ordinary clients running. It
does not send `session/cancel` or `session/close` to an adapter.

Every normal response has `ok`, `state`, a short `error` code or null,
`attached` (number of current private subscriptions) and two `roots`
in argument order. Each has `id`, `connected`, `activity`, `background`
(count, or null when unknown) and `held`. On disconnect activity becomes
`unknown`. The counters for the current generation are as follows.

| Field | Meaning |
| --- | --- |
| `pending` | Accepted letters which have no submission claim |
| `inFlight` | Claimed letters awaiting a receipt or matching native input |
| `uncertain` | Unresolved claims after disconnection or a failed acceptance with unknown commit outcome |
| `delivered` | Verified insertions, independent of any model response |

Before a planned rollback, stop new input and inspect `status`. Check
both connections, idle foreground, empty background and zero pending,
in-flight and uncertain counts. Record any hold for the operator. Send
`stop`, then check the final response for zero attached clients and
any last changes to the counts. Keep the mailbox for review if a check
failed, if the coordinator itself died, or if a response was lost.
A successful stop alone never proves that a letter was delivered or
that the service is safe to stop. Use the service's own shutdown checks.

## Message delivery

The stock `peers` stdio server advertises its usual tools. The private
listener implements only `list_agents`, `send_message` and
`reply_message`. Calls to other operations are denied. A token identifies
one caller. Only its opposite peer on the local machine appears in
results. Replies require the ID of an incoming, confirmed letter in the
current mailbox. A tool call never grants permission to start a session.

- `send_message` defaults to an ordered queue. Each destination has a
  single writer. A queued letter waits for explicit root idle with
  `background: []`. A reply without a preference can steer the original
  sender during a known live turn if no letter is ahead of it. Otherwise
  it uses the queue. An explicit `steer` must address the current running
  turn with a known live input, empty background and no queued predecessor.
  It cannot fall back to a prompt.
- A live root `idle` with `stopReason: cancelled` holds that root even
  after another idle update. New sends to it fail. Pending letters stay
  queued until a fresh user input appears on the same connection outside
  a coordinator attempt and the new turn finishes. A new input on the
  other root does not release the stop. This assumes only the ordinary
  editor and the private coordinator can write. Holds belong to this
  generation. Preserve them in the operator's handoff before shutdown.
- The [mailbox](native-mailbox-client.md) commits acceptance to SQLite
  before returning a message ID. A retry of that tool request with the
  same ID can recover the receipt without starting a second submission.
  Repeating a tool call manually creates a **new** request ID.
- At the ACP writer, recheck both connections, the target turn and the
  queue head, record a claim and check again after commit. A successful
  [prompt](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle)
  or injected correction must supply a new native message ID. The
  same root's live input must contain the [exact envelope](native-mailbox-input.md)
  under that ID. A child message with a matching ID cannot confirm it.
  The two-minute attempt deadline covers the receipt and matching input.
  Loss of either opening, unexpected activity on a child, or an
  unconfirmed attempt revokes both grants. No automatic replay, resend
  or reattachment follows.
- Each recipient can have 32 outstanding letters. The generation accepts
  up to 4,096 distinct IDs. The companion retains input IDs while bound
  and at most 8,192 user updates or 8 MiB for one outstanding insertion.
  Text and retention limits of `MailboxStore` still apply. The private
  SQLite file contains message text. Treat it as sensitive.

## Offline verification

Build `tests/Gorynych.Tests` in Release. The tests start a private service,
one ordinary stdio bridge, two direct readers, the coordinator, the
real stdio peer servers and a scripted Codex adapter. Use
`GORYNYCH_TEST_NATIVE_EXE` for the isolated service executable and
`GORYNYCH_TEST_PAIR_EXE` for the published coordinator. The opt-in timer
closes both ordinary subscriptions and waits through the actual ten-minute
unload threshold. No live model or existing harness session is needed.

```powershell
$env:GORYNYCH_TEST_REQUIRE_ISOLATION = '1'
$env:GORYNYCH_TEST_PAIR_IDLE = '1'
dotnet test --project tests/Gorynych.Tests -c Release --no-build `
    --filter 'FullyQualifiedName~NativeProcessPilotPair'
```

Set `GORYNYCH_TEST_PAIR_LARGE=1` for the
`NativeProcessPilotPairServesBothLongEditors` cases to increase each
history from 288 to 65,540 extra messages of 2,048 ASCII characters
each. The test checks every additional ID and the root-specific text
in order on the ordinary reader. Each private reader must complete the
second replay before accepting input.

With the Windows x64 Native AOT service from `c4ef6819` and the
coordinator from `e7750c0e`, binding both existing readers in this
synthetic case took 11.51 and 13.75 seconds in the two directions.
The timing starts after the editor has loaded both histories. Each
run had four upstream resumes, one synthetic editor input and three
verified letters including a correction. With the ordinary readers
detached, the separate idle test keeps just the two direct readers
through the service's default unload deadline. It exchanges a message
and its reply and checks that fresh editor resumes after release have
empty peer configurations.

The long fixture gives each root more than 512 KiB, a different
workspace, and a second full replay at binding. The first root also has
a completed child. The tests check zero input before authorization,
both message directions, queued replies, steering, token separation,
receipt recovery, user cancellation, pending letters on release, loss of a
service or response, and EOF during a suspended attach. The verification
uses synthetic roots. It does not establish that a real editor is ready,
that a running user session is quiet, or that a machine was switched.
