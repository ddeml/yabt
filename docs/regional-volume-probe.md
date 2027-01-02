# SQLite volume probe for regional validation

The [regional reader](regional-validation.md) needs its cost ledger and
the evidence referenced by that ledger to survive a worker replacement.
Keep the disposable inventory index on separate temporary storage.

## What the probe measures

On an isolated test machine, point the process temporary directory at
an empty, private test location on the candidate volume. Use `TMPDIR` on
Linux or `TMP` and `TEMP` on Windows. Verify the resolved mount and its
filesystem type independently. Only use synthetic data and a dedicated
test location. A remote volume may incur charges.

Run this command from the publish directory.

```text
dotnet Yabt.RegionalValidation.dll probe-volume
```

The probe takes no path, key, credential or plan. It creates a fresh
temporary subdirectory and a new database. It shares the ledger's
SQLite configuration, including `journal_mode=DELETE`, pooling disabled
and `synchronous=EXTRA`. It never enrolls a job or acquires a permit.

1. A separate process commits a marker and opens a second transaction.
   The parent reads the original marker. An independent attempt to start
   a writer must fail with `SQLITE_BUSY`.
2. The writer overwrites 256 KiB with a small page cache to force dirty
   pages to disk. During the exclusive write lock, even a new read by
   the parent must fail with `SQLITE_BUSY`.
3. The parent forcibly terminates its writer without a clean close.
   It checks the rollback journal before reopening SQLite, verifies
   both the committed marker and original data, and runs
   `PRAGMA integrity_check`. A new commit must survive another reopen.

Success returns exit code 0 and a single JSON result including the
observed rollback journal length. A failed check, failure to open the
volume or an unexpected writer exit means no positive evidence. If the
probe itself is interrupted, its synthetic directory may remain.

## Limits of this evidence

The [SQLite rollback protocol][locking] depends on consistent file
locks, ordered writes and durable flushes. [EXTRA synchronization][sync]
requests an additional directory sync when SQLite deletes the journal.
A process kill leaves the operating system and its caches running.
It cannot establish power-loss durability, storage failover behaviour,
locking between hosts or resistance to replay of an old signed ledger.
The JSON flags for those untested guarantees stay false.

[Azure Files mounts][mounts] provide shared persistent storage via
SMB or NFS. SQLite documents [network filesystem risks][network] in both
locking and synchronization. Treat an unqualified Azure Files mount as
unsuitable for the authoritative ledger. In particular, a mount that
disables byte-range locks cannot establish exclusive writes. Prefer
a durable, independently retained filesystem with a single fenced
owner and storage guarantees matching SQLite's requirements.

Before any real dispatch, require separate evidence for the exact
deployment and storage configuration. Test the following with a
disposable database under a separately costed, authorized trial when
that would create charges.

- Check competing access from independent clients where applicable.
  Prove the old writer cannot resume after another host takes over.
- Confirm durable flush and atomic recovery guarantees from the storage
  provider. Verify the last acknowledged transaction after eviction,
  reconnect and remount on a replacement host.
- Compare the run ID, consumed attempts and cumulative reservations
  with an independent, durable record of the latest accepted state.
  An older authentic database can still have a valid MAC. Block any
  retry on missing, stale or conflicting evidence.
- Confirm worker teardown cannot delete the sole ledger or export.
  Include storage retention through reconciliation in the cost bound.

The probe alone cannot satisfy these gates or activate a validation.

[locking]: https://sqlite.org/lockingv3.html
[sync]: https://sqlite.org/pragma.html#pragma_synchronous
[network]: https://sqlite.org/useovernet.html
[mounts]: https://learn.microsoft.com/en-us/azure/container-apps/storage-mounts
