# Agent Notes

This file records durable project guidance for Codex and other AI agents working
in this repository. Treat it as standing context unless the user explicitly
updates it.

## Project Goal

YABT is a .NET 10 object-store archival synchronization tool.

It should replicate ordinary folders into archive targets such as a plain
filesystem, Azure Blob Storage, or WebDAV in a way that remains directly
inspectable, understandable, and restorable without proprietary tooling. The
project runs primarily on Windows at first, but architecture should remain
portable and Linux-compatible where practical.

The system is a long-term durable archival replication tool, not a proprietary
backup repository format.

Richard's current deployment plan is a new NAS with new HDDs as the primary at
home, with the existing Synology DS1817+ and its existing HDDs repurposed as the
off-site backup at a friend's dance school. A five-bay DS1525+ is the current
enclosure recommendation, not a confirmed purchase. Azure Blob remains an
implemented provider and available pilot target; do not assume paid production
Azure storage has been selected. The backup covers the full approximately 34 TB
dataset, not a 34 GB subset. Validate the actual NAS runtime, filesystem, dataset
inventory, and data shape before choosing deployment details. Do not silently
exclude data to reduce scope.
Linux/ext4 acceptance on the development VM does not establish Synology
acceptance. See the deployment assessment in
`docs/after-model-change-review.md` for the inspected NAS baseline and remaining
compatibility checks.

Richard reports an ideal upstream rate of 40 Mbit/s and a monthly Visual Studio
Azure credit of EUR 150, with little desired out-of-pocket spending. That benefit
is limited to individual development/testing; do not subtract it from production
backup costs. A paid production budget/subscription remains to be agreed. Plan
against all 34 TB, including history growth, operations, retrieval, and outbound
transfer costs.
The authorized NAS pilot target is container `archive` in `yabtdevhafner`, using
an isolated test prefix. Existing service acceptance uses `archivetest`; keep
that separate. A separate production account is under consideration, not yet
provisioned. Container naming does not select the Azure Archive access tier.
An account in the same Visual Studio subscription does not change the credit's
eligibility. Confirm a suitable paid subscription and actual account pricing
before production.
Address the documented recovery downloads and validate server-side history
moves against the deployed provider before starting a full, potentially
months-long initial Azure backup.

Richard already owns three Seagate ST20000NTZ01 20 TB IronWolf Pro HDDs for the
new primary. Three equal drives with single parity provide 40 TB decimal, about
36.38 TiB before overhead. A fourth 20 TB drive is recommended for primary
headroom and Migration Assistant's destination-capacity requirement, but has
not been purchased. The existing NAS showed 34 TB used of 48.9 TB; confirm exact
volume and file-content bytes. Keep its data until the new primary and recovery
path are verified. Establish the backup locally before relocating the old NAS.
Do not assume its existing files already form a valid YABT archive or that it
has space for another complete copy beside them. The friend's faster connection
does not remove the source home's 40 Mbit/s upload limit.

WebDAV and pCloud work is backlogged by Richard's decision on 2026-10-27. Keep
the existing implementation and diagnostic evidence, but do not make their
remaining compatibility or source/destination integration work a prerequisite
for the NAS-to-Azure use case. Revisit that work when explicitly prioritized.

## User Context

Richard is the main user and human maintainer. He is a seasoned developer with
30+ years of experience, especially in C#/.NET, MS-SQL, Oracle, and related
ecosystems.

Leo is a new contributor to the project and is relatively new to software
development. When Leo is the active user, use beginner-friendly language,
explain project-specific terminology and implementation choices, and provide
enough context to make the next step understandable. Keep the tone respectful
and practical; do not assume deep .NET or C# experience, but also avoid
condescension.

When Richard is the active user, do not over-explain basic programming concepts.
Prefer concise engineering tradeoffs, explicit assumptions, and clear
implementation choices. When introducing AI-agent workflow suggestions, keep
them practical and lightweight.

## Architectural Principles

- Archive targets must remain directly browsable with ordinary tools, such as
  the filesystem, Azure Storage Explorer, or WebDAV clients.
- Backup and restore should be symmetrical where practical: source and target
  locations are both object stores, and the operation direction determines
  backup, restore, verification, or reconciliation behavior.
- Archive object layout should mirror the original folder hierarchy.
- The archive must remain understandable and restorable without proprietary
  tooling.
- Standard archive formats should be used when packaging is enabled.
- Metadata should be stored in human-readable JSON files.
- Do not implement metadata caching initially. If a cache is added later, it may
  be used only as a disposable performance optimization.
- Any future cache must never be the authoritative source of truth.
- The filesystem plus metadata files are the source of truth.
- Object stores are durable replica/archive targets.
- Prefer append-mostly behavior.
- Do not store secrets in durable archive metadata. Use runtime configuration,
  OS credential stores, managed identity, environment-provided credentials, or
  external secret stores.

## Live And Hist

The archive layout conceptually uses logical live and history branches. Physical
prefixes are configured in `.yabt-root.json` :

```text
livePrefix = ""
histPrefix = ".yabt-hist"
```

The default `livePrefix` is empty, so an ordinary source folder can be the
logical live branch without moving its data under a `live` child folder.

The default `histPrefix` is `.yabt-hist` . Deleted or replaced content should
generally move to the configured history prefix instead of being deleted.

When an entire logical live folder becomes obsolete, such as when its format
changes from `mirror` to `zip` , move its complete folder or prefix
representation to history as one operation at the synchronization layer.
Preserve hidden `.yabt-empty` markers and native empty descendants; do not
recursively delete the folder after moving only its visible objects. Providers
without native folders should apply the equivalent operation to every object
under the exact prefix.

Occurrences historized by one mutating command share one fresh timestamp-root
folder or prefix. If that timestamp root already exists, allocate the next
numeric suffix, such as `20260821T120000Z-1` ; never merge a later command's
occurrences into an existing timestamp root. If a provider can contain an exact
object and same-named descendant prefix simultaneously, place those incompatible
representations in separate fresh suffixed roots so neither blocks the other.

Archive-style roots may still configure explicit prefixes such as
`livePrefix = "live"` and `histPrefix = "hist"` when that layout is preferable.

When `livePrefix` is empty, YABT metadata paths and the configured history
prefix are internal to the archive root and are not ordinary live data.

YABT reserves `.yabt-tmp` at the archive root for provider/runtime plumbing. The
filesystem provider uses it for same-filesystem upload staging, and
archive-mutating commands use `.yabt-tmp/archive-mutation-lock.json` to
coordinate access. Filesystem conditional mutations also serialize through an
empty `conditional-mutation.lock` , which may remain while no command is active.
Each filesystem upload should use a uniquely named temporary file, remove that
file after the completed file is atomically moved into place or after a
controlled failure, and leave the shared staging directory in place. Deleting
and recreating the shared directory can race concurrent YABT processes. Other
nonempty contents may belong to an active upload or an interrupted run. Reject
live or history prefixes that overlap `.yabt-tmp` , including case variants, so
plumbing can never mix with archive data.

Do not deduplicate the logical live branch.

History deduplication is an explicit maintenance operation performed by the
`deduplicate` command. `backup` must not scan or compare history for duplicates.
The command accepts an archive root, optional target store id, and optional
dry-run flag; byte-for-byte confirmation is mandatory and is not an optional
comparison mode.

The history branch has its own durable `.yabt-history-manifest.json` , separate
from the live change manifest. It records every historical occurrence and
whether that occurrence is materialized or represented by a deduplication
reference. The history manifest is a rebuildable index and must never contain
exclusive information. Materialized entries contain only information that can be
recovered by scanning or opening their actual objects, while each reference
repeats its complete occurrence entry.

Deduplication may replace only historical objects. Leave one stable materialized
historical copy for every deduplicated content hash. The current command scans
only history and does not use or modify matching live objects; a future resolver
may treat live objects as optional extra candidates, but never as the sole
backing copy for historical references. References identify content by hash
rather than by another reference path, so reference chains are impossible and a
backing object's path can change without rewriting every reference.

Filesystem history objects with multiple hard links must remain materialized.
Do not use them as deduplication backing, delete them as redundant content, or
claim storage savings for unlinking them. Existing references, including orphan
references awaiting cleanup, require a verified independent materialization.
Refuse unsafe reference cleanup rather than discarding shared control files.
Keep independence evidence transient and separate from durable history entries.
`IArchiveMutableObjectStore.IsIndependentMaterializationAsync` supplies the
provider-owned check; unavailable filesystem evidence is an error. Revalidate
backing contents and independence before publishing references or a replacement
catalog, again before deletions, and check each removed object before its
guarded deletion. Preserve originals and the invalidation marker on a later
failure. Do not automatically break hard links or add a policy override.

Source hard links remain ordinary logical files and produce independent archive
and restore copies; do not recreate their link topology. The filesystem provider
checks opened-file identity and link count before writable control-file use or
restore staging timestamp changes. Refuse a preexisting shared archive lock
before opening it with delete-on-close semantics, and recheck the acquired
handle before truncation. Atomic replacement of an existing destination entry
does not modify its other hard-link names and remains supported. Directory-link
approvals do not waive file hard-link protections.

Name a reference by appending `.yabt-ref.json` to the complete original
filename, including its extension, for example `report.pdf.yabt-ref.json` . The
reference must be human-readable, versioned JSON with document type
`yabt.historyContentReference` , include the exact complete occurrence entry
recorded in the history manifest, and protect that entry with a self-hash.
History entries record the logical relative path, stored relative path,
representation, content hash, content length, and optional observable
last-modified time, content type, and provider metadata. Do not put a
source-only change fingerprint or other unrebuildable information in the history
manifest.

If that stored reference name is already occupied, append a deterministic
numeric sequence before `.yabt-ref.json` , for example
`report.pdf.1.yabt-ref.json` . Never overwrite an existing historical object to
obtain the preferred reference name.

Treat an equal length and xxHash128 value as a duplicate candidate only. Compare
complete byte streams before removing a redundant materialization. Establish and
verify the stable materialized copy and durably write its reference metadata
before deleting the redundant bytes. An interrupted command may leave an
unnecessary full copy but must never leave a reference without a materialized
backing object. Deduplication and other archive-mutating commands must not
mutate the same archive concurrently.

The history catalog uses `.yabt-history-manifest.invalid` only while its current
contents must not be trusted. When a successful `backup` adds or changes
history, it deletes the now-stale `.yabt-history-manifest.json` and then deletes
the invalidation marker before completing. A successful `deduplicate` removes
the marker only after references, the replacement catalog, and guarded deletions
complete. The marker may remain after an interrupted `backup` or `deduplicate` ,
but it must not remain after either command succeeds. Do not add legacy cleanup
that searches history for manifests or markers historized by earlier MVP builds
unless Leo explicitly requests it. YABT's archive lock coordinates YABT writers;
users and other programs must not modify the archive while an archive-mutating
command is active.

The optional root setting `historyDeduplicationTinyFileMaximumBytes` defaults to
4096. Objects at or below the effective threshold are not eligible for
deduplication. Also retain a materialized object when its reference and index
overhead would not produce a net storage saving. Exclude YABT metadata,
`.yabt-empty` , reference files, manifests, and provider plumbing from
deduplication.

## Recovery Points

Schema 2 with `recoveryPoints: true` opts a full filesystem root into the
[recovery point catalog](docs/recovery-points.md). Require a nonempty live
prefix separate from history and `.yabt-points`. Keep schema 1 as the default.
The first point requires full comparison and target read-back. Record
validated payload locations before moving any live file or subtree. Publish
the immutable commit last under the writer lock. Only committed roots define
points. Preserve legacy history, interrupted work and all dependencies.
Never infer older points from timestamp folders. Refuse history compaction,
schema downgrade and restore into a protected archive. Keep historical
restore read-only on the physical archive and validate the point's own
descriptor, full manifest and opened bytes. No retention deletion is enabled.

## Archive Root Metadata

The archive root should contain a human-readable descriptor named:

```text
.yabt-root.json
```

This file identifies the archive, records layout information, and describes
known object stores by provider-owned string names.

Treat the validated descriptor document as reserved root metadata, outside the
logical live branch and outside every package. A mutating `backup` copies the
source descriptor's exact bytes to the archive, including whitespace, property
order, and any UTF-8 byte-order mark. If an existing archived descriptor has the
same archive id and layout but different bytes, move the old document to history
before replacing it. Refuse an archived descriptor with a different archive id
or layout. Schema-version-3 live change manifests bind the carried descriptor
with its actual-byte xxHash128 value and length.

Restore the archived descriptor bytes unchanged. Do not rewrite `rootRole` ,
store declarations, or filesystem paths for the destination machine: the user
must manually reconfigure any paths that are no longer valid. Install the
descriptor when it is absent and leave an exact match untouched. If a
destination descriptor has the same archive id and layout but different bytes,
require `restore --replace-root-descriptor` , historize the old document, and
then install the archived bytes. Refuse a destination descriptor with a
different archive id or layout even when that option is present.

It may include an optional `rootRole` value such as `source` or `target` to
indicate the intended default role of the root. The role is advisory and does
not imply a physical layout; command direction still determines backup, restore,
verification, or reconciliation behavior.

It may include an optional `defaultStoreId` value to select the default object
store when a command does not explicitly specify one. If neither command input
nor root metadata selects a store, use the first configured store and warn when
multiple stores are available.

It may contain non-secret provider details such as filesystem paths, WebDAV
endpoints, and credential references supported by those providers. It must not
contain account keys, SAS tokens, passwords, client secrets, or other
credentials.

An Azure Blob store declaration contains only its `id` , `kind` , and an
optional `configSectionPath` . The path defaults to `ObjectStores:AzureBlob` .
Resolve the service URI, container, prefix, and authentication settings from
that section of the application's merged runtime configuration. A nonempty
`ConnectionString` takes precedence. Otherwise, require `ServiceUri` and
authenticate with the registered Azure `TokenCredential` , which defaults to
`DefaultAzureCredential` ; hosts may register a more specific credential such as
`ManagedIdentityCredential` . A token credential does not identify the storage
account endpoint. Do not put Azure endpoint, container, prefix, `credentialRef`
, or authentication values directly in `.yabt-root.json` , and require an
absolute HTTPS service URI without user information, a query, or a fragment so
credentials cannot hide in the endpoint.

Object store roles are operation-specific. A store may be a source, target,
backup location, restore location, or reconciliation peer depending on the
command.

Initial object store providers:

- `fileSystem`
- `azureBlob`
- `webDav`

## Object Store Traversal

`IReadOnlyObjectStore.EnsureReadyAsync` validates access to an existing store
without creating or modifying resources. Missing or inaccessible sources are
errors, never empty trees. `IObjectStore.InitializeAsync` explicitly prepares a
writable destination and may create its root resources; source reads,
verification, and dry runs must not call it. Archive descriptor validation
remains separate from provider readiness. Readiness is not a snapshot: later
source listing and read failures must still propagate, suppressing unrelated
removals and successful manifest publication. History deduplication requires an
existing readable archive even in dry-run mode.

Object keys preserve each name exactly, including leading, trailing, and
whitespace-only names when the provider can represent them. Only null or an
empty string denotes the root. Canonical keys use `/` separators and reject
rooted or drive-prefixed paths, empty segments, `.`/`..` segments, and NUL.
Logical key inputs reject backslashes; native path selectors are converted only
at the filesystem boundary. Discovered native names must never be rewritten to
fit key syntax. In particular, refuse native Unix names
containing a literal backslash. Filesystem operations refuse Windows aliases
such as trailing spaces/dots and reserved device names. Restore validates both
desired paths and existing destination names before mutation. Preserve exact
names through policies, manifests, ZIP payloads, and provider URI encoding.

Use `ObjectPath` for canonical logical path operations; identity is ordinal and
independent of the host OS. `IObjectStoreNamespace` owns destination validation
and comparison, including implicit parent-directory collisions. Filesystem
comparison must follow actual directory semantics rather than host-wide case
assumptions. Source location resolution, native overlap checks, restore staging,
and filesystem commits belong to provider implementations. Mapping failures use
the existing contextual I/O failure and recovery path; never silently rename or
omit conflicting desired content. Validate the complete namespace of each backup
work unit before its mutations. Later units may fail after earlier safe commits.
Current-schema mirror restore validates complete immediate work units and treats
adjacent package groups as complete subtree units. Selected root packages,
legacy manifests, and scattered custom groups retain complete-plan preflight.

Backup resolves file/directory transitions and provider-equivalent spelling
changes by historizing confirmed blockers before preparing replacement payloads.
Validate each complete desired work-unit namespace against the prospective layout
through `IObjectStoreNamespace.AfterRemoving` before moving its blockers. Folder
units include immediate files and child-directory names; handlers without folder
projection support retain complete-projection preflight. Comparison and
validation of recreated directories remain provider-owned. Historize complete
blocking folders, including native empty descendants and `.yabt-empty` markers.
Dry runs and verification model removed subtrees as empty without mutating them.
An interrupted backup may leave live incomplete; preserve old bytes in history,
invalidate prior manifest evidence before mutation, and publish a replacement
manifest only after success. A rerun reconciles against the current readable
source, without automatic rollback or a frozen source snapshot. Unrelated
obsolete entries remain deferred until all desired writes succeed.

Richard accepts a temporary gap at a live path after historization and before
replacement. Leave the path absent without a visible link or placeholder.
Preserve the previous version under its timestamp and exact relative path.
An interrupted run must retain it through cleanup and restart. Reconcile
intervening occupants before publishing the replacement. Even a matching
byte comparison cannot certify a run with an active invalidation marker.
Keep the forced-process-termination test for this boundary.

Stores with outstanding server-side moves implement `IArchiveMoveRecovery`.
Only a locked mutating backup may resume, after checking the archive binding
and validating the live/history key pair, before reading the live root.
Refuse unresolved moves in read-only operations and history maintenance.
Azure uses create-only copies, checks the original ETag at copy and deletion,
and leases the confirmed destination version across the conditional delete.
Never silently fall back to downloading the original for a history move.

Versioned backup targets implement `IVersionedArchiveStore`. Pin target
settings during the operation. Capture an upload or block-commit ETag
from the acknowledgement, never from a later HEAD. Azure normalizes
bare listing versions and quoted ETags at the provider boundary. Bind
conditional reads and replacement history moves to the observed version.
Only a completed source read and confirmed target version support a
receipt. Keep bounded, checksummed, copy-on-write recovery pages under
`.yabt-tmp/recovery-v1`. Publish their root last under the writer lock.
They prove target bytes only. Missing evidence loses speed, never data.
Rehash the current source including all ZIP roles. Preserve spillable
replay, failure gates, deferred cleanup and final manifest publication.
Dry runs never write receipts. Explicit verification bypasses them.

Require an independent, durable comparison allowance on unattended Azure
backup launchers. Reserve before every comparison GET including retries.
Do not grant new allowance because of a restart, damaged state or lost
journal. Only import a complete authenticated regional inventory bound to
the expected run, store, layout scope and archive. Check each current
version and source independently. Keep the regional job read-only and
separate from ordinary backup. External credit, location, rates, cost
ledger and independent shutdown gates must hold before any dispatch.
See `docs/backup-resume-validation.md` and `docs/regional-validation.md`.

The January regional reader supports variant A only. Reserve strictly
below EUR 30 through confirmed resource release, including a sample of
at most EUR 1. Count all elapsed time from preflight toward the sample
and total limits. Never refresh the budget on retry. Bind each attempt
to a fresh nonce and require independent release of its predecessor.
Local cutoff and SQLite probes cannot prove the live control plane,
durability or rollback protection. Require separate approval for paid
proofs. See `docs/regional-shutdown.md` and `docs/regional-volume-probe.md`.

Backup location validation is bounded and best effort. Before target
initialization or locking, the provider rejects known overlap between the
selected source subtree and the whole writable target root, including history,
metadata, and staging. Protect source descriptor and initial policy read
locations as well, while allowing a selected source and target to be siblings
below the descriptor root. Resolve known filesystem links and existing ancestor
components without scanning trees, reading payloads, probing remote services,
or writing markers into the source. Unknown aliases, unsupported ancestor
comparison semantics, and cross-provider mappings do not alone prevent backup;
they are not proof of separation. Ordinary I/O failures still propagate, and
destination namespace validation remains strict.

Use existing source traversal to detect additional overlap as it becomes known.
Providers mark detected overlap with `ObjectStoreOverlapException`, optionally
inside their contextual exception. Detection stops subsequent source payload
reads and archive payload mutations, including within nested ZIP projections;
do not collect it as an ordinary recoverable source read failure. Retain prior
safe checkpoints and recovery markers, suppress unrelated removals, and do not
publish a successful replacement manifest. This does not add snapshot isolation
or change the stricter directory-link approval and cycle rules below.

`IObjectStore` should expose folder-local traversal rather than recursive flat
listing. The object store contract should answer "what files and immediate child
folders are inside this folder prefix?" so backup can compare source and target
incrementally and future traversal can parallelize child folders.

Current-live restore enumerates archive folders one level at a time and prunes
configured history and staging prefixes before descending. With a nested
history prefix, still traverse its ancestors and ordinary live siblings.
Reserved metadata filenames exclude exact objects, not similarly named virtual
folders. Preserve manifest coverage checks, hidden empty-folder-marker lookup,
provider path validation, and the separate destination safety traversal.

Providers that do not have real directories, such as Azure Blob Storage, should
emulate immediate child folders from object key prefixes. Do not rely on global
ordering of recursive object listings for backup correctness.

The filesystem provider rejects unapproved directory reparse points and
symbolic-link directories below an object-store root, including linked ancestors
of an otherwise ordinary directory. A linked directory that is intentionally the
configured store root remains supported. Inspect every existing descendant path
component for reads, listing, uploads, moves, guarded mutations, locks, and
staging; lexical containment alone is insufficient. Never silently omit an
unapproved link or interpret it as an empty or removed branch.

Source directory-link traversal can be approved only in the containing folder's
`.yabt-policy.json` , using `directoryLinks` keyed by the exact immediate child
name. Each entry has `behavior: "follow"` and a required `expectedTarget` ,
which is absolute or relative to the policy's physical containing directory.
Approval applies to source reads only, must be validated before reading a policy
inside the linked directory, and does not authorize file symbolic links or
mutations through descendant links. There is no CLI override. Archived/restored
policies remain payload and do not grant archive or restore-destination mutation
permissions. Such mutable layouts remain unsupported until physical ownership,
locking, and same-filesystem staging/historization can be preserved.

Detect source traversal cycles using physical directory identity along the
actual logical ancestor chain. Preserve ancestry across folder-local provider
calls and nested format projections. A source directory reached through two
noncyclic logical branches is included at both paths; do not use a global
visited set to omit the second representation. Cycles, unresolved or mismatched
targets, unavailable identity evidence, and link destinations overlapping
selected archive storage, source history, or staging are errors even when
traversal was approved. Directory identities are ephemeral operation evidence,
never durable archive metadata or an authoritative cache. Hard-linked files do
not create directory-recursion edges; archive-side hard-link handling is tracked
separately as R09.

Approved descendant links currently require local Windows directory identities
or Linux inode/mount identities. Refuse UNC participation and ambiguous Linux
bind-mount layouts until alias containment is supported; ordinary trees without
descendant links need no native directory identities for source traversal.
Writable filesystem controls still require file identity and link-count
evidence. Directory/link topology must not be changed concurrently by external
programs; path revalidation is not a handle-anchored sandbox.

Empty folders may be represented with the reserved marker file:

```text
.yabt-empty
```

The current `mirror` backup projection creates this marker for every empty
folder on every target, including filesystem targets, because the projection
contract emits objects rather than native folder-creation operations. The mirror
restore projection reverses the marker into a native directory. The ZIP handler
also stores a zero-byte marker entry for every native empty descendant and
reverses it into a native directory so packaging and restore preserve those
folders. The marker remains in the logical live branch while the folder is
empty, moves to history when that folder gains content or changes format, and is
hidden from normal YABT traversal. Treat it as durable YABT folder plumbing, not
ordinary user data or temporary cleanup residue.

Generated or replayable large content uses `ITemporaryContentFactory` and owned
`TemporaryContent`. Construction is seekable; sealing makes the bytes immutable
and permits independent readers. The owner and all reader leases must finish
before backing storage is released. Never dispose backing beneath a started
worker. Payload buffers default to an 8 MiB threshold and a shared 64 MiB
allocated-capacity budget per host. Spill immediately when either is exceeded,
including a single large write; zero forces disk. Spilled buffers remain on disk.
Trusted runtime settings are `TemporaryContent:MemoryThresholdBytes`,
`TemporaryContent:TotalMemoryBudgetBytes`, and
`TemporaryContent:TemporaryDirectory`. The directory defaults to OS temporary
storage and an override must exist. Disk failures propagate through contextual
I/O handling without an unlimited-memory fallback. Provider upload and restore
staging retain their same-filesystem placement. These payload settings do not
claim a bound on all process memory or impose a total payload-size limit.

Before temporary storage is used, provider-owned best-effort checks reject known
directories inside selected source data, archive storage, or restore destinations.
Recheck at content creation, spill, and index creation, including changed runtime
options. Approved source links must not lead to a directory containing active
temporary storage. A common OS temporary ancestor containing separate data and
scratch directories is allowed. Never put physical-path rules into generic
synchronization code. Keep index creation lazy until operation locations are
resolved and validated.

## Formats And Packaging

Folders may optionally be packaged before upload. Packaging is controlled by
metadata files inside folders.

The primary policy file name is:

```text
.yabt-policy.json
```

The policy file should use one provider-owned string value named `format` . Do
not model durable format names as C# enums.

Initial archive format handlers:

- `mirror`
- `zip`

Do not differentiate durable `ArchiveFormat` and `PackageMode` concepts.
Different folder representations are archive formats. Do not implement an `auto`
format initially.

Each archive format handler owns its format name and both transformations:
backup projects a source folder plus policy into an intended archive
representation, while restore receives the complete artifact group for one
projection and reverses it into logical files, native directories, and possibly
more provenanced artifacts. Format handlers validate their own portable
representation, such as ZIP entry paths and linked entries. Cross-artifact path
collisions, destination-specific validation, historization, target comparison,
and delete handling belong to the archive synchronizer, not to the format
handler.

A handler whose artifacts replace their source folder beside that folder must
emit nonempty, complete projection provenance for every artifact. All artifacts
for that logical folder share one logical path, format, format version, and
projection id, and use distinct artifact roles. A successful current backup must
never create a packaged-root manifest without one complete root projection
group.

The bidirectional format contract is `IArchiveFormatHandler` . Its explicit
`ProjectBackupAsync` and `ProjectRestoreAsync` methods share
`ArchiveProjectedObject` as the logical desired-file representation. A restore
projection may own disposable staging for as long as its projected objects can
be opened. Do not keep a central format registry in `Yabt.Core` .

Package artifacts should be immutable and use deterministic content- or
manifest-addressed names:

```text
<folder-name>.<hash-algorithm>-<full-manifest-or-content-hash>.<extension>
```

Example:

```text
Vacation.xxh128-l4fjobirfl7o15l1ofkd5d7m0s.zip
```

Do not put the projection or package creation time in the package artifact name.
Creation time belongs in the manifest, while synchronization history paths
record when a live artifact was replaced. Any creation time embedded inside a
package must be stable for that content version rather than regenerated on every
projection, so it does not make the package vary on every run. YABT-owned JSON
hash values use the full 128-bit xxHash128 value encoded as canonical unpadded
Base64URL. Package file names encode the same full value as lowercase unpadded
Base32hex so their identity remains stable on case-insensitive file systems. The
current ZIP handler hashes a logical representation containing ordered source
paths, archived lengths and modification times, versioned per-object change
fingerprints, and output-affecting compression settings. A normal file
fingerprint stores its known length and exact UTC modification time directly in
a canonical human-readable string; incomplete metadata falls back to a provider
content hash or a byte scan. Do not truncate the aggregate hash to an arbitrary
short prefix. An unchanged logical source manifest should produce the same live
object key, while changed logical source manifests produce new immutable keys.
Older package versions should remain preserved in history. Provider-supplied
checksums may use provider-owned algorithms and must not be treated as
comparable unless their algorithm is known.

When a subfolder is packaged, place its package artifact and adjacent metadata
directly in the logical parent folder. Do not create a target folder
corresponding to the packaged source folder. Packaging the selected root still
places its artifacts at the target live root.

The adjacent package manifest is the visible archive-side folder metadata. Place
it in the same parent target folder as the package artifact. Keep the
source-side policy inside the source folder so it moves naturally with that
folder.

The exact `.yabt-policy.json` source object travels through its folder
representation and reappears on restore. For a ZIP folder it is stored as a
normal ZIP payload entry, while the adjacent package manifest also contains the
parsed canonical policy snapshot needed to understand the artifact without
opening it.

## Manifests

Each ZIP projection has:

- A package named `<package-name>.zip`.
- An adjacent manifest named by appending `.yabt-manifest.json` to the complete
  package filename.
- An embedded manifest at the reserved ZIP entry `.yabt-package-manifest.json`.

The adjacent and embedded manifest bytes must be identical. The manifest is
versioned, self-hashed JSON and includes the root-relative logical source path,
deterministic creation time, format and format version, projection id, package
filename, canonical policy snapshot, total bytes, and ordered entries. Every
entry records its kind, logical relative path, stored ZIP path, exact UTC
modification time, length, and actual-byte content hash. Entries that contain
another format projection also carry that projection's logical path, format,
format version, projection id, and artifact role.

Package manifests must not contain the finished package's content hash because
embedding that value would create a hash cycle. The root live change manifest
binds the actual package and adjacent-manifest bytes instead. Restore first
validates the adjacent manifest and uses its entry evidence to plan lazily.
Before any needed payload is written, it validates the complete package plus the
identical embedded manifest and validates every staged output against its
manifest hash. Projection provenance lets the synchronizer group package
artifacts and recursively reverse nested format projections without guessing
from file extensions.

Artifacts with the same projection provenance are one consistency unit. When any
member must be created or replaced, backup must revalidate every sibling that
matched only fast evidence against the same handler materialization before
publishing the live change manifest. A successful backup must never leave a
package from one materialization beside a manifest from another. A ZIP
projection containing no file payload must still validate its complete package
and byte-identical embedded manifest before restore may mutate the destination;
a current YABT ZIP manifest cannot have zero entries.

Package, live-change, logical-state, and history manifests grow with file count
and have no small-document byte limit. Parse and validate one entry at a time,
retain replayable entries and lookup/sort indexes in disposable temporary
storage, and stream canonical hashing and serialization. Dispose returned
manifest models after their consumers finish; their entry storage is owned.
Do not recreate document-wide byte arrays or entry snapshots in readers/writers.
Memory may scale with one entry or a policy snapshot, not total manifest bytes.

`TemporaryIndex` uses Microsoft.Data.Sqlite only for operation-owned scratch
collections. One operation shares one private database and bounded page caches
across nested projections and manifests. It is never archive metadata, a durable
cache, or exclusive evidence. The existing JSON and Brotli formats remain the
source of truth. Provider equality belongs to the provider; temporary indexes
must preserve exact original spellings while applying that equality to lookups.

ZIP construction spools central-directory records while streaming standard
ZIP64 output using framework Deflate compression. Restore indexes the central
directory once per staged package and opens independent validated entry ranges.
Keep ZIP64 count/offset support, CRC/length validation, local/central header
agreement, and adjacent/embedded manifest byte identity. The v2 ZIP fingerprint
domain separates these generated bytes from the preceding writer: the next
backup can historize old packages and produce new deterministic names once.
Existing valid archives remain readable.

ZIP metadata timestamps use the deterministic exact source timestamp when it is
representable. Clamp only the ZIP header value to the 1980 through 2107 DOS
range when necessary; keep the exact UTC timestamp in the adjacent and embedded
manifest and restore from that manifest value.

Manifest JSON is human-readable, canonically ordered, and deterministic.

## Metadata

Per-folder metadata files define intent and configuration, not operational
state.

Metadata files should move with folders and survive reorganization.

Operational state belongs in disposable cache only.

The root change manifest is durable, human-readable comparison evidence rather
than operational state or a disposable cache. Its logical content is JSON and it
may be stored as `.yabt-change-manifest.json.br` using standard Brotli
compression or as plain `.yabt-change-manifest.json` . Schema version 3 records
the provider-owned root format, optional exact root-descriptor content hash and
length evidence, and each live-relative artifact's fingerprint, actual-byte
content hash, optional artifact length, and optional projection provenance.
Provenance groups the artifacts of one format projection and records their
root-relative logical path, provider-owned format, positive format version,
projection id, and artifact role. Do not duplicate a normal file's length or
modification time outside its readable `stat-v1` fingerprint. Record a separate
optional artifact length only when the format handler cannot report the produced
object's length, such as for a lazily built ZIP; this preserves quick
target-truncation detection. Do not use target-native modification time as a
substitute for the persisted source-derived fingerprint.

The root change-manifest reader accepts schema versions 1 and 2 written by
earlier development builds. Version 1 lacks root-format evidence; restore may
use it only when the representation is unambiguous. Version 2 adds `rootFormat`
but has no root-descriptor evidence or projection provenance. A successful
current backup upgrades either version to schema version 3, whose entries all
require actual-byte `contentHash` evidence. Fields introduced by a later schema
are forbidden in earlier documents even when their JSON value is `null` . During
MVP development, accept only these explicit compatibility versions and the exact
current metadata filenames and hash formats; do not add other legacy aliases or
migrations unless Leo explicitly requests them.

After restore, the filesystem destination has a separate plain
`.yabt-logical-state-manifest.json` with document type
`yabt.logicalStateManifest` . Each canonical entry records `logicalRelativePath`
, the destination's current canonical `stat-v1` fingerprint, and the desired
actual-byte `contentHash` . Its self-hash and
`.yabt-logical-state-manifest.invalid` transaction marker make it safe only as
quick, rebuildable evidence. It never replaces the restored files as the source
of truth.

## Change Detection

Normal `backup` and `verify` use the root change manifest and versioned metadata
fingerprints to avoid opening unchanged objects. A normal file fingerprint is
the human-readable `stat-v1:<UTC timestamp>:<length>` string. Keep
`ChangeFingerprint` distinct from `ContentHash` : the fingerprint records
quick-change metadata while the xxHash128 content hash covers the actual
projected artifact bytes. xxHash128 provides fast accidental-change detection
with a very low probability of an accidental collision; it is not intended as a
cryptographic or adversarial integrity guarantee.

Do not store literal file contents in change manifests, even when a file is
shorter than its hash. Small files may contain passwords, tokens, or other
secrets, and durable metadata must remain comparison evidence rather than backup
content.

Metadata fingerprints are not content proof. Same-length data whose timestamp
was preserved, and same-length target corruption, may pass a quick check.
`backup --byte-for-byte` , `restore --byte-for-byte` , and
`verify --byte-for-byte` must bypass the applicable fast match and read the
complete relevant contents. Missing timestamps, incomplete target length
metadata, absent or invalid manifest evidence, or changed fingerprints must fall
back to content reads. Do not use the ZIP-safe 1980 timestamp fallback as a
general change-detection timestamp.

A mutating backup that falls back to stream comparison must load each projected
source object only once. Retain the exact compared materialization in private
delete-on-close local staging and upload that snapshot if it differs; do not
reopen the source after comparison. This staging is ephemeral operation state,
not archive metadata or a durable cache, and it must not use the target
provider's `.yabt-tmp` namespace. Processed objects are staged individually, so
the current sequential synchronizer needs local temporary space for at most one
compared projected object at a time. Verification and dry runs do not need a
replay copy because they never upload. When ZIP input metadata is too incomplete
to identify an entry without reading its bytes, calculate that entry fingerprint
while copying the same read into the ZIP instead of scanning and reopening the
source file. ZIP package and adjacent-manifest bytes use shared spillable
content. `ArchiveBackupProjection` owns that content until every group consumer
finishes. Complete sibling consistency checks when the last artifact is
processed, then release the group and its nested projections. Explicit mirror
scopes recurse into their children without releasing unrelated siblings. Keep
one ZIP creation session open through the embedded manifest. Eager and nested
packages may require several temporary files simultaneously; memory remains
bounded by the shared payload budget. Always dispose projections on failure or
cancellation, without releasing storage underneath a started materialization.

Store the live change manifest at the archive root, outside an explicit
`livePrefix` , with logical live-relative entry paths.
`changeManifestCompression` in `.yabt-root.json` accepts `brotli` or `none` and
defaults to `brotli` . Writers leave exactly one configured live representation,
but readers always inspect both `.yabt-change-manifest.json.br` and
`.yabt-change-manifest.json` . When both exist, trust them only if both validate
and have the same logical self-hash; otherwise require full comparison. Treat
both names and `.yabt-change-manifest.invalid` as reserved internal metadata
when `livePrefix` is empty. The invalidation marker protects recovery while
untrusted representations are being discarded; readers must not trust manifest
evidence while it exists. Delete every obsolete root change-manifest
representation instead of moving it to history, write the replacement last, and
delete the root invalidation marker last. A successful mutating backup must
never historize a root change manifest or its invalidation marker. Do not add
legacy cleanup that scans history for such metadata left by earlier MVP builds
unless Leo explicitly requests it. A mutating backup should discard and rebuild
invalid or conflicting manifests; byte-for-byte comparison must remain usable
without trusting them.

Normal restore may trust a valid destination logical-state entry without opening
the destination file only when the current filesystem `stat-v1` fingerprint
matches and the desired content hash equals the recorded hash. Otherwise hash
the destination file. `restore --byte-for-byte` bypasses this shortcut and
validates every desired archive output in the same bounded per-file work
pipeline. Stage each new or changed file once under the destination's reserved
`.yabt-tmp` , calculate and verify its length and content hash during that
write, historize only the live representation that blocks that validated file,
and atomically move the staging file into place. Bound concurrent preparation
and temporary storage by `RestoreMaximumConcurrency` , which defaults to 5.
Defer unrelated extra-item historization until every desired file has been
prepared and committed. A successfully committed file is a rerun checkpoint:
interrupted restore leaves invalidation evidence active, and the next run hashes
destination state and skips files that already match. Release format-projection
staging when its last dependent output has been prepared. When restore changes
live state and prior logical-state evidence exists, create the invalidation
marker immediately before the first live mutation; publish a rebuilt manifest
after the filesystem is reconciled and delete the marker last. A leftover marker
or invalid document disables quick evidence and causes content reads on the next
restore.

The current root-wide manifest avoids repeated byte scans but still performs
metadata traversal and O(total objects) manifest work. Architecture should allow
future folder-local or sharded manifests, Synology btrfs snapshot diffing,
filesystem event monitoring, and incremental reconciliation for millions of
files. Any cache remains disposable and non-authoritative.

## Logging

Log each logical user-data creation, change, live removal or historization,
restore write, and history deduplication at information level. Dry runs use the
same level with wording that clearly says the action would occur. Log unchanged
decisions and every object-store read, existence check, or folder listing at
debug level. Physical reads, writes, moves, and deletes of YABT-owned metadata
and plumbing, including descriptors, policies, manifests, references,
invalidation markers, `.yabt-empty` , and `.yabt-tmp` , also belong at debug
level. Important metadata validation or recovery problems may still be warnings.

Emit information-level action messages from the synchronization or maintenance
layer that understands the logical operation. Keep raw provider operations at
debug level so one logical change does not produce duplicate information
messages. Trace remains appropriate for method entry and lower-level control
flow.

The CLI writes information and higher messages to the console. Opt-in file
logging additionally captures debug and higher messages in one unique new file
per command invocation. The default directory is `%LOCALAPPDATA%\Yabt\Logs` on
Windows, `$XDG_STATE_HOME/yabt/logs` or `~/.local/state/yabt/logs` on Linux, and
`~/Library/Logs/Yabt` on macOS. A caller may choose another path. Resolve the
command's local roots before opening the log and reject any path overlap with
the command source, selected filesystem archive, or restore destination, so
logging cannot become synchronization input, mutate archive data, or block
creation of a root. Do not implement automatic log retention unless explicitly
requested.

## Initial Technical Stack

- .NET 10
- C#
- Microsoft.Extensions.Hosting
- Microsoft.Extensions.DependencyInjection
- Microsoft.Extensions.Logging
- System.Text.Json
- Azure.Storage.Blobs SDK
- WebDAV client support, to be selected when implementation starts

Prefer async APIs throughout.

Enable nullable reference types and analyzers.

## Repository Structure

Expected high-level folders:

- `src`
- `tests`
- `docs`
- `spec`
- `examples`

Expected source projects:

- `Yabt.Common`
- `Yabt.Core`
- `Yabt.AzureBlob`
- `Yabt.FileSystem`
- `Yabt.WebDav`
- `Yabt.Format.Mirror`
- `Yabt.Format.Zip`
- `Yabt.Packaging`
- `Yabt.Metadata`
- `Yabt.Sync`
- `Yabt.Cli`

Project boundaries may evolve, but keep storage adapters, domain models,
metadata handling, packaging, sync orchestration, and CLI concerns separated.

## Synchronization Implementation

`ArchiveSynchronizer` is the public command facade. Keep backup and verification
in `ArchiveBackupOperation` and restore orchestration in
`ArchiveRestoreOperation`. `RestorePlanner` owns projection expansion, desired
namespace validation, and the disposable `RestorePlan`; `RestoreReconciler`
compares that plan with destination state. `RestoreExecutor` owns the bounded
preparation/commit pipeline and must drain started workers before releasing
staging, projection resources, or the archive lock.

`BackupTargetReconciler` handles target traversal, representation conflicts, and
historization selection. `ArchiveContentTransfer` owns byte comparison and
validated upload preparation. Native paths, namespace semantics, staging, and
location checks remain provider responsibilities.

`IArchiveBackupFolderProjector` optionally supplies a complete immediate folder
namespace as an owned `ArchiveBackupWorkUnit`. Paths are relative to the selected
source root. Objects and child folders must be immediate children of the unit;
never start its writes while its listing is incomplete. Mirror implements this
contract, including folders with explicit mirror policies. Finish each unit's
file processing before enumerating its ordinary descendants. The disposable
`BackupFolderTraversal` stores the child-work frontier and desired-folder
membership in temporary indexes and uses disposable durable progress only to
prioritize freshly discovered work.

Validate sibling files and directories together before unit mutations. Reuse
provider-owned prospective namespace semantics for recreated descendants during
dry runs and verification; mutating traversal uses the resulting live namespace.
Package groups remain consistency units even when a handler exposes artifacts
through several folder units: count the complete group before consuming any
member, and route release to its actual owner by projection identity. Selected
root packages and handlers without the optional folder contract retain complete
projection preflight. Keep unrelated cleanup and successful manifest publication
behind the operation-wide success barrier.

Nested beside-folder projections must emit immediate sibling artifacts or
descendants inside their registered source-folder scope. Reject deeper outputs
in unrelated sibling namespaces rather than silently losing them during source
traversal. Built-in ZIP artifacts are immediate siblings.

`IArchiveRestoreFolderProjector` supplies folder-local plain restore projection.
Current-schema mirror restore validates the root manifest and destination safety,
indexes manifest entries by folder on disk, and applies complete immediate units
through the bounded file pipeline. One `RestoreMutationSession` owns history and
invalidation for the operation. A successful folder completes local progress only
after its files and directory effects succeed. Later errors preserve earlier
commits and suppress unrelated cleanup and final publication. Bind restore
progress to the current archive manifest hash. Adjacent package artifacts form a
complete owning subtree unit, including every nested projection. Defer its root
directory creation and blocker moves until package validation. Reject output
outside its ordinal logical subtree and package/plain ownership collisions.
Selected root packages, legacy manifests, and scattered custom groups retain
complete-plan fallback.

Checkpoint each complete immediate backup package group after every sibling
artifact and consistency revalidation succeeds. Prioritize unfinished groups
within the already validated containing folder; rediscover all artifact names
first. Nested ZIPs belong to their outer stored group. Do not persist compressor
state or partial package bytes. Validate package evidence before directory-only
mutations even when every file already matches. Preserve structural ancestors of
a nested destination history prefix and reconcile only their ordinary siblings;
never historize an ancestor into its own history subtree.

Manifest I/O belongs to `ArchiveManifestStore`. `BackupManifestTransaction` and
`RestoreManifestTransaction` are operation-owned state, never singleton mutable
state. They borrow manifest models from their callers and do not clean up
markers on failure or disposal. Preserve their distinct completion order: backup
publishes live evidence before completing history recovery; restore completes
history recovery before publishing logical-state evidence. Keep all existing
source-read failure gates and deferred unrelated removals when changing these
components.

## Algorithm And Memory Scalability

Mutating operations may retain disposable machine-local progress in the private
per-user YABT progress directory. `Sync:ProgressEnabled` defaults to true;
`ProgressDirectory` overrides the location, `ProgressFlushUnitCount` defaults to
32, and `ProgressFlushIntervalSeconds` defaults to 5. Flush at completed-unit
boundaries and on controlled disposal; a crash may require repeating the last
batch. Journal failures warn and fall back to fresh discovery. Reject configured
locations overlapping operation data through the existing provider-owned checks.

Progress stores only scheduling hints, never payloads, credentials, authoritative
metadata, or commands to replay. Bind it to provider-owned opaque source/target
identities and operation settings. Rediscover from the root and validate current
ancestor policies; prioritize pending subtrees before revalidating completed
branches. Never jump directly to saved descendants or skip a completed unit's
current validation. Complete-unit records and the discovered child frontier are
atomic. A collected read failure or unfinished artifact consistency group cannot
complete a unit. Remove the journal only after final manifest publication and
history recovery succeed. Dry runs and verification do not open journals.

The journal is an optional local optimization. Unsupported providers without
`IObjectStoreOperationIdentity` use fresh traversal. Provider identities describe
configured locations; they are not physical-alias or snapshot evidence. The
configured local state directory is trusted per-user state and must not be
modified concurrently by other software.

For backup recovery, measure archive payload bytes separately from metadata
and time to first useful work. Unchanged objects with validated source and
target version evidence should require no archive payload download. Preserve
explicit byte verification and never infer identity from a completion flag.
See the [resume proposal](docs/backup-resume-validation.md) for the planned
implementation and the limits of existing checkpoints.

Actively review algorithm cost when implementing or changing code. Consider file
count, directory count, path depth, payload size, provider calls, and retained
memory. Identify repeated full-collection scans inside per-file/per-folder loops
and replace them with suitable lookup, ordering, or streaming algorithms. A
bounded small collection can remain a simple scan; avoid adding abstractions
without a concrete cost or ownership benefit.

Use operation-owned `TemporaryIndex` collections for potentially large lookup
and sort state. Reuse their bounded SQLite page cache rather than adding an
unbounded RAM dictionary beside a disk-backed collection. These indexes are
rebuildable scratch state, never durable archive truth. Preserve exact logical
names and use the provider's comparer where destination equivalence matters;
SQLite's built-in text collations do not define filesystem semantics.

Restore history lookup probes the desired path and its ancestors, retaining
original move order. Exact files/folders and ancestor files can block a file
commit; ancestor folders do not. Mark moves completed only after successful
historization, and defer unrelated extras until desired writes succeed. Directory
classification uses indexed membership. Backup cleanup likewise probes strict
ancestors while keeping exact objects distinct from same-named folder prefixes.

Cover scaling fixes with deterministic work-count regression tests, including
caller-level coverage where a repeated outer scan could return. Use elapsed time
and peak memory as measured evidence, not fragile unit-test thresholds. State
remaining file-count-dependent memory explicitly; bounded payloads or indexes do
not imply bounded total process memory. Preserve cancellation, resource ownership,
provider path semantics, and recovery ordering when improving algorithms.

Restore final-manifest creation uses folder-local destination listings and
disk-backed desired-hash, duplicate-detection, and output-entry indexes. Keep
final stat evidence fresh after commits and cleanup without rebuilding a
whole-tree in-memory destination dictionary or reopening payloads. Missing files
and incomplete listings prevent successful logical-state publication.

## Testing

Use MSTest for unit tests.

Maintain a separate test project for each tested main project. Name test
projects by appending `.Tests` to the tested project name, for example
`Yabt.Format.Mirror.Tests` for `Yabt.Format.Mirror` .

A shared test assembly is acceptable only for shared test helpers or tests that
address a corresponding shared production project directly.

Use `Yabt.Tests` for shared test helpers such as in-memory object stores and
other test infrastructure. `ObjectStoreContract` supplies reusable provider
behavior cases. Controlled HTTP fixtures exercise the actual Azure SDK and
WebDAV provider, but do not substitute for deployed-service or native Linux
acceptance; report those environments separately.

On CodexSandbox01, reuse the dedicated `yabt-linux` Docker Compose environment
through `tools/linux-acceptance/Invoke-LinuxAcceptance.ps1`. It imports a clean
committed snapshot and runs the Release solution as an ordinary Linux user.
Keep its checkout, fixtures, journals, temporary content, and package cache on
the single `yabt-linux-workspace` volume. Preflight verifies the actual Linux
filesystem; do not substitute Windows bind mounts or the container's OverlayFS
layer. Retain and inspect the exported acceptance summary, including required
case outcomes and individual skip reasons. Report this as Linux/ext4 acceptance
under Docker Desktop/WSL 2, separately from deployed Azure/WebDAV acceptance and
performance measurements. Manage only YABT's Compose resources; the Docker
engine also serves DSA. See `tools/linux-acceptance/README.md` for usage.

Use `tools/synology-acceptance/run-smoke.sh` for isolated native NAS CLI checks.
It requires a fresh synthetic fixture directory on actual Btrfs and ordinary
user execution. Its explicit ext4 development mode does not establish Synology
acceptance. Keep payloads read-only and scratch, progress, restored files and
test results inside the dedicated test workspace. Do not mount live shares
writable or reuse unrelated containers. The inspected DS1817+ runs Linux
3.10.108 and Docker 20.10.3: CPU affinity and memory limits work, while CPU quota
and PID limits are unavailable. Basic .NET 10 CLI and filesystem checks passed;
this does not establish support for every kernel-dependent feature. SDK tests
under a numeric UID need a private `XDG_RUNTIME_DIR`. See the runner README and
the deployment assessment for exact acceptance scope and remaining checks.

The live-data metadata inventory on 2026-11-02 triggered or coincided with a
confirmed NAS kernel panic while traversing the encrypted share. Persisted
crash records show Btrfs delayed-reference/inode-update failures followed by a
watchdog hard lockup; they do not identify the initiating userspace operation.
Keep broad live-data scans and real-data pilots deferred while the cause and
recovery plan remain unresolved. Low priority and metadata-only access do not
prove low impact: eCryptfs enumeration can update lower-filesystem access
metadata even when the upper directory uses `O_NOATIME`. Upstream behavior is
evidence of a possible mechanism, not proof for Synology's patched kernel.
Preserve diagnostic evidence, inspect existing status without starting repairs
or stress tests, and distinguish the automatic post-crash scrub from an
agent-started operation. See the dated incident section in the deployment
assessment. Raw logs and private inventory paths stay in ignored local artifacts.

Deployed-service acceptance credentials belong outside the repository in
`%USERPROFILE%\.yabt\service-acceptance\providers.local.json` on this VM. Keep
this location outside AppData to avoid MSIX app-data redirection. See
`tools/service-acceptance/README.md` for initialization and provider fields.
Load secrets programmatically without printing their values, and keep raw
remote-service diagnostics private until redacted. The ordinary Linux test
runner does not consume these credentials or contact deployed services.
Use `tools/service-acceptance/Invoke-ServiceAcceptance.ps1` for explicitly
requested deployed Azure/WebDAV acceptance. It runs isolated provider and
synchronization cases on Windows or a temporary companion Linux container.
Retain raw output only in the private results directory; export only the
allowlisted acceptance summary to repository artifacts. A successful run must
include every required case and successful cleanup of each owned remote
subtree. Failed fixtures remain for diagnosis; never delete the configured
container/base folder or unrelated data. These cases do not substitute for CLI
provider-resolution, cloud crash-recovery, or performance acceptance.

## CLI

Command surface:

- `backup`
- `restore`
- `scan`
- `verify`
- `verify-restore`
- `pack`
- `reconcile`
- `deduplicate`

`backup` , current-live `restore` , `verify` , and history-only `deduplicate`
are implemented. `sync` remains a compatibility alias for `backup` ; new code
and documentation should use `backup` . Restore requires a valid live change
manifest and reconciles a filesystem destination to the selected live archive
state. Leave byte-identical files untouched. Prepare, validate, historize, and
atomically commit desired files individually through a bounded concurrent
pipeline; never retain every changed output until the whole archive has been
read. Move unrelated extra files and folders to the destination's history prefix
only after all desired writes succeed. Restore both mirror and ZIP file
timestamps from durable exact metadata rather than provider upload or ZIP DOS
timestamps. Recursively reverse nested format projections using manifest
provenance and refuse path collisions or case-sensitive archive paths that
cannot be represented distinctly on the destination filesystem. Restore the
exact archived root descriptor according to the mismatch rules above, invalidate
and remove any destination live change manifest when live state or root metadata
changes, and rebuild the destination logical-state manifest transactionally.
Restore does not yet select historical archive versions. Keep scan, pack, and
reconcile behavior scaffolded until their semantics are designed.

`backup` and `restore` enter a common direction-selected archive operation
boundary and then use direction-specific preparation and application pipelines.
Both pipelines share format handlers, desired-object reconciliation, and
historization where their safety requirements permit. Backup retains its
at-most-one replay object bound. Restore performs root-wide manifest validation
and destination safety traversal, then applies mirror work units through bounded
object-level preparation. Selected root packages, legacy manifests, and scattered
custom projections retain complete-plan preflight. Each validated file commit
remains a recoverable checkpoint.
Direction-specific action consumers remain appropriate inside the shared
reconciliation pipeline.

`verify-restore` is read-only and compares filesystem trees byte-for-byte.
Treat unavailable entries on either side as uncompared before classifying
source-only or restore-only items. Never infer absence from an incomplete
directory listing. Count each uncompared relative path once using ordinal
identity, preserve every side's failure reason, and continue comparing readable
siblings. Any uncompared path makes verification nonidentical regardless of
logging level. Descendant directory links remain unavailable and are not
traversed by this verifier.

## Coding Style

- Follow idiomatic modern C#.
- Prefer small, explicit domain records and interfaces.
- Keep Azure-specific types out of `Yabt.Core`.
- Keep any future cache concerns out of durable model code.
- Use async APIs for I/O and cloud operations.
- Use `System.TimeProvider` instead of custom clock abstractions.
- Use `System.Text.Json` for repository metadata formats.
- Use provider-owned string constants for durable JSON identifiers such as
  format names and object store kinds. Avoid C# enums for these values.
- Keep the base `YabtException` in `Yabt.Common` ; each YABT assembly should
  expose its own `YabtXxxException` derived from it.
- When catching lower-level exceptions, catch the base `Exception` type directly
  and wrap it with the assembly-specific YABT exception only when the wrapper
  adds useful operation context such as object keys, metadata paths, provider
  operation names, or recovery state. Do not catch SDK- or provider-specific
  exception types such as Azure `RequestFailedException` solely to wrap them,
  and do not use exception filters as a fallback. This intentionally accepts
  deeper inner-exception chains when multiple layers add useful context.
- Do not replace scaffold `NotImplementedException` throws with YABT exceptions.
- When intentionally ignoring expected cleanup exceptions, log them at debug
  level instead of leaving an empty catch block.
- Favor deterministic, inspectable behavior over clever hidden state.
- Add abstractions when they protect architectural boundaries or simplify real
  complexity.
- Avoid speculative implementation beyond the requested scaffold.
- Put implementation classes and their satellite helper classes in a child
  namespace named `Implementation` .
- Implementation and satellite helper classes should be `internal` unless a
  stronger restriction is possible.
- Put extension method classes in the namespace of the extended type, such as
  `Microsoft.Extensions.DependencyInjection` for `IServiceCollection`
  extensions.
- Suppress `IDE0130` on extension method files whose namespace intentionally
  differs from the folder structure.
- Avoid duplicate class names even across different namespaces or projects.
  Prefer descriptive names such as `YabtSyncServiceCollectionExtensions` .
- Prefer providing defaults for optional parameters and record constructor
  parameters.
- Prefer nullable collection parameters when the collection is optional.
- Place `using` directives before the file-scoped namespace in all C# files.
- Prefer primary constructors where applicable. If a primary constructor
  parameter is used as the backing field, name it with the same underscore
  convention as a private field, for example `_logger` .
- Put the opening and closing parentheses on their own lines if the parentheses
  scope spans across multiple lines, including declarations, definitions, method
  calls, constructor calls, and record construction.
- Prefer `IEnumerable<T>` for collection parameters in record types unless a
  stronger read-only collection interface is specifically needed.
- Prefer `IEnumerable<T>` collection parameters over `params` arrays for helper
  methods unless the call-site ergonomics clearly justify `params` .
- Prefer collection expressions such as `[]` over `Array.Empty<T>()` ,
  `Enumerable.Empty<T>()` , and similar empty collection helpers.
- Do not use fully qualified attribute names; add an appropriate `using`
  directive instead.
- In multiline expressions, keep operators at the end of the line rather than at
  the beginning of the continuation line, including null-coalescing,
  conditional, arithmetic, Boolean, and fluent-chain operators.
- Use target-typed `new` when the constructed concrete type is clear from
  context.
- Use frozen collections, such as `FrozenSet<T>` and
  `FrozenDictionary<TKey, TValue>` , for conceptually static or rarely rebuilt
  collections.
- Do not buffer an `IEnumerable<T>` or `IAsyncEnumerable<T>` with `ToArray()` ,
  `ToList()` , or similar unless the result is enumerated multiple times,
  indexed, counted, or needs a stable snapshot.
- Use an intermediate local variable for complex `foreach` and `await foreach`
  source expressions.
- Keep each top-level type in a file named for that type.
- Prefer expression-bodied members for simple methods that only return one
  expression.
- Prefer `Yabt.Common.Check.NotNull()` for constructor null guards.
- For lambda parameters, choose names that make it hard to accidentally use an
  outer-scope value; when wrapping cancellation-aware callbacks, prefer the
  conventional `cancellationToken` name in a scope where it can be used
  unambiguously.
- Short single-statement `if` and `else` blocks may stay on one line when that
  is more readable.
- Always set a default for `CancellationToken` parameters in public methods.
- Omit cancellation token arguments when the called API provides a default and
  there is no meaningful token to pass.
- Pass `default` instead of `CancellationToken.None` when an explicit
  cancellation token argument is required and no real token is available.
- Cancellation of synchronous operations wrapped by `YabtTask.Run` cancels
  waiting, not the underlying operation. The abandoned operation may finish or
  fail later.
- Filesystem mutation workers must never abandon their callers. Use the
  provider's `FileSystemMutation.RunAsync` so cancellation can prevent a worker
  from starting, while a started worker keeps its staging and archive lock until
  completion. Return the actual success, acquired resource, or failure before
  observing cancellation at the next operation boundary. Keep preparation such
  as conditional-lock waits and hashing cooperatively cancellable.
- Always observe exceptions from abandoned operations. Log them at debug level
  when they are otherwise ignored.
- Treat cancellation as an ordinary failure unless a caller explicitly needs to
  distinguish it. Use `IsCancellationException()` for that case.
- Do not log an exception at a layer that throws a new contextual exception
  containing it. Log failures only when they would otherwise be discarded.
- Chunked async enumeration may observe cancellation only at chunk boundaries.
  Buffered items may still be yielded after cancellation is requested.
- For classes that have an `ILogger` , add a simple
  `_logger.LogTrace(nameof(MethodName));` at the start of each method.
- Use source-generated `[LoggerMessage]` logging methods instead of direct
  `_logger.Log...()` calls whenever the direct call would trigger CA1873. Prefix
  generated logging methods with `Log` , implement them as `ILogger` extension
  methods, and call them like `_logger.LogSomething(...)` . Prefer focused
  internal partial logging helper classes near the consuming implementation.
- Define every `[LoggerMessage]` event ID as a named `const int` in
  `Yabt.Common.YabtEventIds` and reference that constant from the attribute.
  Keep all YABT event IDs centralized there; do not inline numeric event IDs in
  logging helpers.
- Keep an empty line after method declarations or definitions.
- Keep line endings consistent. Follow `.editorconfig` and `.gitattributes` ;
  text files in this repository should use CRLF unless a file-specific rule says
  otherwise.
- Options classes should use nullable properties, including value types where
  applicable.
- Resolve options defaults in consumers or through explicit helper methods such
  as `GetEffective...` ; do not hide defaults in non-null property initializers.
- Use the `Microsoft.Extensions.Options` pattern for configuration where
  possible.
- Service registration methods should accept an optional
  `string? configSectionPath = null` and bind options from that configuration
  section when provided.
- Consumers of configurable options should use `IOptionsMonitor<T>` when they
  need to observe runtime option changes.
- Do not register clients that depend on reloadable options as singletons if
  that would freeze old option values.

## Solution File Hygiene

When adding non-code files outside project folders that are not excluded by
`.gitignore` , also add them to the Visual Studio solution as `Solution Items` .

If the files live under a repository folder such as `docs` , `examples` , or
`spec` , mirror that folder structure under the `Solution Items` solution folder
instead of flattening everything into the root.

Do not add files from `src` project folders to `Solution Items` . Add them to
the corresponding `.csproj` only when they are not already included implicitly
by the SDK.

Preserve Visual Studio-generated solution formatting and existing
solution-folder GUIDs where possible.

## Configuration

Deliberately small configuration and control documents have limits enforced on
actual consumed bytes, even when a stream reports no length or an incorrect
length. Root descriptors and folder policies default to 1 MiB each through
`Metadata:RootDescriptorMaximumBytes` and `Metadata:FolderPolicyMaximumBytes`.
Remote archive lock JSON defaults to 64 KiB through
`Sync:LockDocumentMaximumBytes`. These trusted runtime options may raise the
limits; a document cannot raise its own limit. Generated root descriptors and
remote locks must also fit their effective read limit. Preserve exact descriptor
bytes, including a UTF-8 BOM. Oversized documents are contextual errors, never
empty configuration. These limits do not apply to manifests whose size grows
with source file counts.


Prefer the configuration defaults provided by `Host.CreateApplicationBuilder`
and other framework builders. Do not explicitly clear or rebuild configuration
sources unless the defaults are insufficient.

Unknown optional configuration settings warn and are ignored. Recognized but
unimplemented optional settings also warn, explaining the effective behavior.
The built-in mirror and ZIP handlers do not apply `includePatterns` ,
`excludePatterns` , or per-folder `options` ; their warnings must explicitly
state that matching exclusions may still be archived and that ZIP uses runtime
compression settings. Preserve the exact source policy as payload.

Report the configuration file or runtime section and property path, without
logging setting values. Deduplicate each source/property warning within one
operation, including parallel traversal. Validate active policies through their
format handler before projection, including nested mirror folders. Policy
diagnostic provenance is transient and never changes durable JSON or hashes.
Archived policy snapshots are payload, not active restore configuration.

Root and layout readers own their known fields; providers own their extension
settings. Inspect provider settings when selected and runtime options when
consumed or reloaded. Inspect only registered YABT runtime sections, including
descriptor-selected Azure sections, not arbitrary host or third-party sections.
Keep malformed JSON, invalid known values/types, unsupported required formats
or providers, directory-link approvals, and integrity metadata strict. The
Azure root-store allowlist and credential restrictions remain strict, including
unused store declarations; permissive warnings must not bypass those rules.

## Inline Review Markers

Review marker comments in code carry specific meanings:

- `//FIX:` means the agent should automatically perform the described fix when
  it sees the marker, without requiring a separate explicit user request.
- `//ASK:` means the agent should automatically explain the stated question when
  it sees the marker, without requiring a separate explicit user request.
- `//TODO` comments are intended for the human maintainer. Ignore them unless
  the user explicitly asks to address TODO comments.

## Delivery And Feedback Workflow

Richard no longer performs routine manual code reviews. In this repository,
deliver completed task changes through focused commits and push them to the
configured upstream after the required checks pass. Do not wait for manual
review or another routine commit/push approval unless the user explicitly asks
for a different workflow for that task.

When implementing changes or addressing feedback:

- Treat the newest feedback as authoritative.
- Keep changes focused and easy to review.
- Do not rewrite unrelated files.
- Preserve user edits and Visual Studio-generated solution formatting.
- Summarize exactly what changed and what was verified.
- If a request affects architecture, update this file when the guidance should
  persist.
- Remove feedback comments when the requested change is fully implemented and
  verified, but keep the original feedback text in the commit message for
  historical context.
- Stage and commit only the completed task's changes, then push them to the
  current branch's configured upstream after the required checks pass.
- Preserve unrelated and concurrently changed work, including preexisting
  staged changes. Do not include that work in the task's commits or overwrite it.
- Report the final commit IDs, target branch and remote, validation results, and
  confirmed push result. If a real blocker prevents completion, report it
  precisely rather than claiming success.
