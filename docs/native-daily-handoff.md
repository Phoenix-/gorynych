# Moving from the two-tab operator pilot to native sessions

This Windows handoff targets one reviewed installation of the local
[native session runtime](native-sessions.md). An operator can start it
after both current agent turns have finished. It preserves the installed
path, the existing logon task, both provider names, the editor settings
and the native profiles. Once switched, the normal Zed shortcut and its
existing `acp --agent` commands are sufficient. Starting the machine or
opening two editors does not require the pilot console or a second ACP
reader per conversation.

## Scope of the transition

* Serve the interactive Codex and Claude catalogs. A missing provider,
  including OMP, refuses initialization. An editor must never reconcile
  such a failure as a successful empty directory. Other providers,
  remote rows and the AHP endpoint are outside this first native setup.
* Keep all native history in its harness. The application stores a small
  archive overlay, a peer mailbox and explicit stops. It can communicate
  between published local roots that have the current access. An open
  directory page does not itself activate a session. See
  [coordination](native-automatic-coordination.md).
* Preserve the old service data in full. Seed only the reviewed archive
  flags and stop markers with [the offline rehearsal](native-archive-rehearsal.md).
  The previous task graph, receipt keys, old inbox and report obligations
  remain in the original copy. Never resubmit the operator pilot's mail.
  A reply to a message from another mailbox can fail.
* Keep the ACP v2 subagent tree for harness subagents. The separate
  interactive parent relationship and its authority are deferred.
  Do not confer parent privileges by importing a matching root ID.

## Preparation

All scripts below are in `research/probes/windows`. Use Python 3.13 or
newer on Windows and fresh, private absolute output paths. The scripts
reject overlapping copies and reparse points. They do not install a
task, modify editor preferences or agent configuration, or enter a
model prompt. Preserve the private review files outside version control.

1. Publish the exact Service revision for `win-x64` with
   `-p:PublishAot=true -p:RequireAdapterBundle=true`. Run the SQLite
   smoke test, process tests and the normal Release suite separately.
2. Run `native_daily_stage.py` with the installed package, AOT directory,
   approved Claude adapter build, full commit, executable digest and
   fresh output. The release slot stays byte-identical. An independent
   slot carries the approved Claude Steer modules and their dependencies.
   The new package includes a file-by-file manifest.
3. Run `native_daily_catalog.py` against that package with the rehearsed
   seed and a previously verified catalog. Two ordinary ACP bridges
   share an isolated endpoint. This check issues only initialization
   and listing requests to the adapters. It checks every page, explicit
   archive flags and provider scope, progress through empty cursors when present,
   previous membership, the missing-provider refusal and the automatic
   coordinator. It writes session ID digests and counts. Keep its temporary
   data separate from all installation inputs.
4. Review the current installation, installer manifest, executable,
   service settings, editor executable and settings and the catalog
   summary by SHA-256. Supply the individual digests in a private
   `--reviewed` JSON file using `oldInstall` (the `folder_hash` over
   `folder_index`), `manifest`, `service`, `oldSettings`, `zed`,
   `editorSettings`, `report`, and the Windows `machine` name.
5. The supplied `--pilot-proof` is specific to the old operator whose
   private coordinator lost one insertion response during compaction.
   It pins the old plan and return package, the closed mailbox image,
   the confirmed count, one outstanding message and its parent, the
   recipient and the complete ACP input envelope digest. Require one
   exact user-role event in that recipient's native rollout. This is
   evidence for the operator. Never synthesize an ACK or mutate the
   source database. Any other unresolved mail needs a separate review.
6. Run `native_daily_prepare.py` with these two files, `--package`,
   `--catalog`, a fresh `--name daily-...` and any individually
   approved `--keep-local <provider> <uppercase SHA-256>` pairs.
   It snapshots the closed main Zed channel including WAL, verifies
   both import mirrors and retains only exact missing cards as local
   entries in the replacement copy. An unexpected removal or archive
   discrepancy blocks staging. The output under
   `%LOCALAPPDATA%\GorynychDaily207` contains a separate complete copy
   of the original program, an editor settings backup, incoming folders,
   offline tools, the plan and the operator commands. The existing
   frozen service backup and the private pilot directory remain required.

## Operator steps

Keep the original pilot operator console open through the first checks.
Do not start a second editor or type new prompts during the switch.
Use the command files from the same private handoff directory.

1. `Check-Daily.cmd` verifies inputs without draining either agent. A
   successful file check does not imply the running turns are idle.
2. Leave both private pilot tabs attached. Wait for both turns,
   approvals and background work to finish. Run `Start-Daily.cmd`
   outside the agent tree. The tool checks the live pipe owner and
   process generations, the connected readers, replay boundaries, every
   foreground and background state, editor input counters and preserved
   mailbox. Only type `SWITCH` when prompted. The command then closes
   admission and checks again.
3. When instructed, close the private pilot Zed and press Ctrl+C once
   in the original `pilot>` console. Press Enter in the new launcher.
   It verifies clean detachment, closes the idle test service and
   prevents the old bridges from starting another one. It verifies
   the complete old service tree against the frozen backup, including
   the constrained Outside diagnostics check. It requires the main
   editor to be closed before transferring folders.
4. The old program moves first and the incoming program last. All six
   same-volume moves check directory identities. No program at the
   logon path can start between the two data directories. Afterward,
   two scoped ACP clients open the ordinary endpoint and check a cold
   launch, the complete catalog and the coordinator without sending
   prompts. Wait for the confirmation before using the usual Zed
   shortcut. The receipt is `verified.json`.
5. Open both previous topics and check a normal input and Steer. Check
   a linked peer reply with the other agent during real work. Verify a
   fresh topic, another workspace, archived visibility and restoration,
   and a later normal logon. These desktop and live-model checks require
   the new installation to be active.

## Editor memory during daily use

Run the following command from a Windows checkout with the installed service already running.
It queries status twice around one process sample. It cannot start a service, open a conversation
or send a prompt. Replace the pipe name if the installed endpoint differs.

```powershell
python -I -B research/probes/windows/native_daily_memory.py --pipe "gorynych-acp-$env:USERNAME"
```

Record a sample after opening both long topics, after closing one, and after reopening it.
Check process IDs and start times so that a process restart is visible. `editorVersionOnDisk`
identifies the installed file. After an update confirm the new process before attributing
any change to that build. Compare the editor's
`privateBytes` with `commitHeadroomBytes` for the whole machine. The working set reflects
resident pages and can shrink while commit stays high. Shared pages can be resident in
several processes. The utility reports individual working sets without adding them.
It groups installed service helpers, current hosts, direct Node adapters and their immediate
harness children. It ignores tools started by a harness and exports no command lines or chat text.
A changing service or host set calls for a new sample.

On the first Windows desktop with both existing Codex topics, Zed 1.33.0-gorynych.2
held over 62 GiB of private memory. A local comparison fed 27,548 recorded command
outputs to the editor's ANSI processor. The original processor requested a 2 MiB
synchronized update buffer for each output, even though no output entered that mode.
The [fork fix](https://github.com/Phoenix-/zed/commit/f16664ae5ff2a41f2e2c89f68ff976b7d30ae968)
shipped in [1.33.0-gorynych.3](https://github.com/Phoenix-/zed/actions/runs/52849141853)
and removed all 27,548 of these allocations. The recorded event digests matched in 431 batches.
Retaining just the updated processors in the test took about 13 MiB. The terminal grids,
other views and editor caches require a separate measurement in the running editor.

## Recovery

If a check fails, keep every directory and the diagnostic. Do not retry
an input whose acceptance is unknown. A decline before admission leaves
the pilot running. An interrupted admission requires the same idle pair
or a review of their recorded final state. A failed transfer attempts to
reverse completed moves before service launch. A fully installed candidate
with an interrupted startup check can use `Verify.cmd` after closing Zed.
Neither a failed launch nor an ambiguous delivery automatically starts a
different writer.

After the pilot is retired, `Return.cmd` verifies the old source and
its stop marker, checks for active work, clients and unresolved peer
deliveries and stops only the verified candidate. It can resume after
partial folder moves. It preserves newer editor changes by keeping the
new channel when its files have changed after activation. It preserves
both sets of service data, restores the prior program and data and
uses the previous checked startup. This restores the original service
at the normal endpoint. It does not restart the two-tab pilot or merge
its inbox. Keep the pilot and backup directories until the transition
has been reviewed.

Run each group in a fresh shell. Start without any lab variables.

* Offline tests use `python -B -m unittest discover -s research/probes/windows -p "test_native*.py"`.
* For the original cutover use only `GORYNYCH_CUTOVER_LAB`, pointing
  to an isolated Windows build tree with `ordinary`, `pilot`, `fake` and
  `coord-e7750c0e` test packages. Run the same command with the pattern
  `test_native_cutover_process.py`. The original operator's preflight
  rejects any `GORYNYCH_TEST_*` environment variable.
* For the daily rehearsal set `GORYNYCH_CUTOVER_LAB` to the same build
  tree and `GORYNYCH_TEST_DAILY_AOT` to the new standalone AOT service.
  Use the pattern `test_native_daily*.py`.

The `test_native_daily_process.py` cases clone that tree, use fresh pipes
and two fake providers, and exercise both rollback outcomes. They
substitute the desktop, logon task check and console confirmation.

One case starts two ordinary `acp` clients in different workspaces with
two foreground turns. It sends a correction in each direction and checks
two linked replies during the next two turns. It then closes the clients,
stops only the private service and opens both topics again using the
regular bridge. Both histories must match. A reply to a letter accepted
before restart has to start one queued turn on its original route. The
test then restores the previous service without replaying any letter.

Set `GORYNYCH_TEST_DAILY_FAULT=1` for the additional two-minute
rehearsal. It uses the current Release fake adapter, a real private pilot
mailbox, two tool clients and an editor bridge. The adapter holds a
linked Steer until the old coordinator expires. The bridge receives
the actual envelope after expiry. Only the native rollout container is
synthetic. The test verifies the operator fence, retirement, repeated
inspection after retirement, the daily startup and the return. The old
ledger must remain byte-identical with one missing receipt and there
must be no additional adapter input or cancellation.

Even when the replacement service is already down, the return path
checks a separate copy of the coordinator database and WAL. No test
uses the installed pipe for stop or startup.
