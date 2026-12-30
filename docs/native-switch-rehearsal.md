# Isolated switch and rollback rehearsal (#207)

The two paths under test are the ordinary journal-backed service and the
opt-in [session pilot](native-pilot.md) built from the same source by default.
The test does not install binaries, change a login, inspect user conversations
or exercise an installer downgrade. It runs only with a synthetic adapter.

## Sequence

1. Open two synthetic roots in the ordinary service through the stdio
   editor bridge. Check their replies, close the bridge, stop the service
   and verify that the host exited, the pipe is vacant and a clean marker
   exists. The native fixture and the service data live in separate folders.
2. Keep a third root on user hold with a pending letter and a previous
   uncertain delivery. Make an independent file copy of the closed
   service directory, including SQLite state and the journals. Compare
   every relative file name and SHA-256 digest.
3. Start the pilot with a different pipe and an empty service directory.
   Grant writes only on the two selected roots. Opening the existing
   fixture must preserve its bytes. Send one distinct prompt to each
   root. The adapter deliberately reuses the same message ID across the
   roots. Check that the histories grow only by appending, and that the
   pilot directory contains no coordination database or journal.
4. Close the bridge before shutdown. Confirm no surviving adapter host or
   new listener. Restore the backup to a third empty directory and compare
   it with the original before opening it. Keep the advanced native history.
5. Start the ordinary service on the restore and check both roots from
   the editor. Verify that only the two explicit prompts reached the
   adapter, the pending letter is still held, and the uncertain handoff
   is still marked for review. Compare the original and backup again.

```powershell
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativeProcessSwitchReturnsToAnIndependentBackup'
```

For the ordinary phases, `GORYNYCH_TEST_ORDINARY_EXE` can select an
isolated copy of a previous service binary. The pilot always uses the
current test build. On Windows we also checked a byte-for-byte copy of
`a04c1a71` from the installed package in both ordinary phases. Both
adapter profiles retained the two new turns and all 17 backup files
matched in each run. These checks cover the synthetic two-root exercise.
They do not measure outstanding work on the machine.

This check needs the regular SQLite-enabled build. The separate
[transport isolation test](native-mailbox-client.md#reproduction) removes
SQLite only from its private runtime copy.

## Before any real switch

Use a separate pilot pipe, service directory and launch configuration.
Close auto-reconnecting clients first. Check for unresolved agent work,
approval requests, holds, pending mail, assignment outcomes and reports.
Keep unresolved sessions off the writer list. Record the version and
location of the previous binaries and the launch configuration. After a
clean service and host exit, retain a verified, access-controlled backup
of the complete service directory. Keep harness data in its original
location. Never let both services own a writer for the same native root.

On return, account for the pilot's accepted inputs and any delivery still
awaiting evidence. Keep the pilot evidence separate from the old database.
Stop pilot clients, the coordinator, the service and its hosts. Check the
old data copy and the intended pipe before reopening. Verify both histories
and the state of holds and pending work before authorizing a new action.
An older service snapshot alone cannot establish that a recent input was
never inserted.
