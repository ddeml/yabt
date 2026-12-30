# Recovery points for filesystem archives

A recovery point describes one successful full-root backup. A history
timestamp alone only identifies objects that left the live tree. Files
that survived many backups still belong to each of those points. A rename
appears as an old path in one point and a new path in a later one. Deleted
paths disappear from later points.

## Opt in

Use an isolated filesystem archive and a matching full source root. The
following fragment shows the relevant descriptor fields. Keep the existing
archive ID, creation time, location and store declarations.

```json
{
  "schemaVersion": 2,
  "recoveryPoints": true,
  "layout": { "livePrefix": "live", "histPrefix": "hist" }
}
```

The example reads payloads under `<source-root>/live`. Keep the descriptor
and root policy in the descriptor root. Changing a prefix changes what the
backup reads. Never simply change an empty live prefix to enroll an existing
dataset. Use a separate root with the intended layout. The selected store
must support guarded, atomic history moves. Only the filesystem resolver
currently declares this capability.

Use the same point-aware version for every writer. Schema 1 stays the
default. Schema 2 requires explicit enrollment and a nonempty live prefix.
Both prefixes must be disjoint from each other and from `.yabt-points`.
YABT refuses an unbound catalog containing unknown entries. Existing
history remains protected. Enrollment creates no retroactive points.

## Back up and restore

```console
yabt backup <source-root>
yabt points <source-root>
yabt restore <source-root> --point <id> --destination-root <empty-root>
```

Select a configured store with `--target-store-id` when needed. Use the
exact point ID printed by backup or listing. Listing reads commit headers
and reports UTC time and stored artifact count. A ZIP can represent many
files and have several artifacts. Listing alone says nothing about current
payload readability.

The source data can be offline during restore. Supply a descriptor root
that identifies the archive and resolves the selected store. Restore
recreates the exact descriptor saved in that point. A different existing
destination descriptor with the same archive ID and layout still requires
`--replace-root-descriptor`. Restore reconciles the entire destination
and may historize extras there. Use a separate, empty destination for a
recovery drill. Restoring into an enrolled archive is blocked.

Omit `--point` for current live restore. A historical restore uses the
chosen point even if a subsequent backup left the live manifest invalid.
The read-only view exposes precisely its artifact paths and implied folders
to the existing restore pipeline. This preserves ZIP roles, nested formats,
empty directories, policies in the payload and ordinary mirror files.
Missing evidence, damaged bytes or an ambiguous dependency fail the
affected operation. No automatic fallback selects a different point.

## What is verified

The first mutating backup compares existing objects in full and checks
stored content against the resulting change manifest. Before committing,
YABT rereads the final manifest and descriptor. It requires independently
materialized payloads. Newly captured bytes receive length, xxHash128 and
SHA-256 evidence. Subsequent backups can reuse proofs from a committed
point matching the current manifest and descriptor. They compare source
fingerprints and target lengths and modification times. An absent or stale
candidate forces a full comparison. A final live listing checks coverage.

Ordinary incremental runs assume exclusive archive ownership and reliable
change metadata. Same-size edits preserving timestamps may go unnoticed.
Use `backup --byte-for-byte` for fresh full comparison and read-back.
`verify` continues to check the current source against live. It creates no
point. Each opened historical payload is checked before use. Restoring
into an empty destination exercises the complete selected tree. Existing
matching files can otherwise be skipped. Use a stable source or a filesystem
snapshot when a single consistent instant across applications is required.

## Durable layout and interruptions

The catalog contains ordinary JSON under `.yabt-points`.

- `archive.json` binds the catalog to the archive and layout.
- `v1/commits/<id>.json` records UTC time, run ID, binding, exact descriptor
  digest, original manifest hash, root format, count and tree digest.
  Its uppercase SHA-256 digest is its ID.
- `v1/descriptors` keeps exact root bytes. Shared, content-addressed pages
  in `v1/pages` carry the complete ordered manifest entries and payload
  proofs. The page tree has bounded fan-out. Restore reconstructs and
  checks the original change manifest before reconciling the destination.
- `v1/locations` maps exact live paths and SHA-256 values to guarded history
  locations. The writer records the intended location before each file
  move and for all payloads before moving an entire folder. A reader can
  still use verified live bytes if the move has yet to happen. A retry
  may conditionally redirect a dangling intent after proving the bytes.
  Empty markers can be reproduced from their verified zero-byte evidence.
- `v1/candidate.json` is a disposable hint for the next backup. A hint
  cannot establish a successful backup on its own.

The archive writer publishes the create-only commit last, after successful
live publication and history bookkeeping. Each completed run gets a new
ID even when all pages are shared. If interrupted before this boundary,
rerun backup. Earlier commits remain usable. A crash after publication
can leave a valid point even when the caller missed the acknowledgement.
Check `yabt points` before retrying. No cleanup of incomplete pages,
unexplained history or older points is implemented. History deduplication
is blocked while the catalog owns dependencies.

Keep the entire archive together, including history, live, the descriptor
and the catalog. Immutable here means YABT never edits a published commit
or its pages. Checksums detect corruption. Protect the underlying storage
separately against unauthorized changes, device loss and ransomware.

## Resource use

The catalog avoids a second full payload copy per point. Backup performs
one additional live metadata traversal and reads new or changed target
bytes. Moving a folder records its descendants once. No backup or restore
searches all old timestamps for matching names. Disk-backed indexes keep
lookup state off the managed heap. Scratch use grows with the number of
entries. The historical reader verifies each payload in temporary storage
before exposing it. Allow scratch space for one complete artifact per
concurrent reader, in addition to destination staging and ZIP processing.
