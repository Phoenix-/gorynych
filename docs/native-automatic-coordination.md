# Automatic coordination for native sessions (#207)

The optional coordinator runs inside the local service. The [native
session runtime](native-sessions.md) owns the adapter, opening, publication
and final write. A coordinator receives a revocable callback. It never
launches a harness, loads history on its own, acquires a reader or keeps
a dormant tab loaded. Ordinary editor input remains independent of the
coordinator's private pipe and storage.

## Who can communicate

* Runtime calls `Offer` for a real root [session/new or session/resume](https://agentclientprotocol.com/protocol/v2/session-setup)
  and supplies the returned per-opening [MCP stdio server](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/stdio)
  to that adapter only. Child IDs, incoming client tokens and list results
  cannot establish a route. The optional `nativePeerRoots` selection is
  exact and excludes creation, whose ID is not yet known.
* Tool discovery can happen during initialization. `Publish` requires
  a successful, writable opening with a known native ID and workspace.
  Until then a token grants no access to messages or the directory.
  A second reader of the same upstream can share its existing authority.
  A replacement opening needs its own authority. Dispose an offer on
  failed publication, lost route, withdrawal of input rights or unload.
  A service restart invalidates old server descriptors. An editor can
  recover a running turn from the same host before a new MCP grant is
  possible. A stop from that active editor still pauses mail for the
  exact adapter and root. Recording the stop gives no peer access.
* The restricted server offers `list_agents`, `send_message` and
  `reply_message`. Only other published local roots appear. Use native
  IDs for addressing, and the original **mailbox** message ID to reply.
  A reply requires the original inserted letter, exact recipient and
  current return address. A raw ID with two live owners is ambiguous.
  Archived roots are hidden by default. Visibility is separate from
  permission. The native server does not expose spawning, assignment,
  report, lifecycle or remote tools.
* The private directory `Gorynych-native-coordination` under service data
  holds `coordinator.db`, a single-writer lease and optional `holds.json`.
  A durable endpoint binds the machine, adapter, root and a digest of
  the normalized workspace. The queue retains private message text.
  The service stores neither peer tokens nor transcripts there.

The MCP process can stay open with the adapter. Each tool call makes a
separate connection to the service. After 15 seconds of inactivity the
coordinator releases that connection, including an incomplete handshake.
The timer pauses during a call. It does not expire an opening, cancel
an admission or withdraw a letter.

## From acceptance to insertion

The MCP response reports durable acceptance or a hold. Never resend a
held or indeterminate message on a timer. The service maintains at most
32 outstanding letters per destination and serializes dispatch at the
head. An explicit new request is distinct even when the text matches.

| Event | Coordinator decision |
| --- | --- |
| New queue delivery during work, a question or background activity | Accept for that opening's address. Wait for a live root `idle` with `background: []` and no intervening input. |
| Explicit Steer | Require negotiated native Steer IDs before mailbox acceptance. Require a fresh root user message, `running`, a known empty background and no older letter. Check the same turn again before the write. |
| Permission pause | Invalidate outstanding Steers. After `requires_action` returns to `running` on the same live input, accept new Steers. Idle, unknown and cancellation clear the input. |
| Reader rejoins a published opening | Recheck unclaimed queue heads for the recipient and for deliveries needing this sender's permission, even without a new state event. Keep the existing turn and grant. |
| Reply without a delivery mode | Select Steer only when the target opening supports native Steer IDs and has an eligible active turn with an empty queue. Otherwise queue. |
| User cancellation | Remember a hold. Idle and history cannot release it. Fresh user input can. An imported parent stop conveys no parent identity or authority. |
| A full-access recipient opens before the sender | Keep the letter pending. When a matching sender is published, recheck the waiting head even if the recipient stays idle. |
| Explicit permission refusal before dispatch | Runtime calls `Reject` once. Persist a terminal failure and advance the queue. This applies to queue and Steer. |
| Opening lost before dispatch | Unstarted queue input can wait for a new eligible opening at the same address. An expired Steer cannot become a prompt. |
| Loss after claiming a write | Retain uncertainty and block later input to that address. A late refusal cannot turn the first attempt into a retry. |

On a recovered stream without a peer grant, the coordinator receives
only two user events. Explicit cancellation records the hold immediately.
A later manual prompt needs a confirmed insertion on the same opening.
A manual Steer also needs its matching live echo. A late receipt from
before another stop, a refusal, a replay or a sibling's input cannot
release the hold. A delivery still in flight or of uncertain outcome
also blocks release. Published openings keep their ordered observation
of root updates.

`TryCommit` and `Reject` are mutually exclusive single-use decisions for
one callback. Runtime must check the actual sender, recipient and permission
boundary before admission. `TryCommit` rechecks the grant on both sides
of the durable claim. Runtime and the host must also validate the current
route and turn where they write the [input](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle).
Cancelling a wait for a tool reply must not send `session/cancel`.
The two-minute admission deadline ends at the write claim. Compaction
can delay a receipt or echo beyond it. Keep observing both on the same
opening until confirmation, revocation or shutdown.

The recipient can receive ordinary queued input while its sender is
closed. If delivery depends on the sender's access or a permission
request, resolve its exact saved endpoint first. `IsSender` binds that
decision to one live opening. The same root under another workspace
cannot receive the card or supply an approval. A closed opening cannot
decline a pending letter on behalf of its successor. A new matching
opening can make its own decision before the first claim.

A response ID and a matching **root user input** are both necessary to
confirm insertion. One text block or exact nonempty text chunks with an
optional initial empty header can account for the envelope. A same-text
human message with a different ID proves nothing. The coordinator keeps
root input IDs for freshness and comparison offsets for candidates. It
does not retain replay frames. Mark historical rows explicitly, including
a repeated replay on the same connection. Only an already recorded ID and
its exact body from a later successful opening can settle a missing echo.
No response ID means no automatic recovery of that attempt.

## Checks

`status` exposes counts in `_meta["gorynych/nativeSessions"]`. `pending`
counts waiting letters. `inFlight` includes admission and active workers.
`uncertain` counts unresolved attempts and signals storage failure. `held`
counts stopped addresses. `rejected` counts terminal refusals and expired
corrections observed in this service process. A change to the archive must
not itself authorize, restore or wake a peer.

`NativeCoordinatorTests` exercise the callbacks, durable state and failure
boundaries. `NativeProcessAutomaticPeers` starts actual `peers` subprocesses
on isolated pipes with scripted inputs. `NativeProcessCatalog` covers
ordinary service startup and optional coordination. Use the
[profile and archive rehearsal](native-archive-rehearsal.md) for a closed
copy. `NativeProcessZedCopyChecksTheSenderBeforeAskingForDelayedPermission`
uses a real durable queue with both scripted adapters. It checks reversed
reopening order, one-time approval, refusal and delivery with a closed
sender. It also checks that neither an ordinary nor an elevated replacement
workspace can act for the sender. The older [pilot pair](native-pilot-pair.md)
is a separate experiment with two explicitly attached clients.

## Repeat the two phases on Windows

Build `tests/Gorynych.Tests` in Release. From the repository root run

```powershell
python -B research/probes/windows/native_isolation.py --catalog
```

The probe creates two private service copies under `TestResults`. It
checks identical shared files, a successful WAL write in the control
and a missing SQLite dependency in the transport copy. It uses only
scripted adapters. No editor, profile, model or captured session is
required.

1. `catalog-transport.trx` checks both catalogs, workspace selection,
   archive, maintenance and restart without `e_sqlite3.dll`. The two
   editor bridges can share a cold launch. An unavailable provider
   must return an error so an editor will not accept an empty directory.
2. `automatic-peers.trx` uses the control copy with SQLite. It exercises
   in-service coordination, the MCP processes, exact root and workspace
   selection, permission, cancellation, queue and Steer. It also walks
   the complete synthetic archive from two ordinary bridge connections.

The queue tests include a letter accepted while its recipient is busy.
They restart the service with that turn still on its host and cancel
through the reattached editor. After another restart both peers can
reopen. The pending letter must follow a new manual input exactly once.
The tests also delay an insertion receipt across a second stop and
exercise a Steer that arrives after the original turn ends.

The second group checks a target that advertises steering without
`gorynych/steeringMessageId`. An explicit Steer fails before acceptance.
A reply without a delivery mode selects the queue. Neither case injects
anything into the active turn. The group also checks delayed and lost
Steer receipts. If the
service stays up, both MCP clients must remain usable while the adapter
is busy. Set `GORYNYCH_TEST_NATIVE_COMPACTION=1` to hold the Codex
fixture for 215 seconds. The default uses the same barrier briefly.

The crash cases stop only the isolated service before or after the first
reader sees the input. The original host finishes the turn. After a
restart, the editor bridge must replay the same input exactly once. Without
a receipt the coordinator marks one delivery uncertain, refuses a reply
to it and blocks more mail to that address. The reverse queue and direct
human input must still work.

A missing, repeated, failed or skipped case fails the check. Running the
same script without `--catalog` keeps the original pilot and external
mailbox checks.
