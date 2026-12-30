# YABT

YABT (Yet Another Backup Tool) is an object-store archival synchronization tool.
It replicates ordinary folders into directly browsable archive targets without
turning the archive into a proprietary backup repository.

The initial target runtime is .NET 10 on Windows. The architecture keeps
platform-specific concerns behind interfaces so Linux support, NAS workflows,
WebDAV targets, Azure Blob Storage, and alternate storage targets can be added
without changing the archive format.

## Goals

- Mirror the original folder hierarchy into directly browsable object stores.
- Keep a configurable logical live branch for current state and a configurable
  history branch for preserved historical state.
- Prefer append-mostly behavior for replaced or deleted content.
- Reclaim repeated history content through explicit, self-describing JSON
  references without deduplicating the live branch.
- Store intent and metadata in human-readable JSON files.
- Use standard archive formats such as zip when packaging folders.
- Keep archive targets directly browsable with ordinary tools such as the
  filesystem, Azure Storage Explorer, or WebDAV clients.
- Make restore symmetrical with backup wherever possible.
- Avoid metadata caching initially. Any future cache must be disposable and
  never the source of truth.

## Non-goals

- No proprietary repository format.
- No hidden mandatory catalog database.
- No opaque block store for the logical live branch.
- No deduplication of the logical live branch.
- No initial metadata cache.

## Why This Differs From Traditional Backup Tools

Many backup systems optimize for compactness, snapshots, and
application-controlled restore workflows. YABT optimizes for inspectability and
long-term durability. The archive should still make sense if the original tool
is gone: files remain visible, packages use standard formats, manifests are
JSON, and folder policies travel with the data they describe.

The filesystem plus metadata files are the source of truth. Object stores such
as a plain filesystem, Azure Blob Storage, or WebDAV are durable replica/archive
targets. A cache may accelerate reconciliation later, but it must always be
rebuildable from durable metadata and object-store contents.

## Repository Layout

- `src/Yabt.Core` contains durable domain concepts and cross-platform
  abstractions.
- `src/Yabt.Common` contains shared cross-cutting primitives such as the base
  exception type.
- `src/Yabt.Metadata` reads and writes human-readable JSON metadata.
- `src/Yabt.Packaging` defines package building contracts and naming rules.
- Format projects provide bidirectional handlers for representations such as
  `mirror` and `zip` .
- Object-store provider projects adapt stores such as the filesystem, Azure Blob
  Storage, and WebDAV.
- `src/Yabt.Sync` holds synchronization orchestration, change-manifest
  comparison, and history deduplication.
- `src/Yabt.Cli` exposes the command surface.
- `docs` contains architecture and format notes.
- `spec` contains draft JSON schemas.
- `examples` contains a sample root descriptor and folder policy files.

## CLI

`backup`, `points`, live and historical `restore`, archive `verify`, restore-path
`verify-restore` and history-only `deduplicate` are implemented. Backup and
archive verification normally use the durable change manifest and metadata
fingerprints to avoid reading unchanged file contents. Use
`--byte-for-byte` for a full archive content comparison.

```console
yabt backup <source-root>
yabt backup <source-root> --byte-for-byte
yabt verify <source-root>
yabt verify <source-root> --byte-for-byte
yabt restore <source-root> --destination-root <filesystem-folder>
yabt points <source-root>
yabt restore <source-root> --point <id> --destination-root <filesystem-folder>
yabt restore <source-root> --destination-root <filesystem-folder> --dry-run
yabt restore <source-root> --destination-root <filesystem-folder> --byte-for-byte
yabt restore <source-root> --destination-root <filesystem-folder> --replace-root-descriptor
yabt verify-restore <source-root> --destination-root <filesystem-folder>
yabt deduplicate [archive-root]
yabt deduplicate [archive-root] --dry-run
```

`sync` remains available as a compatibility alias for `backup` , but new
commands and documentation should use `backup` .

`verify-restore` compares relative path spelling and item kind across the
complete source and restored filesystem trees, including empty directories, and
always reads matching files byte-for-byte. Filesystem timestamps and attributes
are not compared because they are not durable for every restored object. The
root `.yabt-logical-state-manifest.json` and the root `.yabt-tmp` tree are
ignored because they are restore plumbing; same-named nested items are compared
normally. All other root paths, including `.yabt-root.json` and a leftover
logical-state invalidation marker, remain part of the comparison. Independent
file-access failures do not stop the traversal: the final nonzero result lists
every uncompared path, both full file paths involved, and the underlying
operating-system reason.

An unavailable entry on either side, including a junction or symbolic link,
is reported as uncompared before source-only or restore-only classification.
Linked entries are not traversed. Each relative path counts once as uncompared
even when both sides fail; all failure reasons remain in the diagnostics. Readable
siblings are still compared, and incomplete directory listings never establish
that an unobserved item is missing. Any uncompared path yields a nonzero exit
code, regardless of the logging level.

Add `--log-file` to any command to write a uniquely named diagnostic log in the
platform's per-user log directory as well as logging to the console. The default
directory is `%LOCALAPPDATA%\Yabt\Logs` on Windows, `$XDG_STATE_HOME/yabt/logs`
(falling back to `~/.local/state/yabt/logs` ) on Linux, and
`~/Library/Logs/Yabt` on macOS. Use the equals form `--log-file=<path>` to
choose the file explicitly; relative paths use the current working directory,
and YABT refuses to overwrite or append to an existing file:

```console
yabt backup <source-root> --log-file
yabt backup <source-root> --log-file=D:\Logs\nightly-backup.log
```

The console defaults to information-level messages. An enabled file log
additionally captures debug messages such as reads, comparisons, unchanged
files, and YABT metadata operations. YABT creates one new file per command
invocation and does not currently delete old log files automatically. It rejects
a log path that overlaps the command's source, selected filesystem archive, or
restore destination so the growing log cannot become synchronization input or
block creation of a root.

Azure backups retain checksummed, version-bound target digests under
`.yabt-tmp/recovery-v1`. A resumed backup rehashes the current source
and reuses matching versions without downloading those payloads again.
See [backup recovery](docs/backup-resume-validation.md). Before resuming
an older or unattended seed, configure the
[comparison allowance](docs/azure-download-limit.md) and set
`Sync:RequireComparisonDownloadBudget` to `true`. Otherwise unproven
objects may require unrestricted downloads. A separate
[regional reader](docs/regional-validation.md) can establish evidence
for an interrupted Azure seed. Full verification remains independent.

If an Azure archive was created by an earlier development build, run one current
`backup` before the first restore. This upgrades a schema-version-1 or
schema-version-2 live change manifest to version 3 with exact root-descriptor
evidence and projection provenance. Unchanged ordinary archive files are not
re-uploaded; ZIP projections gain their adjacent and embedded manifests as part
of the current durable representation.

`deduplicate` is a separate history maintenance operation so synchronization
does not pay the cost of scanning history. It always confirms candidate
duplicates byte-for-byte before replacing a historical materialization with a
self-describing JSON reference.

Change manifests are rebuildable metadata, not historical file versions. A
successful backup deletes obsolete root change-manifest files and the root
invalidation marker instead of moving them into history. If that backup changed
history, it also deletes the stale history catalog and then its invalidation
marker; the next `deduplicate` run rebuilds the catalog. An invalidation marker
should remain only when a backup or deduplication transaction was interrupted.
MVP builds do not search history for metadata left there by older builds.

During replacement the live path may briefly be absent. Its previous version
remains under `<histPrefix>/<UTC timestamp>[-sequence]/<relative path>`.
If interrupted, rerun backup against the current source. A file added at
the same path in the meantime is compared and preserved before replacement.
An outstanding manifest invalidation marker prevents successful verification
even when the full byte comparison finds no differences.

Azure history moves copy the old version within the account and delete
only that version after success. An unfinished large copy can leave
`.yabt-tmp/azure-pending-move.json`. Keep this file and the history
destination intact for the next backup. See
[interrupted history moves](docs/backup-resume-validation.md#interrupted-history-moves)
for the recovery checks and manual intervention boundary.

Cancellation waits for any started filesystem mutation to finish before
releasing its archive lock or cleaning its staging files. On slow or stalled
storage, stopping a command can therefore take time. Preparation remains
cancellable, and cancellation prevents the next mutation from starting.
Completed writes remain safe checkpoints for the next run.

By default, restore reads the current live branch. Filesystem archives can
opt in to [immutable recovery points](docs/recovery-points.md) using root
schema 2 with `recoveryPoints: true` and a separate, nonempty live prefix.
Each successful backup publishes a complete point. History deduplication
is disabled for these archives. Existing schema 1 roots keep their behavior.

The `source-root` must be the folder containing `.yabt-root.json` ; use
`--target-store-id` when that descriptor contains multiple stores. Restore
validates the live change manifest, reverses nested ZIP projections from their
durable provenance, and reconciles the filesystem destination to that live
state. Each ZIP has a visible adjacent JSON manifest and an identical embedded
manifest, so ordinary hash-looking ZIP files are never guessed to be packages.
Exact source modification times come from the package manifest rather than the
two-second ZIP timestamp field.

Restore lists the archive one folder at a time and skips history and staging
subtrees before descending. Listing work therefore does not grow with the
contents of those subtrees. Live-content errors and provider safety checks still
apply.

Identical files remain untouched. A successful restore writes
`.yabt-logical-state-manifest.json` at the destination root so a later normal
restore can recognize an unchanged file from its current `stat-v1` metadata plus
the previously validated content hash. Missing, invalid, or invalidated evidence
falls back to hashing the file; `restore --byte-for-byte` bypasses this
shortcut, validates every desired archive output, and reads each corresponding
existing destination file. Restore processes files through a bounded pipeline
whose `Sync:RestoreMaximumConcurrency` setting defaults to `5` . Each new or
changed file is downloaded once into a unique file under the destination's
`.yabt-tmp` , length- and hash-validated during that write, historized only
after validation, and atomically moved into place without a second local copy.
Independent archive or destination read failures are collected and reported
together at the end while readable files can remain as rerun checkpoints. On
such an incomplete run, failed live files and unrelated extras remain untouched
and final state manifests are not published. Temporary final-output storage is
therefore bounded by the in-flight files rather than the complete restore.
Unrelated extra files and folders move to one new timestamped history version
only after every desired write succeeds.

Backup applies the same rule to unreadable source files, including files inside
ZIP projections. It reports every source path and underlying reason, continues
with independently readable objects, leaves failed replacements and unrelated
target extras untouched, and does not publish a trusted live change manifest for
the incomplete run. Mutation, history, lock, staging, and provider-write
failures still stop immediately because continuing after those failures would
not be safe.

Backup stores the validated source `.yabt-root.json` in the archive
byte-for-byte, outside packages, and the version-3 change manifest binds its
hash and length. Restore installs those exact bytes in a new destination,
including any machine-specific filesystem paths. YABT deliberately does not
rewrite stale paths; edit them manually after restore if the new machine needs
different locations. An existing byte-identical descriptor is left alone. A
different descriptor with the same archive id and layout requires
`--replace-root-descriptor` and is moved to history before replacement. A
different archive id or layout is always refused. Any stale destination live
change manifest is safely invalidated and removed. Restore does not yet select
historical archive versions.

Additional commands remain scaffolded while their semantics are designed:

```console
yabt scan
yabt pack
yabt reconcile
```

### Configuration document limits

Root descriptors and folder policies default to a maximum of 1 MiB each.
Override these machine-local limits with
`Metadata:RootDescriptorMaximumBytes` and
`Metadata:FolderPolicyMaximumBytes` in runtime configuration. Remote archive
lock JSON defaults to 64 KiB, configurable with `Sync:LockDocumentMaximumBytes`.
Limits count actual input bytes, including whitespace and UTF-8 BOM bytes;
oversized documents fail explicitly. Generated root descriptors and remote
locks must also fit their configured limit. File-count-dependent manifests are
not small configuration documents and do not use these limits.

### Operation progress

Mutating operations retain local progress after interruption and use it to visit
unfinished branches first on the next run. All source and destination state is
still revalidated before success. `Sync:ProgressEnabled` defaults to `true`;
`Sync:ProgressFlushUnitCount` defaults to `32` and
`Sync:ProgressFlushIntervalSeconds` defaults to `5`. A crash may repeat the last
batch. Successful completion removes the journal. Dry runs and verification do
not create one. Journal failures warn and fall back to fresh traversal.

Progress defaults to `%LOCALAPPDATA%\Yabt\Progress` on Windows,
`$XDG_STATE_HOME/yabt/progress` or `~/.local/state/yabt/progress` on Linux, and
`~/Library/Application Support/Yabt/Progress` on macOS. Override this trusted
per-user location with `Sync:ProgressDirectory`; it must remain outside source,
archive, and restore data. Journals contain only disposable scheduling hints and
never replace archive files or manifests as the source of truth. Empty lease
files may remain after success to prevent lock-name races. A corrupt journal is
ignored; it can be deleted when no operation is using that progress directory.

### Temporary content

For a new mirror file of at least 8 MiB, Azure Blob backup reads the source once
and stages one block at a time. It publishes the blob after checking the file
length, reading through EOF, and computing its content hash. The normal block
size is 8 MiB and increases for files that would exceed Azure's block count
limit. Replacements of known-length mirror files use the same sizing when
replaying compared content. Replacing existing files and generating ZIP
packages can still require file-sized local scratch.

On retry YABT reads the source again, checking each block against uncommitted
Azure staging by length and a keyed ID bound to its destination, position
and SHA-256 digest. Matching blocks require no retransmission. The private
per-user progress folder (`Sync:ProgressDirectory`) holds
`azure-block-owner-v1.key` even when scheduling progress is disabled.
It grants no Azure access. Losing it
does not affect committed files, but previously staged blocks can no longer
be recognized. Keep this folder outside the source and archive.

Azure discards omitted blocks on commit. YABT refuses unrecognized staging
(including old upload IDs) and checks again before create-only publication.
If staging is foreign or the uncommitted block quota is exhausted, check
for another writer and allow abandoned blocks to expire. Do not clear the
blob to recover space. As with other mutations, keep external writers out
of the archive. Azure has no conditional lock on an uncommitted block list.
A writer that deliberately overwrites someone else's block under the same
ID and length cannot be detected from this list. These retry safeguards
apply to staged uploads only.

Replayable generated content can use memory up to 8 MiB per buffer, sharing a
64 MiB allocated-capacity budget across the host. It spills to private temporary
files when either limit is reached. Configure
`TemporaryContent:MemoryThresholdBytes`,
`TemporaryContent:TotalMemoryBudgetBytes`, and
`TemporaryContent:TemporaryDirectory` through runtime configuration. Zero for
either memory setting forces disk; a custom temporary directory must already
exist. The default directory is the OS temporary directory. Disk exhaustion is
an I/O error; these settings do not limit payload size or total process memory.

Choose temporary storage outside the source, archive, and restore trees. Known
overlap is rejected before use; a shared parent containing separate directories
is allowed.

Large manifests use streaming JSON and temporary SQLite entry indexes rather
than a fixed document-size limit. SQLite is private scratch storage for the
current operation; archives remain ordinary ZIP/JSON files. ZIP restore indexes
each central directory once. New ZIPs use standard ZIP64 output and a new
fingerprint domain, so the first backup after upgrading can create one new
historical package generation even for unchanged source content.
