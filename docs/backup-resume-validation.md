# Backup resume without repeated archive downloads

Implemented for Azure Blob targets, 27 December 2026. Other providers keep
their existing comparison behavior. The versioned capability is optional.
The archive layout, root descriptor and change manifest remain unchanged.

## Why an interrupted seed was expensive

[Prioritizing pending work](incremental-resume-measurements.md) reduces time
to the next commit. The disposable SQLite journal tracks the frontier and
completed units. It cannot certify file contents. A first seed has no
published manifest, and modifying an existing archive invalidates the old
one. Without independent evidence, the old same-length fallback compared
both streams through EOF and could download the entire prefix repeatedly.

## What survives a restart

A version identifies one state of one exact key within one target. Azure
normalizes bare and quoted ETags from both [listings][list] at the provider
boundary. YABT hashes the outgoing stream with SHA-256 and the manifest's
xxHash128 together. A receipt requires EOF, length validation, successful
source close and the actual [upload][put] or [block commit][commit]
acknowledgement. No receipt is issued from a block list, a precommit
callback, a timed-out upload or a later properties request.

Each record contains the exact store key, target version, length and
both digests. It makes no claim about source identity or completion.
The binding hashes the scheme, archive ID and layout, target identity,
source store identity when available, selected prefix, source descriptor
digest and root format. Recompute the current projection every time.
No secret, URL, source revision or stale policy controls reuse.

- Changes accumulate in batches of up to 256 records, 1 MiB or 30 seconds
  at object boundaries. A 256 MiB or larger object triggers a flush.
  A controlled stop attempts a final flush under the still-owned lock.
- `.yabt-tmp/recovery-v1/<binding>/root.json` points to a copy-on-write
  tree of immutable, SHA-256 checked pages. Readers load only relevant
  ranges with a temporary disk index and one hot page per level.
  Checksums assume trusted archive writers, as for ordinary manifests.
- The lock holder writes pages first, then conditionally publishes the
  small root. An ambiguous acknowledgement requires exact readback.
  An abrupt termination can leave unreferenced pages and unproven blobs.
  A broken page invalidates its range. A broken root disables the
  binding and is preserved for diagnosis. Deleting evidence costs speed.
- After successful publication and history handling, reclaim only
  superseded pages proven to belong to this operation, conditionally by
  hash. Never sweep unknown pages. Lost lock ownership cancels writes.

## Per-object decisions

1. Reopen the current root and policies. Rediscover the source and check
   the complete folder namespace, including links, transitions and
   duplicates. Within each validated folder, process missing independent
   mirror files first. The disposable frontier still guides traversal.
2. Open each current projected source once. Compute both digests and
   retain spillable replay bytes for a possible replacement. Filesystem
   size and modification time can miss edits, including inside ZIPs.
   This choice also re-reads unchanged sources on later Azure backups.
   A virtual filesystem may fetch those bytes from its own service.
   Allow local scratch for the largest comparison in addition to any
   ZIP materialization. A new large mirror file still streams to Azure.
3. For an exact version and length, compare both current digests against
   a trusted receipt or an authenticated regional row. No archive payload
   GET or per-file HEAD is needed for ordinary covered blobs. Different
   lengths establish a difference. Empty objects have one possible
   payload. Hidden folder markers get an explicit properties check.
4. Unknown or changed same-length versions require a conditional read,
   even when the previous change manifest suggests an unchanged file.
   Check the returned version, length and EOF, then compare actual bytes.
   Refuse changed preconditions, truncated responses and exhausted budgets.
   A successful comparison can establish new evidence under the lock.
   Move a changed listed file only if its version still matches. Upload
   the captured replacement create-only. No second source open is needed.
5. Every ZIP role goes through the same shared current materialization.
   Individual target proofs cannot complete a partial group. Keep source
   failure gates, deferred removals, history and final publication intact.
   Exclusive writers are required. Listing does not freeze a snapshot.

A dry run may consult receipts but cannot publish them. Its comparison
downloads also consume a configured allowance. Backup with
`--byte-for-byte` bypasses digest reuse. Verification never consults
recovery pages. Explicit full verification and restore retain their own
I/O behavior and are outside the comparison allowance. A pending
invalidation marker still prevents a successful verification.

## Existing seeds and transfer control

Use the [durable comparison allowance](azure-download-limit.md) before
running an unattended seed. A zero-byte grant permits covered objects,
new uploads and metadata operations, and blocks an unproven payload GET.
The SDK reserves every comparison request including retries before sending.
The summary reports source bytes compared, target payload bytes avoided,
regional candidates and logical comparison requests before retries. The
ledger holds cumulative reserved bytes and attempts. Neither is an invoice.

An old progress file, a matching size, Azure MD5 metadata or an old block
ID cannot establish a trusted SHA-256 digest. The separate
[regional reader](regional-validation.md) can establish version-bound
target evidence. To import a fully reconciled export, set the following
trusted runtime options along with the provider's download allowance.

| Setting | Value |
| --- | --- |
| `Sync:RequireComparisonDownloadBudget` | `true` for unattended jobs |
| `Sync:RegionalInventoryPath` | Absolute full NDJSON export path |
| `Sync:RegionalInventoryKeyPath` | Absolute raw 32-byte HMAC key path |
| `Sync:RegionalInventoryRunId` | Exact approved run GUID |

An import always requires a budget. Keep files private and outside
operation data. The importer validates LF framing, bounded records, unique
keys, counts, scope and the entire HMAC before target initialization. It
streams into a disposable disk index. This one-time input must be
authenticated before the first write. A sample or partial file is refused.
Only matching current versions participate, after current source discovery.
Previously unknown target-only objects remain subject to normal cleanup
rules. Remove the three inventory options together only after reconciling
the import. Keep the independent budget requirement and ledger.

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

## Offline acceptance

- `AzureResumeTests` uses the real Azure SDK and a synthetic loopback
  server. It covers interrupted mirror and ZIP publication, staged commit,
  weak timestamps, empty folders, scoped import, changed versions, a
  concurrent replacement, a blocked read, dry run and full verification.
  With the configured zero allowance, covered files need zero payload GETs.
- `RecoveryPagesTests` covers corruption, lost responses, lock loss,
  interrupted publication, cleanup races, splits, byte and time limits.
  The sequential 4,096-key case requires 16 root publications, at most
  32 page writes, and just three page reads plus the root for both ends
  of the tree after restart.
- `AzureComparisonDownloadTests` covers competing requests, interrupted
  streams, restarts, scope, missing state and SDK retries.
- Regional tests exercise synthetic listings, If-Match, SHA-256 and
  xxHash128, drift, ledger recovery, deadlines and stage gates.
  These results do not predict live pCloud throughput or Azure charges.

[list]: https://learn.microsoft.com/en-us/rest/api/storageservices/list-blobs
[put]: https://learn.microsoft.com/en-us/rest/api/storageservices/put-blob
[commit]: https://learn.microsoft.com/en-us/rest/api/storageservices/put-block-list
[copy]: https://learn.microsoft.com/en-us/azure/storage/blobs/storage-blob-copy-async-dotnet
