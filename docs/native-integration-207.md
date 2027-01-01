# Native sessions integration checklist (#207)

## Scope of the proposed merge

The review base is `a04c1a71`. Recheck ancestry and bundle pins when the
base moves. The candidate adds an opt-in local runtime for hosted Codex
and Claude over ACP v2. Keep the existing default and leave the earlier
experimental storage and replay branches out of this merge.

The legacy runtime is frozen. Keep it as the default during the transition
and direct new development to the native runtime. Changing the default
and retiring the legacy path are separate decisions.

[Issue #207](https://github.com/Phoenix-/gorynych/issues/207) originally
proposed changing the journal schema, migrating stored turns and projecting
them to v1. The [target design](ideal-architecture.md) gives native history
to the harness. The new path streams that history and keeps bounded replay
data for connected readers. The coordinator persists its own delivery
obligations. There is no conversion of the legacy journal here. Keep the
issue open until the legacy scope is explicitly resolved.

| Area | What to verify in the opt-in path | Limit |
| --- | --- | --- |
| Discovery and history | Page each provider, restore by native ID before listing, stream a long history and fail closed on gaps. | No history beyond what the adapter can replay. Local archive flags cannot create a session. |
| Editor | New and existing threads, text, images, embedded context, slash commands, Model, Effort, permissions, titles and scoped cancellation. | Respect negotiated capabilities and the host generation. No audio, deletion or arbitrary client MCP servers. |
| Input | Match insertion ID to echo. Steer targets the current foreground interval. | The daily bridge does not accept idempotency keys. Never retry an ambiguous submission. Key delegation remains an isolated experiment. |
| Peer communication | List published local roots, queue, Steer, reply, hold on cancellation and check permission before dispatch. | Discovery confers no rights. A queued letter can wait for a writable reopening. No automatic launch of an offline recipient. |
| Lifecycle | Retain active work through service restart, reject unsafe stop and release idle harnesses. | A surviving host can have older capabilities. A long busy tab may need a fresh opening after the turn ends. |
| Other clients and adapters | Run the existing suite with the original defaults. | Native sessions require ACP v2 on both sides. AHP, v1, remote routing and additional providers remain separate work. |

The everyday Zed profile reopened the two existing Codex threads and
exchanged a linked message. The operator also confirmed the setting
controls after reloading onto a current host with `dacb70e7`. These
observations do not establish hands-free recovery on the next upgrade.

## Before changing the default

* Run the [package check](native-sessions.md#checking-the-packaged-adapters)
  on every distribution. The pinned Claude release
  [0.120.1-gorynych.1](https://github.com/Phoenix-/claude-agent-acp/releases/tag/v0.120.1-gorynych.1)
  includes confirmed Steer IDs. Exercise both providers without machine-specific
  overrides. Check editor Steer and a linked peer reply on an active turn.
* Repeat a normal logon and an upgrade with a current bridge on both
  sides of the restart. Check long busy tabs, all pending questions,
  retained work and idle recovery without manual Reload Agent. Compare
  input IDs and verify no duplicate prompt or cancel.
* Complete the [daily checks](native-pilot-todo.md) and agree on the
  supported provider and client set. Decide separately how to support
  legacy history, delegation, reports and interactive parent links.
  Keep a verified return path until those decisions are made.

## Review and verification

1. Review [catalog and startup](native-sessions.md) separately from the
   [stream](native-streaming.md) and [input](native-steering.md).
   Keep native sessions opt-in. With `noPeers` enabled, catalog, archive,
   replay, input and guarded shutdown must work without coordinator storage.
2. Review [automatic coordination](native-automatic-coordination.md)
   separately. Publication needs a writable opening. Check hold, explicit
   approval, lifetime of grants, lost receipts and restart. An uncertain
   delivery must remain visible and must never trigger automatic resend.
   Review the pilot and probe projects as test infrastructure, including
   the service's friend assembly declaration for PilotPair.
3. For each adapter bump, compare the emitted updates with
   `NativeTranscript.Project`, `ValidatePatch`, `Snapshot` and
   `V2ClientProjection`. Exercise live, replay and late join. Distinguish
   advisory data from durable entities and state transitions. Unknown
   plan variants keep their identity. A missing marker, a malformed
   entity or an unsupported history rewrite must block publication.
4. Build and test Release on Windows and Linux. Run
   `python research/probes/windows/native_isolation.py --catalog` on
   Windows. Recheck the bundled win-x64 Native AOT executable against both
   adapters, including forms, long histories and the idle timer. Compare
   skipped cases and inspect any missing expected test by name.
5. Before promotion, rehearse upgrade and rollback on a private copy.
   Check a cold editor start, idle unload, service restart with a surviving
   host and subsequent full reopen. Preserve the prior program and data.
   See the [handoff](native-daily-handoff.md). A push to main can publish
   a nightly. Keep publication separate from local verification.

## Regression scenarios for promotion

For an upgrade from a host predating ordered configuration, set
`GORYNYCH_TEST_CATALOG_PREVIOUS_EXE` to that Native AOT executable,
`GORYNYCH_TEST_NATIVE_EXE` to the candidate and
`GORYNYCH_TEST_LEGACY_SETTINGS=1`. Run
`NativeProcessCatalogReopensWithAnAsyncForm`. The two restart cases must
reject a mode change before the adapter, keep the question answerable
and accept the next ordinary prompt.

Run `NativeProcessCatalogSettings` on both providers. Check typed defaults
immediately after creation or resume, a second reader joining after a
change, live updates, refusals, and stored and open titles. With peers
enabled, change the recipient's permission through the editor, decline the
approval and check that no prompt reached the adapter. Restore ordinary
access and verify exactly one delivery. Repeat with Steer on a running
turn. Setting changes and refusals must leave the original turn active
until the editor explicitly cancels it.

Run `NativeProcessCatalogChecksSteerSupportBeforeAcceptance` with an
adapter advertising Steer without confirmed IDs. An explicit Steer must
fail before acceptance. A reply with no delivery preference must wait
for idle and appear once as a queued input.

Exercise `NativeProcessCatalogRecoversWithPendingForm`,
`NativeProcessCatalogRejoinDeliversWhileAsyncFormRemainsOpen`,
`ReaderReturnWakesUnclaimedHeadWithoutAnotherState` and
`SteerAfterPermissionRequiresTheSameLiveTurn` alongside the ordinary
idle and authorization checks.

* **Recovery with a pending form.** Run the failed-reader case with an async form
  on a second root sharing the host. Lose the first reader while running,
  wait for confirmed idle and empty background on its root, then reopen.
  Also try a form on the affected root. Inspect the host-wide request
  count in `RefreshReturningWorkAsync` and the feed's `UnobservedUse`.
  Preserve blocking permission checks and reject stale or ambiguous idle.
* **Reader returns without a new state event.** Keep a short idle stream
  attached through an async form, disconnect the last reader, enqueue one
  letter, wait for pending with no attempt in flight and rejoin. Check
  `PublishAutomatic`, `BorrowNativeReader` and the delivery wake condition
  on the same grant and revision. Expect exactly one insertion without a
  manual prompt. Repeat with the sender absent during approval.
* **Steer after a question.** Drive one user input through running,
  requires_action and running with empty background on the same interval.
  Check the coordinator's input flag and default reply selection against
  the host interval. A resumed turn may accept a fresh Steer. Reject a
  stale Steer across idle, unknown, a different interval or a new opening.

## Deferred work

Track interactive parent and child relationships separately from native
ACP subagents. Review the AHP model, editor projection and permissions
before importing old relationships. Retain the old assignment records for
a later migration decision. Avoid deriving authority or delivery status
from a catalog entry or a display relationship.
