# Manual handoff of two existing Codex threads on Windows (#207)

This trial uses the [native session pilot](native-pilot.md) and a
[foreground coordinator](native-pilot-pair.md). The operator chooses exactly
two existing Codex roots and their original working directories. The ACLs
on the private trial directory must restrict access to its owner. Keep its
backups, private Zed profile and mailbox out of source control. The previous
installation and native Codex storage stay in place. Pilot input is real
and remains in Codex history on return.

## Prepare while the original service is available

Record the current service identity, launch configuration and stop state.
Check pending work and the source of each explicit stop. Review any work
outside the pair before taking all adapters offline. Close unrelated
clients or agree a maintenance window with their users. Confirm that
nothing else writes to either Codex thread. The controller checks the
selected service, its clients and its hosts. It cannot certify the absence
of a separate Codex process opened independently of Gorynych.

Use the tested Windows builds of the original service, the standalone
pilot service, the entire published coordinator directory, the Codex ACP
entry, Python 3.11 or later, .NET 10 and the Zed build with ACP v2 enabled.
Check the full coordinator file manifest independently before staging.
Use the reviewed SHA-256 values for the paths below. The staged controller
pins the copied files, Python and Zed for the duration of this trial.

```powershell
python -B research/probes/windows/native_cutover_setup.py `
  --run $unusedPathUnderPrivateDirectory `
  --original $installedExe --original-pipe $originalPipe --original-data $originalData `
  --pid $servicePid --service $pilotExe --coordinator $pairExe `
  --entry $codexEntry --zed $zedExe `
  --old-sha $installedHash --service-sha $pilotHash --coord-sha $pairHash `
  --entry-sha $entryHash --zed-sha $zedHash `
  --root $first --cwd $firstWorkspace --root $second --cwd $secondWorkspace
```

Staging checks the Windows pipe owner, process creation time, executable,
data directory, current settings and active maintenance state. It takes
a [SQLite online backup](https://www.sqlite.org/backup.html) of the
coordination database for an initial review. A preview of the running
service can include files observed at different times. Only the complete
offline copy described below authorizes starting a pilot. Keep the
original data directory, coordinator mailbox, runtime and profile distinct.

## Operator steps

1. Let both agents finish. Save work and quit the original editor including
   its reconnecting bridges. Keep the original service running until the
   controller takes over. A client on the original service cannot supervise
   its own stop.
2. Run `Check.cmd` to see the client, approval and activity counts.
   It never starts a service. Run `Start-Pilot.cmd` from Explorer in a
   separate console. It repeats the checks. Keep this console open.
   The single-use plan applies to the recorded service generation.
3. The installed service's `stop --all` performs its own busy check.
   The controller waits for the recorded processes and pipe to disappear
   and verifies the maintenance stop. It copies the entire service
   directory to `backup`, including empty directories. It compares all
   names, sizes and SHA-256 digests on both sides, requires a clean
   marker, and runs the [offline review](native-switch-rehearsal.md#reviewing-a-stopped-copy).
   A hold, hidden root, ambiguous handoff, outstanding delivery, report or
   workspace mismatch blocks the selected pair. Open assignment cards
   with settled deliveries remain in the original store. No old letter,
   report, receipt or assignment is replayed into the pilot.
4. The controller starts the coordinator in `prepared` state, a fresh
   private service and a separate, stateless Zed profile. Choose
   **Stay in Restricted Mode**. Under **Gorynych 207**, open both saved
   threads and verify the workspace and recent history in each one.
   Keep both open. In the console, `status` must show both views.
5. Enter `attach`. A successful reply reports `bound`. Enter `enable`
   only after confirming the pair. Wait for `ready`. These steps grant
   the two active peer connections and ordinary user input. Neither
   command sends a prompt. Test one explicit message and a linked reply
   before doing other work. Check ordinary input and Steer separately.
6. To return, finish or explicitly resolve work first. Inspect `status`
   for two idle roots, each with zero background items. Pending, in-flight
   and uncertain counts must all be zero. Enter `back` before closing
   the controller. It stops admissions, checks editor receipts, revokes
   the grants, waits for clients and shuts down the private service.
   It waits for the observed hosts and descendants, blocks stale pilot
   launches and verifies the old directory and backup again. It then
   uses the original `start --all`. Wait for the confirmation, close
   the private editor and reopen the normal one. Verify both histories
   and any holds before the next input. A previous journal can catch up
   after its initial replay marker.

## What happens on failure

If either history fails to open, use `back` before enabling. An editor
launch error before enable can return through the same checks. A local
refusal before any stop leaves the running installation alone. If the
original service or a binary changes, prepare a new plan after review.

Once an enable attempt is recorded, losing the reply or closing the
console cannot prove that the private mailbox is empty. Preserve all
trial data and inspect the service and mailbox before any new writer
starts. Never resend an input just because a response was lost. A
cancelled recipient can have a hold even after it becomes idle.
The private coordinator records it for the operator. Old storage has
no knowledge of a new hold.

`Return.cmd` can finish a verified shutdown after the private readers
were released or recover a guarded stop before any pilot launch.
It cannot override active clients, missing evidence or a changed
backup. Do not remove the maintenance marker by hand.

## First working pair

Two existing Codex threads from different workspaces opened in the
private Zed profile. Both editor clients observed complete root replay
and successful responses. A single Codex host held both roots. The
operator verified user Steer. A queued letter woke the other thread,
which replied into the current turn through Steer. The two delivery
records had opposite addresses, distinct native input IDs, a matching
reply link and no uncertain handoff. No additional confirmation message
was needed. Keep this evidence separate from long-term lifecycle tests
and any later return to the original installation.

### Diagnostics written while the original service is stopped

The native harness can start its configured `Gorynych.Outside` shim
even inside Gorynych. The shim detects the service ancestor and exposes
no tools. Its default log still belongs to the original installation.
Four startup records were appended there during the first handoff. The
earlier byte-for-byte comparison would have refused to start the previous
service after retiring the pilot. The live comparison checked all other
files and the original log prefix. The return itself was rehearsed on
isolated copies.

Keep the offline backup and its manifest exact. Before boot the whole
source must still match. Only after a verified retirement may the
original contain additional complete `logs/outside-yyyyMMdd.log` records.
Check the entire original prefix, date, time interval, pipe, workspace,
Codex and Node ancestry, host PID and no-tools verdict. A close record
requires a matching startup in this interval. A midnight rollover can
create the next daily file. Recheck all current sizes and hashes before
starting the original service. Keep the appended bytes in place and
record their counts and final file hashes in `returned.json`.

A controller already running the first build cannot adopt this check in
memory. For that specific handoff, `stage_checked_return(trial)` in
`native_cutover_setup.py` stages a separate `Return-Checked.cmd` while
the original pilot host and both readers are present. It pins the
running host generation, existing plan, backup manifest, controller
evidence and copied programs. It does not stop or start a service.

For that build only, use `back` first. If the old check reports
`Backup content changed` or `Backup membership changed`, allow the
controller to exit and use the separately prepared `Return-Checked.cmd`.
It requires a completed shutdown, verifies the same host and all other
return checks and cannot retire a running pilot. A refusal requires
review. Keep all data and never edit a manifest or truncate a log.

## What the tests cover

The editor wrapper passes [ACP v2 stdio](https://agentclientprotocol.com/protocol/v2/transports)
through the standard service bridge. It requires the selected address,
workspace, replay from the beginning, the root replay marker, a successful
matching response and explicit idle with an empty background before
operator approval. The editor receives no coordinator pins. Per-reader
evidence contains process identities, state and counts. Message bodies
and tool arguments stay out of these files. The gate refuses session
creation and old idempotency keys.

For an isolated test run, point `GORYNYCH_CUTOVER_LAB` at a disposable
build directory containing the previous service in `ordinary`, the
standalone service in `pilot`, the published coordinator in
`coord-e7750c0e` and `Gorynych.FakeClaude.exe` in `fake`. The latter
emulates Codex ACP with synthetic data. The tests create separate
sibling directories, never a desktop window.

```powershell
python -B -m unittest discover -s research/probes/windows -p 'test_native_*.py' -v
```

On Windows the 28 review and controller tests and nine process cases
passed with the previous service from `a04c1a71`, pilot from `c4ef6819`
and coordinator from `e7750c0e`. The packaged round trip used two
different workspaces, two prompts and zero cancellations. Both readers
saw the two new replies after return. A second full read also matched
the original text and new message IDs. The other cases include an
altered backup, a prior stop, refusal of an incomplete opening, an
editor launch failure and the absence of an enable reply. Two cases
covered Outside diagnostics and a separate controller exiting before
a checked return. These cases used a scripted ACP client.
