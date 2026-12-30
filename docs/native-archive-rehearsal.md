# Rehearsing a native archive and a Zed profile (#207)

This is a local, offline check for [native sessions](native-sessions.md).
It does not start the editor or a model, change a profile, switch services
or migrate any outstanding delivery. Run it separately from installation.
An adapter list can change while an editor is running. Repeat the check on
fresh, closed inputs before relying on its results.

## What survives

* The editor keeps its existing provider names, commands, workspace keys,
  settings and thread IDs. Reuse `acp --agent codex-acp` and
  `acp --agent claude-acp`. Keep the existing `acp-beta` setting enabled.
  Selecting a transport in service settings needs no extra archive flag
  on either command.
* The new service data directory needs its own settings. The old settings
  may still select OMP, AHP and journal shadow. Leave those settings in the
  backup. A local OMP entry can remain in Zed, but the two-provider service
  cannot serve it. An unavailable provider must return an error. A complete
  empty listing would tell Zed to forget imports. Remote providers are
  different sources even if a session ID and provider name coincide.
* [ACP session/list](https://agentclientprotocol.com/protocol/v2/session-list)
  establishes membership. For the two adapters without reversible native
  visibility, `native-archive/archive.json` records a flag under the exact
  provider and session ID. An absent flag means visible. A flag for a missing
  root stays inert. It never creates a row, resumes a session or grants input.
* `Gorynych-native-coordination/holds.json` belongs to the
  [optional coordinator](native-automatic-coordination.md). A parent stop
  carries the owner kind, without creating an authority for an old parent.
  User stops take precedence. Review outstanding messages, assignments and
  receipts separately with the closed-copy checks. Neither the old SQLite
  database nor its authority is input to the running native service.

## Incomplete flag files

A missing file represents an empty set on a fresh profile. Verify the
complete seed before startup. A truncated file is a different case.
The service leaves it untouched. If the archive cannot be decoded, the
editor receives no archive capability and list calls fail. This prevents
reconciliation against invented defaults. A known session can still
open directly. If only the hold file is invalid, archive listing still
works. Both errors disable peer tools. Ordinary user input remains
available.

`NativeProcessZedCopyDoesNotPublishDefaultsFromInterruptedFlags` tests
both failures on each scripted adapter. It checks the initialization
response, a direct input and the original bytes. After stopping the
private service it repairs just the damaged fixture and verifies the
archive and parent stop on restart. The run issues no peer input.

## Inspect a closed copy

Use Python 3.13 or later on Windows and private local directories.
`$backup` points to a copy with a clean shutdown marker, no SQLite
sidecars and a self-contained `gorynych.db`. Never set it to live service
data. `$catalog` contains `codex-acp.sha256` and `claude-acp.sha256`,
one uppercase SHA-256 of an exact UTF-8 session ID per line, from complete
provider listings. Include archived sessions. `$seed` is an absolute,
previously nonexistent sibling under a private parent. `$scratch` is
another existing, independent directory. Avoid placing one input inside
another.

```powershell
$probe = 'research/probes/windows'
python -B "$probe/native_archive.py" --backup $backup --catalog $catalog
python -B "$probe/native_archive.py" --backup $backup --catalog $catalog --output $seed
python -B "$probe/native_archive.py" --backup $backup --catalog $catalog --verify $seed
```

`native_archive.py` requires matching index and JSON identities and flags.
It excludes draft, deleted and unrelated providers. The older `codex` and
`claude` names map to their corresponding ACP providers only for canonical
native UUIDs. No title, folder or timestamp matching is involved. Ambiguous
owners, IDs on the wrong adapter, duplicate entries and changed inputs fail
the rehearsal. A [read-only immutable connection](https://www.sqlite.org/uri.html)
is used solely for the closed copy.

The private output contains the two initial flag files and a count and
digest report, `review.json`, written last. Verification recomputes all
three byte for byte. It checks catalog membership independently of page
order. Keep the entire output private, including after a failed run.
Never treat a partial output as a recovery image. No thread bodies, prompts,
configuration or peer tokens are transferred.

## Predict the editor's next import

`$zedDb` is the selected channel directory containing `db.sqlite`, for
example the local fork's `0-dev`. Choose the active build's actual channel.
The review copies only that file and its WAL, when present, to a disposable
private directory. It compares source metadata and hashes before and after,
reconstructs the WAL index on the copy, and issues SQL only against copies.
A changing source is a failed check. This procedure does not provide a
consistent backup of a running editor.

```powershell
python -B "$probe/native_zed_copy.py" --zed-db-dir $zedDb --scratch $scratch --backup $backup --catalog $catalog --seed $seed
```

The projection follows `session_auto_import.rs` in Zed `72e664259a`.
A complete [listing](native-sessions.md) with `gorynych/includeArchived`
must include each explicit `gorynych/archived` boolean. The editor uses
the `gorynych/archive` and `gorynych/sessionsChanged` capabilities, the
`_gorynych/archive` request, `session_info_update` on the current thread
and `_gorynych/sessions_changed` on the list.

The check assumes all tabs closed and compares rows by local provider and
exact session ID. An unchanged reported flag lets an edited local flag
flow back to the service. A changed reported flag wins. With no previous
report an archive on either side wins. Folderless threads are exempt. Zed also
treats a thread as folderless if the stored main and checkout path
lists have different lengths. The review counts both lists in SQLite.
Previously known sessions with missing sidebar rows stay suppressed. A
hash list cannot prove work directories for newly discovered rows, so the
probe counts those as candidates only.

Exit 1 indicates an invalid snapshot. Exit 2 flags possible removals or
restores. Any automatically imported, non-archived thread missing from a
complete list is at risk of removal. Retaining a flag cannot recover an
absent session. First check the source inventory. Add `--show-missing`
to get `missingImportedSha256`, grouped by local provider. The default
output contains counts only. The optional report lists only the IDs at
risk of removal, hashed in the same way as the catalog. For a reviewed
missing row, repeat the command with `--keep-local codex-acp $digest` or
`--keep-local claude-acp $digest`, once per exact digest. This simulates
clearing only the imported marker in both local import indexes on a second
in-memory copy. It requires both indexes to agree, verifies the expected
change, then rolls back. The real editor still has the original rows.
With both switches the report lists remaining risks after the simulation.
Zed can forget the import record while keeping the local card. If the
same provider lists that ID again, it can match the surviving card.
A local card alone cannot load missing history.

## Reproducible checks

```powershell
python -B -m unittest discover -s $probe -p test_native_archive.py
python -B -m unittest discover -s $probe -p test_native_zed_copy.py
```

`NativeProfileCopyTests` also exercises the service's own settings parser,
JSONC setup planner, flag readers and a coordinator with zero openings.
Optional Windows checks take `GORYNYCH_RECORDED_ZED_SETTINGS`,
`GORYNYCH_RECORDED_SERVICE_SETTINGS` (closed backup) and
`GORYNYCH_RECORDED_NATIVE_ARCHIVE` (the rehearsal directory). The editor
settings are read into memory. No configured command is executed.
`NativeProcessZedCopyStartsBothProvidersWithAnExistingArchive` uses fake
adapters and generated IDs with real ordinary bridges in both launch
orders. `NativeProcessZedCopyProjectsBothCatalogsWithoutOpeningAnyRoot`
uses generated IDs at the size of one rehearsal. It verifies all flags
and page cursors through two ordinary bridges, with and without archived
sessions, including consecutive empty pages.

| Scripted adapter | Pages | Session IDs | Archived in list | Flags without a row | Visible |
| --- | ---: | ---: | ---: | ---: | ---: |
| Codex | 24 | 596 | 323 | 27 | 273 |
| Claude | 1 | 228 | 96 | 13 | 132 |

These are fixture sizes. They impose no limits on a future catalog.
The test requires no root openings, no input and unchanged flag bytes.
The [two-phase Windows check](native-automatic-coordination.md#repeat-the-two-phases-on-windows)
includes these scripted cases and verifies the bridge with an unavailable
provider. These checks cover the profile and ACP boundary. They do not
test rendering, installation, logon or an actual switch.
