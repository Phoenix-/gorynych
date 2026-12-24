# Service storage: SQLite migration

Status: sessions, mailbox, report index and UI metadata use SQLite with a live cutover per domain. The [Native AOT probe](../research/sqlite-aot-probe.md) tested SQLite 3.55.0 on Windows x64, Linux x64 and macOS arm64.

The observed mailbox.json is 4.8 MB / 1,734 entries on one machine and 14 MB on the other, with 3–4 whole-file rewrites per message. sessions.json has 570 records; 69% of its bytes are spawn operations. Journals occupy 730 MB; their storage is a separate task.

## Build

Vendor SQLite 3.55.0's official amalgamation in `third_party/sqlite/`: `sqlite3.c`, `sqlite3.h`, version, upstream archive URL and SHA3-256 hashes for the archive and both files. An update script downloads a specified official archive, verifies its independently recorded upstream SHA3-256 before extraction, extracts only the expected files and checks their version. SQLite updates are reviewed source changes. Builds use the vendored files, never a network download, and retain relevant notices.

An MSBuild target in the service project compiles the source for the target RID into a static `.lib` with cl/lib on Windows and `.a` with cc/ar on Linux/macOS. `NativeLibrary` and `DirectPInvoke` link `e_sqlite3` into the Native AOT service. Plain local `dotnet publish -p:PublishAot=true` must work with the Native AOT toolchain, without CI-only preparation. Use configuration/RID-specific intermediates, correct incremental inputs, compatible CRT and SDK deployment target (macOS 12.0 in the probe); reject unsupported cross-compilation rather than using a host library.

Managed builds and `dotnet test` use the same source and flags to build a shared `e_sqlite3`. Copy it transitively to service, host and test outputs in the native loader's expected name and RID layout. Explicit provider initialization uses this library. Native AOT links the static library; neither path silently uses system SQLite or another bundled SQLite. Test managed service and host startup as well as Native AOT on all three platforms.

Compile with `SQLITE_THREADSAFE=1` for serialized SQLite, and `SQLITE_DEFAULT_SYNCHRONOUS=2` and `SQLITE_DEFAULT_WAL_SYNCHRONOUS=2` for FULL defaults. Also set FULL on each connection. Do not set `SQLITE_OMIT_LOAD_EXTENSION`: the managed provider references SQLite extension-loading exports, and retaining those exports avoids a Native AOT link or runtime incompatibility. Extension loading is not enabled by the service. Do not set `SQLITE_OMIT_DEPRECATED`. Keep WAL, foreign keys and compile-option diagnostics; leave page size and automatic checkpoint defaults unchanged. See [SQLite compile options](https://www.sqlite.org/compile.html) and [.NET Native AOT interop](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/interop).

## Database and processes

`gorynych.db` lives in the service data folder. The conductor opens it read/write. Adapter hosts independently read sessions they need and read/write the report index and receipts; they can outlive a conductor. Each operation leases a connection; never share a connection or transaction concurrently. Use short `BEGIN IMMEDIATE` read-modify-write transactions without agent or network calls. SQLite serializes writers across processes.

Initialize and verify `journal_mode=WAL`; set and verify `synchronous=FULL`, `foreign_keys=ON`, and the busy timeout on each connection. The standard busy timeout is 5,000 ms. Surface contention and I/O failures. FULL syncs each commit, subject to filesystem flush guarantees. Keep reads short, retain the default 1,000-page checkpoint, monitor WAL growth and run passive checkpoints off the request path. WAL requires a local filesystem. Back up via SQLite's backup API or a coordinated snapshot including WAL state. See SQLite's [WAL](https://www.sqlite.org/wal.html) and [PRAGMA](https://www.sqlite.org/pragma.html) documentation.

Microsoft.Data.Sqlite's command and implicit transaction retry timeout matches the connection's SQLite busy timeout. Report connections use two seconds for both while holding the five-second report file lock; a busy writer fails the report operation rather than retrying its file side effects. Imports read and validate their legacy snapshots before their write transactions, then write rows and the marker together, without network or report-body I/O. A large import can still hold the SQLite writer, or the report file lock, longer during startup.

Put the DB, `-wal`, `-shm`, report files and migration backups inside the private data folder. Unix directory mode is 0700 and newly created files, including sidecars, must be 0600; do not change the process-global umask at runtime. Windows files inherit the data folder DACL for the current user and SYSTEM. `DataFolder.Protect` currently logs and continues if it cannot close the folder: preserve that behavior and test permissions and failures.

## Schema

The tables specify logical keys and indexed fields. Open or evolving payloads stay JSON. New SQLite JSON writes use the relaxed text encoder, which stores Cyrillic directly. Existing escaped rows remain readable and keep their stored byte count until updated. Use ordinal ID comparison, UTC timestamps and checked 64-bit counters. Keep indexed fields and JSON consistent in one transaction. Preserve supported fields, access checks, ordering, cursors and receipt identities. Foreign keys must not cascade away pending work or refer to external objects that can outlive a local row.

| Table | Keys and contents |
|---|---|
| `sessions` | Session ID; agent, cwd, timestamps, title/source, parent, draft/deleted/archived flags, and remaining overlay JSON: hold, peer token, host ownership/cursors/prompts, configuration, AHP URI and flags. Index list and parent queries. |
| `spawn_assignments` | Assignment ID, unique child, generation, parent, status, delivery, revision and payload including initial prompt/approval, cancellation and pending notices. Commit creation and session/draft changes together. Preserve the session's assignment identity after eligible payload eviction. |
| `spawn_origins` | Original child, generation, parent and assignment, with optional proven root route, parent execution and native tool ID with source. Retained independently of assignment payloads. |
| `assignment_operations` | `(source, assignment_id, operation_id)`; generation, expected revision, actor, outcome, summary fingerprint, report ID and exact result JSON. Index assignment and expected revision. Reject the same operation ID with different arguments. |
| `mailbox_entries` | Sequence and unique message ID; sender, recipient, delivery/claim state, creation time, logical UTF-8 bytes and full message JSON including reply, steer and peer settlement state. Index recipient/sequence and pending/claim queries. |
| `mailbox_state` | Singleton next sequence, trimmed-through watermark and peer mailbox incarnation; never infer an incarnation from an empty table or reuse a sequence. |
| `mailbox_assignments` | Assignment ID, generation, parent, child, status, delivery, revision, admission sequence, fingerprint and JSON for notices, waits and remaining fields. Index participant, status and sequence. |
| `machine_receipts`, `machine_outbounds` | Existing stable map keys, queryable peer/address and state, and complete receipt/route JSON, including dedup fingerprints, replies and aliases. |
| `hold_notice_ledger` | Existing hold/notice identity and full durable sent/dedup state, which may outlive the message. |
| `reports`, `report_state` | Report ID, reservation identity, child/parent/route, status, producer ack, delivery/receipt revisions, producer lease slot, digest/length, ordering and remaining identity/delivery JSON. The singleton retains limits and report ID prefix/next sequence. Enforce unique reservations and active producer slots; index participants and unresolved claims. |
| `ui_sessions`, `ui_groups`, `ui_legacy_aliases`, `ui_state` | Session attributes JSON; group ID, instance ID, name/order and payload; `(project, legacy_id)` aliases with instance and migration provenance; catalog migration marker. Group deletion and membership removal commit together, including drafts and archived sessions. Preserve existing limits and alias identity rules. |

Report bodies and capture spools stay in files. Retain the current producer leases, limits, space reservation, body staging, digest checks and pinning rules. Reserve metadata first, publish a staged body, then commit the corresponding index state. Recovery must reconcile each crash gap and delete only proven orphans; SQLite cannot atomically commit a file rename. Journal files and prompt-receipt sidecars remain independent.

`PRAGMA user_version` versions the shared schema. `storage_schema.min_reader_version` records the oldest schema version that can safely use it. A binary may open a newer schema only when that minimum is no greater than its own version; it accesses only tables and columns it knows. Missing or invalid compatibility metadata on a newer schema fails closed. An exclusive startup coordinator applies ordered forward-only migrations in transactions, updating both versions as needed in the same commit before admitting writers. Additive migrations leave the minimum unchanged; a migration that changes tables an older binary uses raises it and excludes incompatible live writers with the generation/schema fence.

## Transactions and retention

A transaction is the linearization point for a store mutation. Validate IDs, fingerprints and revisions within it; commit durable claims before dispatching native input or publishing success. Preserve current session best-effort dirty-memory behavior where needed, while spawn and other durable obligations remain commit-before-visible. Events and caches must not expose uncommitted changes or overwrite another process's newer commit.

A mailbox transaction includes the entry, sequence and trim watermark, affected assignment/notice, receipt or route and incarnation changes that today share a `Save`. Failure and sender notice commit together. This replaces whole-file clone/rename, `publicationUncertain`, snapshot digest reconciliation and `recoveryWriteId` for DB publication. An error around COMMIT can still leave the caller uncertain: discard the connection and query the stable operation identity and stored result on a fresh connection. If the result cannot be established, fail closed. Keep protocol fingerprints, report-body digests, host/native receipts and uncertain handoff handling; a DB transaction cannot prove an external agent consumed input.

Streaming `Touch` remains nonblocking and coalesced, at most once per second per session, with bounded asynchronous writes and a clean-shutdown flush. It never creates an unknown or deleted session; stale writes cannot resurrect one. A crash may lose recent activity stamps. The `*.tmp` files used only to replace migrated snapshots go away; journal, report-body and configuration file staging remain.

For a managed Steer with a pending read check, the existing mailbox entry
JSON carries the parent prompt, host, journal position, acceptance host
sequence and response phase. Once confirmed and evaluated, one SQLite
transaction removes the check, records `steerReadResult` on each batch
member and changes queue state when needed. The values are `step`,
`noStep` and `unknown`. Only `noStep` schedules unread replay. The result
describes the original insertion and follows mailbox retention. Its absence
on old or ineligible entries implies no conclusion. No schema migration is
needed. The journal and mailbox commits are separate, so an interruption
between them still requires recovery of the pending check from the journal.

Mailbox retains at most 5,000 entries, 32 MiB of logical UTF-8 entry data, and 90 days of terminal history. Count the complete persisted entry representation, including metadata and text, not the physical DB or WAL. On admission and periodic maintenance evict oldest eligible terminal entries until count and byte limits are met; age eviction also applies only to terminal entries. Preserve `PeerTurnEvictable` restrictions, pins, read checks and unresolved work, and update the trim watermark atomically. If pending or pinned data prevents admission, return a capacity error. Import oversized legacy data without dropping entries; then apply only eligible cleanup. Legacy entries without a terminal time begin that retention period at import. Deduplication and reply ownership expire when entries leave history, so byte and age limits may shorten their existing window.

Keep up to 64 operation receipts per assignment across generations, evicting by expected revision and then operation ID in the transaction recording a new receipt. A retry after eviction is not guaranteed idempotent and must still fail stale revision/generation checks. Preserve sent-only notice eviction, active assignment capacity, machine receipt retry windows and hold-notice exceptions; do not drop unresolved receipt ledgers with mailbox history.

The session overlay remembers `HasObservedTurn` once an attached journal gains
or loses its last evidence of a turn. Older overlays acquire it lazily when
opening a session, checking an untitled peer or inspecting a draft with a
populated journal. This optional JSON field leaves the SQLite schema unchanged.
It preserves peer visibility and protects used sessions during draft cleanup.
The observation does not change activity time, confirm native execution or
authorize detaching a volatile draft from its only host.

The overlay write follows the journal commit. A crash between writes or a failed
overlay save can leave the observation missing after restart. A missing flag
cannot prove emptiness. Keep the journal until all required facts are durable
and host and client cursors can be reconciled. Native catch-up requests history
from the start when no turn remains, even if the mark sidecar survived.

Do not age-prune session overlays. Keep archived records, deleted tombstones, service-owned titles, parent links, holds, peer tokens, host recovery fields and pending obligations. Native archive is authoritative where exposed, but the current `Archived` overlay is needed where it is not. Keep current closed-draft cleanup. A future pruning rule must first prove every removed field reconstructible and no live host, tombstone, pending work or retained reference exists.

### Spawn creation evidence

Schema 5 adds `spawn_origins` and keeps minimum reader 2. A new spawn records
its identity in the transaction that commits the child and assignment. The
assignment ID identifies this creation operation. The original generation stays
fixed across continuations. A prior writer may have created or reopened an
assignment without recording its origin. Leave these cases unknown, including
spawns made during rollback. No transcript or assignment scan fills them in.

Runtime may later supply the root session ID (`ParentRoute`), a proven execution
ID or a native tool call ID paired with its evidence source. The direct parent
is always `ParentId`. `TryRecordSpawnOrigin` fills missing fields only. An exact
repeat or subset returns `AlreadyRecorded`. A conflicting value rejects the
whole update. Insufficient evidence returns `Unknown`. Storage errors surface as
I/O failures. No text, timestamp or host attachment establishes a link.

After physical deletion, both the child and assignment IDs can be reused.
`ReadSpawnOrigin(childId)` follows the current child record. For historical
evidence use `ReadSpawnOrigin(childId, originalGeneration)`. Foreign keys release
each retention reference on physical removal of that session. A parent record
present at creation keeps the evidence after child removal and vice versa.
The final release deletes the row. A retained tombstone still counts as a
record. The row carries no prompts, credentials or permissions. Reading it
never recreates a session or authorizes routing.

## Per-domain cutover

The service uses SQLite for all four domains. Under the startup lock, it imports a legacy domain and its completion marker in one transaction, then renames that domain's source files to `*.migrated`. A folder with no import markers, legacy sources, or backups initializes all four empty markers in one transaction. If startup is interrupted, the next start sees either zero or all four markers. The service accepts clients only after all imports finish.

Import sessions from `sessions.json`; mailbox from `mailbox.json`; reports from both `reports/reports.json` and `reports/id-sequence.json`; UI metadata from `ui-metadata.json.v2` if present, otherwise `ui-metadata.json`, applying the existing v1-to-v2 algorithm and limits. Retain bodies, captures and journal sidecars in place. Preserve IDs, counters, incarnations, receipts, pending work, aliases and supported unknown fields. Invalid, duplicate or unsupported input fails that domain's import with a diagnostic; do not replace it with empty state.

DB commit and file rename are separate. Store each source name, hash and import generation with the domain marker. If interrupted after commit, the next start recognizes the marker and completes only matching renames; it never reimports over newer DB state. A conflicting backup, changed source or failed rename stops that domain's cutover without overwriting either copy. Before commit, failure rolls back the import and leaves all sources unchanged. If commit outcome is unknown, reopen the DB and check the marker. Downgrade after cutover is unsupported; `*.migrated` files are a manual backup.

Gate each cutover on the actual old-host access paths:

| Domain | Old host access and gate |
|---|---|
| Sessions | Old `NativeReportSession` reads `sessions.json`; `AdapterHost` uses it for native report capture. Check the `HostOf`/`HostSlot` candidates in session records and each adapter's pre-slot empty slot. Defer while an old-generation candidate is alive. |
| Reports | `Program.cs` supplies a `ReportStore` to each `AdapterHost`, which reserves and updates reports and native receipts and writes capture/body files. Wait until old-generation hosts have exited and producer leases are released. |
| Mailbox | Old hosts do not open `mailbox.json`; the conductor owns it and agents use the peers service. No host-file gate. |
| UI metadata | Old hosts do not open `ui-metadata.json` or `.v2`; the conductor owns it. No host-file gate. |

In an existing folder, check `sessions.clean` and probe each recorded host slot and the empty legacy slot per adapter before importing sessions or reports or marking any domain empty. Verify any report producer leases under the shared report lock. A blocked gate exits before importing any domain or consuming the marker. If an old host or producer is still running, start the service again once it has exited. When the marker is missing after an unclean exit, start the previous service version and shut it down cleanly before retrying the upgrade. A shutdown writes the marker atomically with private permissions after flushing the session overlay, and startup consumes it before admitting hosts and clients.

A stale host absent from the session records and never reattached before a later clean shutdown is outside the gate's view. Changing `--pipe` while hosts are alive is unsupported because those hosts remain on the old pipe. New hosts start after the session and report import markers commit and use SQLite for all operations. The shared `reports.json.lock` continues to serialize index updates and body publication across processes.

## Implementation order

1. **Sessions:** vendor SQLite, build and bootstrap, schema/version machinery, session and spawn stores, per-domain import and live cutover. Test new and old hosts, recovery, managed builds and Native AOT.
2. **Mailbox:** move entries, assignments and ledgers, with terminal-only retention, identity/retry and crash tests; import and cut over this domain.
3. **Reports and UI metadata:** move the report index and UI catalog, retain body/spool files, add producer/lease and cross-process recovery tests, and cut over each domain transactionally.
4. **Cleanup (done):** remove the JSON backends and keep the importers and their recovery checks.

Each PR keeps the existing tests green and updates protocol documentation. Exercise crashes before and after each commit and rename, busy/I/O failures, stale retries, host generation transitions and preservation of existing data. Hand-edited configs and service identity remain JSON. Claude adapter files are a second wave. Journals retain their existing JSONL and sidecar bounds; aggregate journal retention is a separate step.
