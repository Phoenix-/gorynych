"""Run offline native transport and coordination checks using scripted adapters."""

import argparse
from collections import Counter
import filecmp
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET


REPO = Path(__file__).resolve().parents[3]
BUILD = Path("bin/Release/net10.0")
SERVICE = REPO / "src/Gorynych.Service" / BUILD
TESTS = REPO / "tests"
SERVICE_EXE = "Gorynych.Service.exe"
SQLITE = "e_sqlite3.dll"

# Select only the scripted cases. No installed agent or saved conversation
# is needed. A missing method or a skipped case must fail the probe.
TRANSPORT = {
    "NativeProcessCatalogRichInput": 3,
    "NativeProcessCatalogTargetedCancel": 4,
    "NativeProcessDiscoveryUsesOnlyExplicitReadOnlyRoots": 1,
    "NativeProcessDiscoveryNeedsTheCreatorsSuccessfulAnswer": 4,
    "NativeProcessDiscoveryDoesNotPublishAfterARejectedOpening": 2,
    "NativeProcessDiscoveryPassesTheAdapterPageAndItsExactCursor": 2,
    "NativeProcessDiscoveryClosesTheEarlierTabOnTheSameConnection": 2,
    "NativeProcessDiscoveryOverlappingOpensHaveIndependentPages": 2,
    "NativeProcessDiscoveryRestoresTheTwoTabsOnOneBridge": 4,
    "NativeProcessDiscoveryLatePageFailureOnlyBlocksTheUnprovenTab": 1,
    "NativeProcessDiscoveryCannotPromoteAnUnprovenRoot": 4,
    "NativeProcessDiscoveryCannotPromoteAChildToASelectedRoot": 3,
    "NativeProcessDiscoveryIdleTabBesideBusyTab": 2,
    "NativeProcessDiscoveryRestoresEachBackgroundWithoutOpeningAgain": 2,
    "NativeProcessDiscoveryRestoresEachBackgroundWithoutOpeningAgainStaggered": 2,
    "NativePilotSelectionIsExplicitAndVolatile": 1,
    "NativePilotOnlyVetoesPreviouslyListedIdsWithinBounds": 1,
    "NativePilotRechecksCapacityOnHostArrival": 2,
    "NativePilotRejoinsAQuestionAfterItsLastReaderLeaves": 6,
    "NativePilotRejoinKeepsTheAdaptersRestrictionAndRevokesKeys": 6,
    "NativeProcessPilotRejoinsAWorkingTabAfterItsLastReaderLeaves": 4,
    "NativeProcessPilotStartsEmptyAndRetainsClosedTabs": 4,
    "NativeProcessPilotBridgesShareOneRestart": 4,
    "NativeProcessPilotBridgesShareOneColdLaunch": 4,
    "NativeProcessPilotTwoWritersAndAViewer": 4,
    "NativeProcessPilotClosesIdleTabsWithoutCancellingAnActiveNeighbor": 4,
    "NativeProcessPilotLimitsCreationAndPreservesEarlierGrants": 2,
    "NativeProcessPilotRemembersExcludedIdsOnTheSurvivingHost": 2,
    "NativeProcessPilotReopensCreatedAndSelectedTabs": 4,
    "NativeProcessPilotRequiresItsHostAndSelection": 4,
    "NativeProcessPilotRetakesAQuestionOnACreatedTab": 4,
    "NativeProcessPilotCreationCannotClaimAChild": 2,
    "NativeProcessPilotRequiresOriginalSelectionBeforeDispatchingNew": 2,
    "NativeProcessPilotDistinguishesAChildAcrossTheCreationReply": 4,
    "NativeProcessPilotRetakesNeighborsOfABackgroundJob": 4,
    "NativeProcessPilotCreateAndContinueBesideExistingTabs": 4,
    "NativeProcessPilotAnswersSiblingWhileCreating": 2,
    "NativeProcessPilotNeedsTheCreatorsSuccessfulAnswer": 2,
    "NativeProcessPilotDoesNotPublishAnUnusableCreation": 2,
    "NativePilotSteerChecksTurnUnderTheAdapterWriter": 6,
    "NativePilotSteerRefetchWaitsForTheVisibleEndToReachTheConductor": 4,
    "NativePilotSteerCannotShareAnInputBetweenTwoCallers": 4,
    "NativePilotSteerReaderCanLeaveOnEitherSideOfTheAdapterReply": 4,
    "NativePilotSteerHonorsLateRestrictionFromCancelledReader": 2,
    "NativeProcessPilotSteerJoinsOnlyThisTurn": 4,
    "NativeProcessPilotSteerNeverInfersAnInsertion": 12,
    "NativeProcessPilotSteerWaitsForEveryTextChunk": 1,
    "NativeProcessPilotSteerSpansDiscardedPages": 2,
    "NativeProcessPilotSteerDoesNotReplayAfterServiceLoss": 4,
    "NativeProcessPilotSteerRestoresBothTabs": 4,
    "NativeProcessPilotSteerCannotBorrowThePilotGrant": 6,
    "NativeProcessPilotSteerReloadsAfterLosingALongBusyTab": 4,
    "NativePilotPeerPinsAreExplicitAndVolatile": 1,
    "NativePilotPeerRefreshRechecksIdleAtTheAdapterWriter": 6,
    "NativePilotPeerInputBetweenReservationAndAdapterWriteIsLive": 2,
    "NativePilotPeerWaitsForPublicationOnTheEarlierReader": 2,
    "NativePilotPeerCleansFailedUpstreamOpens": 2,
    "NativePilotPeerResetBindsToTheOrderedReply": 4,
    "NativeProcessPilotPeersRequireConfirmedIdleAfterReset": 4,
    "NativeProcessPilotPeersRequireReportedBackground": 6,
    "NativeProcessPilotPeersRequireFreshIdleBinding": 4,
    "NativeProcessPilotPeersRejectUnsignedOrMisaddressedServers": 2,
    "NativeProcessPilotPeersRequireOneDedicatedConnection": 2,
    "NativeProcessPilotPeersLeaveActiveTurnAlone": 2,
    "NativeProcessPilotPeersDisconnectWithoutInterruptingTheEditor": 4,
    "NativeProcessPilotPeersNeedFreshGrantsOnReturn": 4,
    "NativeProcessPilotPeersRequireFreshGrantsAfterClose": 2,
}
COORDINATION = {
    "NativeProcessMailboxSurvivesFreshRuntime": 6,
    "NativeProcessMailboxLosesOnlyTheWriter": 12,
    "NativeProcessCoordinationInputAndBridgeStaySeparate": 4,
    "NativeProcessMailboxRoutesAReplyAcrossRuntimes": 4,
    "NativeProcessMailboxReopensOnlyAnUnstartedHead": 4,
    "NativeProcessMailboxRejectsRelocationAndReaderRights": 2,
    "NativeProcessMailboxChecksTheLastWriteBoundary": 6,
    "NativeProcessMailboxRequiresFreshAuthorityAfterBusyOrStaleStore": 2,
    "NativeProcessMailboxRequiresFreshApprovalForACreatedTab": 4,
    "NativeProcessDelegationReturnsOneReportAcrossRestart": 2,
    "NativeProcessDelegationRechecksParentCancellation": 4,
    "NativeProcessDelegationRestartsWithoutReissuingAnAttempt": 20,
    "NativeProcessPeersPassOneAssignmentOverStdio": 2,
    "NativeProcessPeersWithEditorBridges": 2,
    "NativeProcessPeersWaitForInputAndRecoverLostReceipts": 2,
    "NativeProcessPeersWithdrawOnLaterCommandChange": 2,
    "NativeProcessPeersRecheckEachCreatorAtDispatch": 4,
    "NativeProcessMailboxSteerRequiresAnActiveTarget": 6,
    "NativeProcessMailboxSteerNeverGuessesAfterInterruption": 6,
    "NativeProcessMailboxSteerObserverRetiresWithTheTurn": 2,
    "NativeProcessPeersSteerTwoExistingRoots": 6,
    "NativeProcessPeersSteerDuringAnOpenTool": 2,
    "NativeProcessPilotPeersSteerTwoBoundRoots": 4,
    "NativeProcessPilotPeersSteerAfterResume": 2,
    "NativeProcessPilotPeersSteerOnOneHost": 2,
}


# The ordinary editor profile uses the same service executable for both
# phases. Catalog and archive must work without the coordinator's SQLite.
# The control copy retains SQLite for in-process coordination.
CATALOG = {
    "NativeProcessCatalogSettingsReachBothReaders": 2,
    "NativeProcessCatalogSettingsDuringTurn": 2,
    "NativeProcessCatalogSettingsRenameStoredAndOpen": 2,
    "NativeProcessCatalogBootsFromTwoOrdinaryBridges": 1,
    "NativeProcessCatalogScopesBothEditorsOnOnePipe": 1,
    "NativeProcessCatalogRefusesAnUnavailableProviderBeforeSync": 2,
    "NativeProcessCatalogOpensBeyondThePilotInventory": 2,
    "NativeProcessCatalogReportsAllPagesAndValidatesColdOpen": 2,
    "NativeProcessCatalogListsAlongsideAnotherWindowCreating": 2,
    "NativeProcessCatalogNeverRedirectsCollidingIdsAcrossProviders": 1,
    "NativeProcessCatalogCanStopAndStartWithoutCancelling": 2,
    "NativeProcessCatalogProtectsUnobservedReturningHost": 2,
    "NativeProcessCatalogKeepsArchiveAcrossPagesAndRestart": 2,
    "NativeProcessCatalogRestoresArchiveOnlyOnConfirmedInput": 2,
    "NativeProcessZedCopyReturningArchiveCanDetachAfterACurrentIdle": 2,
    "NativeProcessZedCopyStartsBothProvidersWithAnExistingArchive": 2,
}
AUTOMATIC = {
    "NativeProcessCatalogSettingsGuardPeerInput": 4,
    "NativeProcessCatalogKeepsTransportIndependentOfCoordination": 3,
    "NativeProcessCatalogKeepsOnePeerPerOpeningAndRotatesOnRestart": 2,
    "NativeProcessCatalogDoesNotSharePeerSelectionOrTakeUntrustedServers": 2,
    "NativeProcessCatalogWithholdsGrantAtUnconfirmedIdle": 4,
    "NativeProcessCatalogUsesTheEditorsTwoOpeningsForPeers": 2,
    "NativeProcessCatalogRoutesBetweenEditorsOnDifferentAdapters": 2,
    "NativeProcessCatalogKeepsMailOnHoldAcrossUserCancellation": 2,
    "NativeProcessCatalogKeepsReaderAcrossPerCallTokenUsage": 1,
    "NativeProcessCatalogKeepsPlansAcrossLiveAndReplay": 1,
    "NativeProcessCatalogRecoversWithPendingForm": 6,
    "NativeProcessCatalogRejoinDeliversWhileAsyncFormRemainsOpen": 1,
    "NativeProcessCatalogRejoinRequiresReturningSenderApproval": 2,
    "NativeProcessCatalogKeepsUserStopAfterBusyRetake": 4,
    "NativeProcessCatalogLateReceiptCannotReleaseANewerUserStop": 2,
    "NativeProcessCatalogRetakenStopNeedsAnAcceptedSteer": 4,
    "NativeProcessCatalogChecksSteerSupportBeforeAcceptance": 2,
    "NativeProcessCatalogKeepsBothToolsDuringDelayedSteer": 2,
    "NativeProcessCatalogIsolatesALostSteerReceiptAcrossServiceExit": 4,
    "NativeProcessCatalogChecksFullAccessForEachLetter": 2,
    "NativeProcessZedCopyProjectsBothCatalogsWithoutOpeningAnyRoot": 1,
    "NativeProcessZedCopyChecksTheSenderBeforeAskingForDelayedPermission": 10,
    "NativeProcessZedCopyDoesNotPublishDefaultsFromInterruptedFlags": 4,
    "NativeProcessAutomaticPeersCanTalkAcrossWorkspaces": 4,
    "NativeProcessAutomaticPeersAcceptQueueDuringAQuestionOrBackground": 4,
}


def sqlite_control(folder, env):
    probe = folder / "test.db"
    run = subprocess.run([folder / SERVICE_EXE, "--internal-sqlite-smoke", probe],
                         cwd=folder, env=env, capture_output=True, timeout=40,
                         creationflags=subprocess.CREATE_NO_WINDOW)
    output = run.stdout + run.stderr
    (folder / "control.log").write_bytes(output)
    if (folder / SQLITE).is_file():
        if run.returncode or b"WAL OK" not in output or not probe.is_file():
            raise SystemExit(f"SQLite control did not pass in {folder}")
    elif (run.returncode == 0 or b"DllNotFoundException" not in output
          or b"e_sqlite3" not in output or probe.exists()):
        raise SystemExit(f"Could not prove SQLite is unavailable in {folder}")


def service_pair(home, env):
    control, isolated = home / "control", home / "runtime"
    control.mkdir()
    isolated.mkdir()
    files = [SERVICE / SERVICE_EXE, SERVICE / "Gorynych.Service.deps.json",
             SERVICE / "Gorynych.Service.runtimeconfig.json", *SERVICE.glob("*.dll")]
    for src in files:
        shutil.copyfile(src, control / src.name)
        if src.name.lower() != SQLITE:
            target = isolated / src.name
            shutil.copyfile(src, target)
            if not filecmp.cmp(control / src.name, target, shallow=False):
                raise SystemExit(f"Build changed during copy of {src.name}")
    sqlite_control(control, env)
    sqlite_control(isolated, env)
    print(f"SQLite WAL passed in the control. The runtime lacks {SQLITE}.", flush=True)
    return isolated / SERVICE_EXE


def check(home, env, phase, methods):
    selection = "|".join(f"FullyQualifiedName~{name}" for name in methods)
    print(f"Running {phase}", flush=True)
    report = home / f"{phase}.trx"
    subprocess.run(["dotnet", "test", "--project", "tests/Gorynych.Tests", "-c", "Release",
                    "--no-build", "--filter", selection, "--report-trx",
                    "--report-trx-filename", report.name, "--results-directory", home],
                   check=True, cwd=REPO, env=env)
    verify_report(report, methods)


def verify_report(report, methods):
    results = ET.parse(report).findall(".//{*}UnitTestResult")
    names = {test.get("testName", "") for test in results if test.get("outcome") == "Passed"}
    passed = Counter(name.partition(" ")[0] for name in names)
    if len(names) != len(results) or passed != Counter(methods):
        raise SystemExit(f"Incomplete, duplicate or unexpected test cases in {report}")
    print(f"Verified {len(names)} distinct cases in {report.name}", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--catalog", action="store_true",
                        help="check the ordinary editor catalog and automatic peers instead of the isolated pilot")
    args = parser.parse_args()
    if os.name != "nt":
        raise SystemExit("Use the managed Windows Release build.")
    fake = TESTS / "Gorynych.FakeClaude" / BUILD / "Gorynych.FakeClaude.exe"
    writer = TESTS / "Gorynych.ReportHostProbe" / BUILD / "Gorynych.ReportHostProbe.exe"
    tests = TESTS / "Gorynych.Tests" / BUILD / "Gorynych.Tests.dll"
    for path in (SERVICE / SERVICE_EXE, SERVICE / SQLITE, fake, writer, tests):
        if not path.is_file():
            raise SystemExit(f"Missing {path}. Build tests/Gorynych.Tests in Release first.")

    results = REPO / "TestResults"
    results.mkdir(exist_ok=True)
    home = Path(tempfile.mkdtemp(prefix="native-isolation-", dir=results))
    print(f"Copies and reports in {home}", flush=True)
    env = dict(os.environ, GORYNYCH_TEST_REQUIRE_ISOLATION="1", GORYNYCH_TEST_FAKE_CLAUDE=str(fake),
               GORYNYCH_TEST_REPORT_HOST_PROBE=str(writer), DOTNET_PROCESSOR_COUNT="2")
    env.pop("GORYNYCH_LIVE", None)
    env["GORYNYCH_TEST_NATIVE_EXE"] = str(service_pair(home, env))
    if args.catalog:
        check(home, env, "catalog-transport", CATALOG)
        env["GORYNYCH_TEST_NATIVE_EXE"] = str(home / "control" / SERVICE_EXE)
        check(home, env, "automatic-peers", AUTOMATIC)
    else:
        check(home, env, "transport", TRANSPORT)
        check(home, env, "coordination", COORDINATION)


if __name__ == "__main__":
    main()
