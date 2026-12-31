# Native sessions integration checklist (#207)

The review base is `a04c1a71`. The daily service at `50852d30` includes
that base. The local candidate also takes the remaining tests from
`00179bf1` for terminal reply races, delayed Steer and lost receipts.
Keep the earlier experimental storage and replay branches out of this
merge. Recheck ancestry and the bundle pins when the base moves.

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
