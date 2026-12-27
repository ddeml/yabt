# Limit Azure backup comparison downloads

The Azure backup reader can enforce a cumulative allowance for archive
payload GETs needed to compare unproven objects. Use it for unattended
recovery. A limit of zero is useful after a regional inventory. It makes
the first unproven nonempty comparison stop before its GET. Missing
objects may still be uploaded and proven versions may still be compared
against the source. A stopped backup does not publish a success manifest.

## Grant an allowance once

Use PowerShell 7.3 or later on the backup host. Select a new file in an
existing private local directory outside the source, archive, caches,
temporary storage and progress directory. Keep it on durable storage
supporting exclusive file access and flushing writes to disk. Protect
the parent directory against replacement, links and unauthorized writes.

Use the effective HTTPS container URI without credentials or a trailing
slash. Supply the exact configured Azure object store `Prefix` including
case, or an empty string if none. Do not append the live layout prefix.
The initializer runs locally and makes no service requests.

```powershell
./tools/Initialize-AzureComparisonDownloadLedger.ps1 `
    -ContainerUri https://example.blob.core.windows.net/archive `
    -Prefix 'seed' `
    -LimitBytes 0 `
    -LedgerPath 'C:\Private\Yabt\seed.ledger'
```

Merge the three generated fields into the selected **runtime** Azure
section, normally `ObjectStores:AzureBlob`. Keep the existing endpoint
and authentication settings. Do not put these fields into the root
descriptor or commit deployment configuration.

- `ComparisonDownloadLedger` holds the absolute local file path.
- `ComparisonDownloadJobId` is a new GUID bound to this grant.
- `ComparisonDownloadLimitBytes` is a nonnegative 64-bit integer.

Ordinary backup configurations that omit all three fields permit
unlimited comparisons by default. For an unattended job set
`Sync:RequireComparisonDownloadBudget` to `true` independently in the
launcher. This rejects a missing allowance or unsupported provider
before target initialization. A regional import always requires an
allowance. Keep all three Azure fields fixed across restarts.
A partial configuration is an error. A configured backup checks the ledger
before traversal and pins the Azure settings for the operation.

## Accounting and failure

Each authorized comparison requires a strong version and a bounded range.
The SDK pipeline reserves the full listed length before dispatching each
GET, including service retries and restarted streams. Even a short suffix
retry reserves the full length. A failed condition, interrupted response
or crash after reservation consumes that allowance. This deliberately
overestimates payload transfer. The guard stops before the next request
would exceed the balance.

The fixed-width UTF-8 ledger contains seven LF-terminated lines. They hold
the schema, hashed store identity, job ID, byte ceiling, reserved bytes,
attempt count and SHA-256 checksum. Inspect a read-only copy while idle.
The checksum detects corruption. Protect the file and configuration
against deliberate edits and rollback, including VM snapshot restoration.

Each reservation opens the existing file exclusively, checks its binding
and checksum, updates the counters and flushes to disk before dispatch.
Missing, damaged, locked or mismatched state fails closed. Never regenerate
the file on startup, restore an older copy or initialize a second grant for
another worker. Reconcile all previous and uncertain usage before granting
any additional allowance with a new file and GUID. Reusing the same path
for initialization is refused.

Backup dry runs and forced byte comparisons during backup consume this
allowance too. An explicit `verify --byte-for-byte` reads the payloads
independently. This is a comparison limit. It does not bound total costs,
requests for metadata, source reads, history operations, uploads, restores,
explicit verification or the regional reader. Those require separate
planning and controls. See [backup recovery](backup-resume-validation.md)
for the role of version evidence and full verification.
