# Upstream session read: read-only opens and catch-up from a cursor

Status: plan (December 2026). Applies to the upstream adapters `claude-acp` (Claude Agent ACP
0.117.1, ACP v1 here) and `codex-acp` (Codex ACP 2.15.0, ACP v2 here). It closes F11 of
[harness-support.md](harness-support.md) and improves F3 for both.

## What upstream gives

Both adapters serve `_session/read` and advertise it as `_meta.sessionRead.supported: true` in the
`initialize` response (Claude: `docs/session-read.md`; Codex: `docs/session-read.md` and
`docs/session-cursors.md` in their repositories).

- A read replays a stored session as ordinary `session/update`s **without opening it**: no writer
  lock, no Claude Code process, no MCP servers. It works on a session that another process holds.
- `replayFrom: {"type": "start"}` replays everything and answers `{cursorId}` (or `{}` when the
  history has no anchor yet). `replayFrom: {"type": "cursor", "cursorId"}` replays only what
  follows; an unchanged session answers the same ID cheaply (the adapters check file identity and
  the newest item before rendering). On v2 a `replay_complete` ends the replay, and a
  `session_info_update` with the current title follows it even when the cursor stays.
- `-32602` with `data.reason: "invalid_cursor"` means the prefix changed (rewind, compaction, a
  rewritten tool call): read from `start` and replace. Updates of a failed or cancelled read are
  discarded; the last committed cursor stays.
- A read of a session open on the same connection fails with `-32600`, `session_already_open`.
- On v1 a client gets cursors only after declaring `clientCapabilities.session.cursors: {}`; v2
  always gets them. A cursor survives an adapter restart with the same protocol version, client
  capabilities, working directory and adapter version; otherwise it is `invalid_cursor`.
- Claude: by default a read renders every recorded subagent; `filters.subagents: "status"` sends
  only their status. Codex refuses a child session ID and replays children with the parent.

## What Gorynych has

- The conductor's read-only sessions ([adapter-contract.md §4](adapter-contract.md#4-opening-a-session-that-is-not-loaded),
  [service-protocol.md](service-protocol.md#read-only-sessions)): an open answered with
  `gorynych/interactivity: "read-only"`, its reason and `gorynych/openElsewhere`; a
  `session_info_update` that turns it back to `"full"`; `RetakeAsync`, which opens the session
  again before a turn and refuses the turn in words while it stays read-only. Zed turns the input
  off for a read-only session, so the `"full"` signal is what gives it back.
- Since #146 an upstream open of a held session is refused (`thread_active_writer`), with the
  holder named by `UpstreamWriterRefusal`. Nothing is shown.
- F3 for upstream adapters is a buffered `session/load` (v1) or `session/resume` with a replay
  (v2) on every open, aligned with the journal by ID. It is correct but linear in the history.
- The retired native Codex adapter already did the read-only open, with `CodexThreadHolders`
  (`src/Gorynych.Adapters.Codex`) naming the holder from Codex's writer lock without taking it.

## Stage 1: read-only open of a held session (F11)

In the upstream adapter layer (`UpstreamAcp`/`UpstreamV2Adapter` and the host that runs them), not
in the conductor: the conductor already speaks the read-only contract.

1. **Capabilities.** Offer `clientCapabilities.session.cursors: {}` in the v1 initialize
   request for `claude-acp` and `codex-acp`, including a v2 offer that can fall back to v1.
   Enable `_session/read` only when the initialize reply advertises `sessionRead.supported`.
   The proxy takes the read cursor from the response and drops `cursor_update` notifications
   from reads, native load replay, and live turns before they reach the conductor.
2. **Open.** When `session/load` / `session/resume` fails with `thread_active_writer` and the
   upstream advertises `sessionRead`, run `_session/read` with `replayFrom: start` instead, pass
   its updates through the same projection as a load's replay, and answer the open with
   `gorynych/interactivity: "read-only"`, a reason for a person, and `gorynych/openElsewhere`
   from `UpstreamWriterRefusal.Holder`. Keep the returned cursor in memory for the session. Claude
   reads with `filters.subagents: "status"` where it is offered, as live subagents are not ours
   to render in full on every poll. A failed reopen keeps the current reader and its cursor.
   Without `sessionRead`, keep today's refusal.
3. **Follow.** While a client has the session open read-only, poll `_session/read` with the cursor
   (every few seconds; the quiet path is cheap) and send the new updates as live ones. Stage them
   until the read's response. Each read has a 15-second deadline. Closing or reopening the
   session cancels its pending poll with `$/cancel_request` without waiting on other sessions.
   Reopen waits for the cancelled read's response to keep the two replays separate. An
   unresponsive adapter fails the open after the read deadline. On `invalid_cursor`, stop
   following until a reopen or the holder's release triggers a full read. Drop v2
   `replay_complete` from what reaches the conductor and apply the trailing title.
4. **Writable again.** The session stays read-only until its holder lets go. A holder probe that
   reads native state only, failing open:
   - Codex: `CodexThreadHolders` (moved to a shared place) on `thread-writer-locks/<id>.lock`;
   - Claude: Claude Code's live registry `<config>/sessions/<pid>.json`, with the liveness rules
     the adapter documents (pid alive, matching `procStart`, no foreign `pidDomain`), skipping
     the processes of our own adapter.
   When the probe says free, stop polling and signal full interactivity. The proxy advertises
   `gorynych/catchUp` and gives the conductor an opaque history mark for the last published
   batch. The conductor calls `_gorynych/catch_up`, and the proxy reads from its matching cursor
   before the conductor publishes full interactivity to clients. A release reported during
   the first import waits for the route to open and the initial replay to finish. The native
   cursor stays in the proxy.
   If a cursor expired, the proxy reads from the start and the conductor aligns the whole replay.
   A failed catch-up leaves input disabled and the conductor retries while the same reader is open.
   The next turn retakes the session (`RetakeAsync`) through a native writable open.
   When the probe knows nothing (another OS or an unreadable or partial registry record),
   the session stays read-only and the person's next try retakes it: a prompt
   attempt is still possible from peers, and Zed users can reopen the thread.
5. **List flag (optional).** With the same probe, mark held sessions in `session/list` with
   `gorynych/openElsewhere` and read-only interactivity.
6. **Docs and checks.** `adapter-contract.md` §4 (the upstream paragraph), `harness-support.md`
   F11 rows, a fake-adapter test per protocol version (held open → read-only with replay; poll
   delta; `invalid_cursor`; release → full → retake), then a live check: hold a session in the
   Claude CLI and in the Codex app, open it in Zed, make a turn there, see it arrive, close the
   holder, type in Zed.

## Stage 2: catch-up from a cursor (F3)

The implemented [progressive open](service-protocol.md#progressive-opening) uses
a one-shot read from the start and retains the native replay to cover concurrent
changes. The persistent cursor optimization below remains a proposal.

After stage 1, and only if a long history makes opens slow enough to matter (measure first).

- Persist the last committed read cursor with the session record (SQLite `sessions`), together
  with the adapter version, protocol version and cwd it was taken with.
- At an open, read from the cursor first, append the delta through `HistoryCatchUp` as
  `Replayed.AfterMark`, then open without a replay (v2 `session/resume` without `replayFrom`; v1
  `session/resume` where the adapter offers it, else the current buffered `session/load`).
  `invalid_cursor` or `{}` falls back to today's aligned full replay.
- The race: a turn finished by another process between the read and the open. The open fails
  with `thread_active_writer` while that process holds the session, so only a holder that exits
  in that window can slip a turn past; read once more after the open is accepted on a separate
  read path, or document the window.

## Not in scope

- Child (subagent) reads beyond status: native subagents stay as the adapters render them.
- Taking a held session by force, or any change to the harnesses' own configuration.
