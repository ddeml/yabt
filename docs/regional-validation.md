# Regional validation of an interrupted Azure seed

`tools/Yabt.RegionalValidation` is a standalone .NET 10 reader. It issues
only List Blobs and conditional Get Blob requests. No YABT backup, lock
acquisition, source mount or publication of an archive manifest takes place.
A signed inventory describes the bytes observed at specific target versions.
Only a later backup can compare those bytes to a rediscovered source.

## Before provisioning

Use one job ID and one protected, durable ledger for the entire exercise.
Keep the ledger, export, sample names, plan, permits and private keys outside
source control. Preserve the authoritative ledger across attempts without
copying or rolling it back. SQLite requires reliable locking, atomic commits
and durable flushes. Use a single attached volume that meets these
requirements. A transient container filesystem, a file synchronization
service or an untested network mount is unsuitable. Allow temporary disk
for a private file-count-dependent SQLite index too. Run the synthetic
[volume probe](regional-volume-probe.md) and independently qualify the
actual storage. Bind that evidence via `LedgerStorageProof`. Require an
independent record of the latest accepted ledger state to detect rollback.

The worker cannot independently establish subscription credit, prices,
identity ownership, deployment region or external termination. An operator
or a trusted controller must verify these and keep the evidence. Never
dispatch on the strength of the example files below. The applicable window
is January 2027 in Berlin. Before *any* billable work do the following.

1. Reconcile all previous attempts and delayed charges. Confirm renewed
   credit, an unchanged spending limit and an idle archive with no
   active or renewing writer. Before preflight require EUR 30 available
   after other subscription costs through release. Before each permit,
   subtract outstanding charges, forecast obligations and previous
   reservations once. This net `UncommittedCreditEuro` must cover EUR 30
   less the cumulative amount already reserved by this job.
   Confirm direct West Europe routing, Hot block blobs, no added retrieval
   fees and a read-only identity. Stop on any unknown cost.
2. Record an explicit, conservative preflight reservation before metadata
   probes, including every attempt, list, HEAD, control byte, export and
   incidental fee. Count local response traffic as export. Use the same
   limits as the sample and cumulative job below. A large inventory can
   consume the export allowance. Use the bounded regional discovery
   option below for an interrupted upload with a reliable prior count
   and size. If a probe fails, keep the reservation. Never reset it.
   Reconcile the inventory with the original job before admitting a
   changed scope. Record `PreflightStartedUtc` before the first billable
   action. The 30-minute and 48-hour clocks both start there, including
   gaps between attempts. Zero worker seconds for external preflight
   does not stop these clocks.
3. Independently arrange and test forced termination, with worker revival
   and platform retries disabled. Check it still terminates and frees the
   billable resources if the controller disappears. Record its reference,
   absolute cutoff, startup, teardown and platform billing granularity.
   Include resource reservations even if the worker never starts. Use
   one Linux worker with two vCPUs and 4 GiB of memory. Follow the
   [independent shutdown procedure](regional-shutdown.md). Stop if
   infrastructure requires an unbounded cost or time allowance. Obtain
   separate approval before any billable infrastructure drill.
4. Verify the archive ID and exact layout against the original job.
   Pin the current descriptor's quoted ETag. An unfinished initial seed
   may still lack its descriptor. Only in this case explicitly record
   `RootVersion` as null with independent scope evidence. A failed
   lock release may have left a stale lock. Only after separately
   proving expiry, no renewal and no owner may `ExpiredLockVersion`
   contain its exact quoted ETag. Otherwise require absence with null.
   Neither control is deleted. Both presences and versions are checked
   on both listings. Outstanding Azure history moves block the run.

## Enrollment and dispatch

Publish in a clean directory, with no secrets or job data in the build
context. Run the tests on synthetic data before using the executable.

```text
dotnet test tests/Yabt.RegionalValidation.Tests -c Release
dotnet publish tools/Yabt.RegionalValidation -c Release -o <publish>
```

Generate a unique 32-byte cryptographically random key in a private file.
Use the same raw key for the ledger, worker and eventual YABT importer.
Supply paths to the CLI. Never place secret values on a command line.

```text
dotnet Yabt.RegionalValidation.dll init PLAN LEDGER KEY
dotnet Yabt.RegionalValidation.dll status PLAN LEDGER KEY
dotnet Yabt.RegionalValidation.dll arm PLAN LEDGER KEY PERMIT
dotnet Yabt.RegionalValidation.dll run PLAN LEDGER KEY ATTEMPT NONCE SAS_FILE OUTPUT
```

`init` is an explicit, one-time, create-only enrollment after preflight.
It carries prior reservations into both budgets. Never repeat it for a
missing, stale or incompatible ledger. Old plans and permits lack the
required release and storage evidence. Reconcile them externally.
`status` authenticates and prints aggregate reservations
and stage state without names or credentials. `arm` must succeed **before**
provisioning. It durably charges the entire dispatch envelope upfront.
A claim is consumed exactly once, even if the worker dies on startup.
Use `run` only inside the supervised worker. Do not retry an uncertain
dispatch. Check the original attempt, external shutdown and ledger.
An expired or interrupted launch keeps its entire reservation. A new
attempt requires the old deadline to pass, confirmation of termination,
a new permit, unique output path and adequate remaining budget. Use a
fresh nonzero GUID distinct from the run ID for each `Nonce`. Pass it in
lowercase hyphenated form to the worker. Set `ReleasedNonce` to null for
the first attempt. On later attempts require the previous nonce from
independent release evidence and recheck all gates at or after the
previous `ReleaseByUtc`.

Build the Linux x64 image from the publish directory using the project's
`Dockerfile` via `docker build -f`. The project includes
`regional-watchdog.sh` in the publish directory. Pass a trusted local,
digest-pinned .NET 10 runtime base containing GNU coreutils and sed as
`--build-arg RUNTIME_IMAGE=...`. The entry point runs as UID/GID 1654 and
takes `PLAN LEDGER KEY ATTEMPT NONCE SAS_FILE OUTPUT`. It authenticates the
attempt via `status` and uses GNU timeout to kill the process group five
seconds before the cutoff. Allow extra startup and shutdown margin.
This extra watchdog complements the independent platform cutoff. Run
`sh test-watchdog.sh` in a disposable Linux container to test dispatch
and forced termination with synthetic processes. Verify the actual image,
permissions, platform timeouts and removal before dispatch.

Mount a short-lived container SAS file separately with HTTPS-only, read
and list permissions (`spr=https`, `sr=c`, `sp=rl`) expiring by the cutoff.
Treat it as a secret for the entire container. Restrict its network,
identity and lifetime. Keep response bodies and request diagnostics out
of logs. No source credentials or archive write access are needed.

## Private files

The following synthetic plan illustrates the exact JSON field names.
Replace every example with the verified binding and prices. Choose exact
sample keys relative to the store prefix. Include small files, a larger
staged upload and both adjacent ZIP artifacts where available. Counts and
bytes cover committed live payloads, excluding history, controls, staging
and empty-folder markers. Reserve metadata costs in `Preflight` even if
the actual calls will use less. External preflight has no worker time.
Account for any other overhead in `PreflightIncidentalsEuro`.

Exact totals are the default. To avoid exporting a complete XML listing
before the sample, use the historical completed count and byte total as
lower bounds. Explicitly set `AdditionalInventoryCount` and
`AdditionalInventoryBytes` to the largest approved increases. Each
defaults to zero and cannot exceed one percent of its own baseline,
rounded down. No decrease is accepted. Growth never increases the
read allowance or financial budget. Do not use this option to change
the archive, prefixes, layout or committed object selection.

The first successful sample listing pins both exact totals in the
authenticated ledger before any payload is read. Check
`ObservedInventoryCount` and `ObservedInventoryBytes` in `status` and
use those figures for the full forecast. Even a failed sample cannot
reopen the interval once pinned. Every later attempt must agree with
both totals before dispatching its first payload. Each stage also
compares both complete regional listings by key, ETag and length.
Matching totals alone never authorize reuse of a digest.

```json
{
  "RunId": "11111111-2222-4333-8444-555555555555",
  "Variant": "A",
  "LedgerStorageProof": "private storage qualification record ID",
  "PreflightStartedUtc": "2027-01-03T10:00:00Z",
  "Account": "exampleaccount",
  "Container": "example",
  "Prefix": "isolated/seed",
  "ArchiveId": "example-archive",
  "ScopeProof": "private preflight record ID",
  "RootVersion": "\"0xABC123\"",
  "ExpiredLockVersion": null,
  "LivePrefix": "",
  "HistPrefix": ".yabt-hist",
  "InventoryBytes": 1000000000,
  "InventoryCount": 2000,
  "AdditionalInventoryBytes": 0,
  "AdditionalInventoryCount": 0,
  "SampleKeys": ["sample.bin"],
  "Rates": {
    "WorkerHour": 0.40,
    "PerTenThousandReads": 0.01,
    "PerTenThousandLists": 0.1,
    "PerPayloadGB": 0,
    "PerExportGB": 0.2,
    "IncidentalsPerLaunch": 0.20
  },
  "Preflight": {
    "Seconds": 0, "Reads": 5, "Lists": 4,
    "Bytes": 65536, "Export": 4000000, "Launches": 0
  },
  "PreflightIncidentalsEuro": 0.05
}
```

Use conservative gross EUR rates, including applicable taxes and every
worker, logging, storage, registry, networking and shutdown expense.
GB means decimal GB. Reserve setup and teardown in the envelope. Recheck
rates before each launch. Changed rates block the permit. Reconcile them
without replacing the ledger. A permit is a trusted controller's record.
The worker checks the fields and matching plan. A string or boolean
cannot attest to the real infrastructure.

Set `StopUtc` early enough to allow at least `ShutdownSeconds` until
`ReleaseByUtc`. Include detection, lost responses, in-flight work,
control-plane retries, confirmation and billing increments. Reserve
worker time from `CheckedUtc` through release. Charge other launch costs
in `IncidentalsPerLaunch`. Use a positive `Reserve.ShutdownEuro` for
additional cleanup costs, uncertainty and rounding beyond those charges.
Never count the same expense twice. Reject dispatch if the complete
envelope cannot be funded. An early stop never refunds an allowance.

```json
{
  "RunId": "11111111-2222-4333-8444-555555555555",
  "Attempt": 1,
  "Stage": "sample",
  "CheckedUtc": "2027-01-03T10:00:00Z",
  "StartUtc": "2027-01-03T10:05:00Z",
  "StopUtc": "2027-01-03T10:25:00Z",
  "ReleaseByUtc": "2027-01-03T10:27:30Z",
  "ShutdownSeconds": 150,
  "Nonce": "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee",
  "ReleasedNonce": null,
  "ShutdownProof": "tested external stop record ID",
  "Region": "westeurope",
  "UncommittedCreditEuro": 32,
  "RenewalVerified": true,
  "NoOutstandingWorkers": true,
  "ScopeAndRoutingVerified": true,
  "SampleAccepted": false,
  "ForecastSeconds": 300,
  "Rates": {
    "WorkerHour": 0.40,
    "PerTenThousandReads": 0.01,
    "PerTenThousandLists": 0.1,
    "PerPayloadGB": 0,
    "PerExportGB": 0.2,
    "IncidentalsPerLaunch": 0.20
  },
  "Reserve": {
    "Seconds": 1650, "Reads": 10, "Lists": 10,
    "Bytes": 10000000, "Export": 1000000, "Launches": 1,
    "ShutdownEuro": 0.20
  }
}
```

## Acceptance and limits

- Cumulative caps across preflight, sample and full run are 48 hours
  including startup and shutdown, four launches, one million reads,
  1,000 lists, 256 MiB exported and 110 percent of approved bytes capped
  at 3.6 TB. The sample, including preflight, is also bounded by EUR 1,
  1,800 seconds, 1,000 reads and 10 GiB. Reservations are upper estimates
  independent of delayed invoicing. Include overhead outside the worker
  in preflight, incidentals and conservative export margins.
- Only variant A (2 vCPU, 4 GiB) is supported. The ledger rejects
  aggregate reservations reaching EUR 30, including sample, previous
  attempts and release. A sample may cost at most EUR 1 in total.
  The independent controller must account for accrued and pending costs,
  retries, detection delay, in-flight work and all charges through
  confirmed resource release. Count each amount once. Stop early enough
  to remain below the applicable emergency limit and respect the tighter
  sample and time caps. Without a proven bound, leave the job stopped.
- Check sample counts, known digests, ZIP coverage, end-to-end throughput,
  billed time, actual request counters, forecast including small files,
  export integrity, shutdown and residual costs. Only then authorize
  `Stage` equal to `full` with `SampleAccepted` true. Include two entire
  metadata passes per attempt. A full export includes sample rows after
  checking their versions again. An incomplete or uncertain sample
  cannot authorize a full attempt.
- The worker serializes reads and never deliberately retries. It reads
  exact versions via If-Match, validates the response and hashes each
  complete body once. A disk-backed index rejects duplicates. The second
  listing rejects changes before the export is finalized. This is not
  an atomic snapshot. Signed digest checkpoints flush every 128 rows or
  after a large blob. Lost batches can require new reads within the caps.
- Keep the private output and ledger together until reconciled. Ignore
  partial output. Verify the final ledger phase and worker exit. Any
  change in scope, price, timing, credit or independent shutdown requires
  a fresh assessment. No stage resumes the ordinary backup or monitor.
- Output is UTF-8 NDJSON with LF, one header, versioned rows and a final
  HMAC-SHA256 footer. The tag authenticates the exact header and row
  lines, then invariant decimal count and byte total each followed by LF.
  The importer accepts only a complete `full` export, matching store,
  archive, live prefix and run ID. It still requires a current version and
  source comparison per object.
