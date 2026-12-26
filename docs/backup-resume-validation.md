# Backup resume without repeated archive downloads

Design proposal, 2026-12-19, updated 2026-12-26. The server-side Azure
history move is implemented and tested locally. Evidence for avoiding
repeated comparisons of committed files remains a separate proposal.

## What goes wrong today

The [resume measurements](incremental-resume-measurements.md) show that
prioritizing pending work reduces time to the next commit. Completed folders
still need validation. The current implementation loses a useful distinction
between a file we have already committed and an unknown file of the same size.

1. `OperationProgressJournal` persists paths, unit completion and the child
   frontier. `BackupFolderTraversal` visits unfinished work first and returns
   to completed folders. Neither component retains a file's content evidence.
2. `ArchiveBackupOperation` builds the next manifest in a temporary index.
   The initial seed has no published manifest. On a subsequent modifying run,
   `BackupManifestTransaction` invalidates the previous manifest and removes
   it. `ArchiveManifestStore` correctly refuses an invalidated manifest.
3. Without a trusted entry, `ArchiveContentTransfer.CompareProjectedObjectAsync`
   opens both streams for a same-length candidate. Equal files are read to
   EOF. The Azure provider calls `DownloadStreamingAsync`. Repeating this
   after every interruption can transfer the completed prefix repeatedly.

Earlier versions could also download and upload the old payload when a
synchronous Azure history copy failed. The new history path removes that
fallback. It does not prevent reads during comparison or verification.

## Capture successful writes

Introduce an optional provider capability for versioned observations and
conditional operations. Keep version tokens opaque outside the provider.
Scope each token to the store identity and exact object key. A version
identifies an observed object state. It cannot establish content equality
between different objects.

- Carry the observed version on `ArchiveObjectInfo` and opened content. In
  Azure, retain the ETag returned by both [listing paths][list]. Return the
  ETag from the acknowledged [upload][put] or [block list commit][commit].
  A later properties request could see somebody else's replacement.
- Hash the bytes already passing through `ArchiveContentTransfer`. Keep the
  existing xxHash128 for the manifest. For comparisons based solely on a
  source digest, also compute SHA-256 during the same pass. Validate complete
  consumption, length, source stability and successful close. Persist evidence
  only after the final write succeeds. Staging blocks and the pre-commit
  callback cannot establish success.
- A complete comparison can also produce evidence. Bind it to the version of
  the bytes actually read, using a conditional read against the listed
  version. A timeout with an ambiguous outcome leaves the object unproven.
- Store archive ID, layout, operation scope, provider identities, exact logical
  and stored paths, effective policy and format settings, source fingerprint
  and strength, projection and role, byte length, digests and target version.
  Include the scheme version. Never persist credentials or signed URLs.

Keep the SQLite scheduling journal disposable. Add independent immutable
recovery records under the reserved `.yabt-tmp` namespace. Group records
into bounded, checksummed pages indexed by folder and exact key. Use a
small versioned root and a paged index with copy-on-write updates. Load
only the ranges needed for the current work. A local `TemporaryIndex` may
cache lookups. Losing it must not require reading all payloads again.

Start with batches of up to 256 objects, 1 MiB of records or 30 seconds at
object boundaries. Flush after a large object (initially 256 MiB), before
controlled shutdown and at the end of a run. Measure these starting values.
Do not charge an extra request per small file or rewrite a growing index
for every batch. Keep single records and complete groups streamable.

Under the archive lock, create new pages first and conditionally advance
the root last. A lost acknowledgement requires rereading the root. A crash
can leave unreachable pages or committed objects without evidence. Only
validated reachable records are eligible. A corrupt page, wrong scope or
unsupported version invalidates the affected evidence. A checksum detects
accidental corruption. The same trusted-writer assumption as for manifests
applies. Conflicting writers or lost lock ownership stop the operation.

Retain the last valid evidence generation across successful runs. Layer new
records over it even when the previous change manifest is invalidated.
Compact changed ranges and reclaim only proven unreachable generations
after successful publication and history recovery. Existing manifest readers
ignore this optional state. Deleting it sacrifices speed only.

## Decide per object

Reopen the root and rediscover ancestors, policies and current immediate
children. Validate duplicates, links, overlap and the entire work unit's
namespace before mutation. Within that unit, prioritize missing independent
payloads ahead of expensive comparisons. Keep transition dependencies and
package consistency intact. Never complete a unit with outstanding checks.

1. If the current source revision and target version both match a valid
   record, reuse its manifest entry after checking paths, settings, lengths
   and projection. No source body, archive body or extra HEAD is required.
2. With a matching target version and uncertain source, hash the current
   source only. Capture the same read in private, spillable replay storage
   for a mutating backup. On a digest and length match, rebuild the entry
   using the current source fingerprint, including timestamp-only changes.
   Otherwise upload that exact materialization after guarded historization.
   Never reopen the source after comparison. Keep the one-object disk bound
   for mirror comparisons and surface insufficient scratch space safely.
3. Filesystem length and modification time are weak evidence. They can miss
   edits preserving both. Default to source hashing for weak revisions during
   recovery. Using ordinary incremental fingerprint semantics for these
   files requires accepting that limitation explicitly. A virtual drive may
   fetch source bytes from its own service even when Azure sends none.
4. A missing target needs an upload. A changed version, absent record or
   incomparable evidence requires fresh validation for that object. Never
   let a weaker manifest shortcut override a known version mismatch. On a
   race during validation or mutation, stop or rediscover the affected unit.
   Guard writes, history copies and deletes with provider conditions.
5. Reuse a ZIP group only after checking its full current input projection,
   all roles and all target versions. A weak input makes a projection ID
   weak. If a member needs reading or any role needs writing, check every
   sibling against one shared materialization. A partial group stays
   unfinished. Preserve the whole-package boundary for an interrupted ZIP.

Recovery records never certify a completed archive. Retain all source error
gates, deferred cleanup, final manifest publication and history recovery.
The lock coordinates YABT writers. It cannot freeze the source or exclude
an arbitrary external writer. Require exclusive archive mutation as today.

Share version observations, conditional reads, bounded indexes and counters
with restore and verify. Restore still validates the destination and commits
through its own staging rules. Verification uses published state, never an
unfinished backup as authority. Explicit `--byte-for-byte` bypasses reuse
and reads both payloads. Dry runs and verification write no recovery state.

## Existing archives and transfer control

An old checkpoint cannot bind a present ETag to a past upload. Block IDs
do not contain file digests. [Block list commits][commit] do not guarantee
a service-computed whole-blob MD5. Do not generate receipts from names,
sizes, timestamps, log messages or a listing alone.

Before resuming an existing large seed, inventory missing evidence from
metadata within an approved request budget. Either validate in bounded
local batches or price a one-time reader in the storage region. That reader
would use read-only access and conditional reads to return version-bound
digests. Compare those with the fresh source and recheck target versions
before accepting evidence. Account for compute, reads, tier retrieval and
network costs first. There is no general zero-read migration.

Track archive payload reads separately for comparison, history moves,
restore and explicit verification. Also track source reads, metadata,
requests and retries. For unattended recovery, require an explicit budget
for unproven payload reads. Use a separate durable allowance tied to the
job, independent of disposable receipts and SQLite. Reserve bytes before
dispatch, including each retry. A missing or ambiguous allowance cannot
grant fresh capacity after a crash. Stop safely before exceeding it. Report
unresolved work without publishing success. This limits requested payload
bytes, not the monetary bill for all services.

## Interrupted history moves

On 26 December 2026 Richard accepted a temporary gap at the live path.
The old version must remain accessible at the exact relative path under
the command's fresh history timestamp, including any numeric suffix.
Replacement publishes the new file directly. Deletion leaves live absent.
Neither operation creates a visible placeholder. A rerun reconciles the
current source and preserves a different intervening live occupant in a
new history occurrence. It does not roll back automatically.

The Azure provider uses synchronous copy up to 256 MiB and the SDK's
[server-side asynchronous copy][copy] for larger blobs. Both bind the
original ETag, require a new destination and retain the original unless
the service confirms success. A lease protects the confirmed history
ETag while the provider conditionally deletes only the original version.
An ambiguous delete leaves the finite lease to expire. This is not a
cross-blob transaction. The archive lock and exclusion of external writers
remain necessary. Azure can charge for internal copies and operations.

For a large copy the provider first saves one bounded, checksummed intent
at `.yabt-tmp/azure-pending-move.json`. It includes the two keys, original
ETag, length, nonce and, once known, copy ID. A destination metadata stamp
binds the intent before the first request. No source authorization is
persisted. Only a locked backup can continue the move, after checking the
layout and before listing live. Restore, verify and deduplication refuse an
unresolved move.

- If the start response was lost, match the destination stamp and source
  URI before accepting its copy ID. With no visible destination, retry
  the same create-only request only for the unchanged original.
- Poll the matching copy for up to 30 minutes per attempt. Cancellation
  leaves it recoverable. Require success and the expected length. If the
  original has disappeared or been replaced, leave live untouched and
  retire only the verified move record.
- A retry may remove an owned, explicitly zero-length failed or aborted
  copy under its ETag while the original is intact. Never clean up an
  unknown destination. For a damaged record, conflicting identity or
  ambiguous result, preserve the evidence and inspect both versions
  before further action. A checksum detects corruption, not forgery.

### Local acceptance

- `CrashAfterHistoryMoveRejectsIncompleteArchiveAndPreservesAnInterveningWrite`
  kills the worker between move and replacement. It locates the old bytes,
  checks that cleanup waits, rejects incomplete restore and verification,
  writes a competing version and resumes in a fresh process. Both history
  occurrences must survive, followed by successful verification and restore.
- `FreshProcessRecoversAfterForcedTermination` also stops after the final
  payload commit. A full comparison reports matching bytes but cannot
  certify completion while the invalidation marker remains.
- `AzureHistoryCopyTests` runs the real SDK against a loopback fixture
  with virtual 500 GiB payloads. Replacement and deletion must preserve
  separate versions without client payload transfer. Tests interrupt
  dispatch, polling, source deletion and marker cleanup, inject competing
  writes and reject incomplete proof. These tests do not establish live
  Azure authorization, latency or cost.

## Implementation and offline acceptance

1. Instrument the existing paths. Extend `AzureBlobProtocolFixture` to count
   request types and response body bytes by purpose, including retry paths.
   Reproduce the current repeated reads before changing the algorithm.
2. Implement version capture, conditional operations and recovery pages.
   Inject abrupt exits before commit, after commit, before root publication,
   during compaction and after invalidating a previous successful manifest.
   Delete local progress and verify independent recovery from trusted pages.
3. Integrate the decision rules and work ordering. For unchanged covered
   objects require zero archive payload GET bytes and zero extra per-object
   HEADs. With one changed version, restrict fallback to that object or its
   group. Test same-size replacements with preserved timestamps in mirror
   and ZIP inputs, timestamp-only edits, lost responses, corrupt pages,
   wrong binding, source errors, lock loss and partial ZIPs.
4. Exercise repeated interruption, capped fallback, large history moves,
   ordinary incremental backup, restore and full verification. Compare final
   logical data and manifest coverage with a clean run. Preserve history.
5. Extend the existing profiling scenarios with wide folders and increasing
   payload sizes at fixed file count. Record time to first useful commit,
   validation time, total time, bytes by purpose, calls, peak memory and
   temporary disk usage. Assert work counts and transfer bounds in CI.
   Report timings separately. No global payload pass or index rebuild may
   gate independent pending work.

[list]: https://learn.microsoft.com/en-us/rest/api/storageservices/list-blobs
[put]: https://learn.microsoft.com/en-us/rest/api/storageservices/put-blob
[commit]: https://learn.microsoft.com/en-us/rest/api/storageservices/put-block-list
[copy]: https://learn.microsoft.com/en-us/azure/storage/blobs/storage-blob-copy-async-dotnet
