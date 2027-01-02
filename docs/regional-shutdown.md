# Independent shutdown of a regional validation attempt

The [cutoff script][cutoff] is the controller logic for a trusted host
outside CS01, the worker and its disposable resources. It runs **immediate
shutdown** when invoked. There is no live adapter, credential lookup,
deployment or timer in this checkout. Without an injected control plane
it refuses to run. Keep [regional dispatch][procedure] blocked until the
independent service, deadlines, durable ledger and all charges are proven.

Run the [offline model][tests] from the repository root with PowerShell 7.2
or later. It has no network operations or cloud dependencies.

```powershell
Set-Location tools/Yabt.RegionalValidation/supervision
pwsh -NoProfile -File ./Test-RegionalCutoff.ps1
```

The model leaves an active execution after both the controller on CS01
and the worker become unresponsive. Only the external actor operates on
the simulated platform. Tests cover late creation, no start, lost replies,
pending operations, stale absence, competing owners and missed deadlines.
These results establish local control flow only. An `AdapterReport` is
never sufficient evidence for issuing a permit.

On Windows, run `pwsh -NoProfile -File ./Test-RegionalProcessLoss.ps1`
from the same directory with PowerShell 7.4 or newer. It terminates two
local processes, checks that a third remains alive, then uses the cutoff
to stop it and checks release of its file handle. The processes are real.
The adapter simulates Azure. Neither test establishes availability of
an independent host or successful release of Azure resources.

## Preparation on the independent host

1. Before provisioning, register an authenticated, single-use cutoff
   outside the worker subscription resources to be cleaned up. Pin the
   subscription, scope, run, attempt, stage, fresh nonce, registration
   reference (`ShutdownProof`), start, stop, shutdown seconds and release
   deadline from the permit. Require the exact same binding on every
   request. Never accept a worker-supplied script or resource ID.
2. One candidate is a separately hosted [one-time runbook][schedule].
   Schedule it early enough to initiate closure by `StopUtc`. Allow
   for clock skew, scheduling delay, control-plane calls, retries, two
   confirmation passes and cleanup. An earlier shutdown request uses
   the same durable record. A schedule alone supplies no latency bound.
   The host must enforce timeouts and independently alarm on a missed
   invocation, error, orphan or overrun. Require a second recovery path
   if the host can fail. The worker has no rights to change either.
3. Use a [manual job][jobs] with one replica and completion, no platform
   retries, and a replica timeout within the remaining execution window.
   Use one exclusive dispatcher for all provisioning and start requests.
   Its durable state must prohibit any new or delayed submission after
   closure. A relative replica timeout cannot prevent a late start.
4. Preserve the journal and signed output outside the disposable scope.
   Bound their separate storage, retention and release costs even if the
   job never starts. Include every registry day and the independent host's
   own charges. No reading or deleting archive, ledger or storage resources
   is part of this script.

## Trusted adapter contract

Use the authenticated permit as a structured object, with UTC timestamps
and typed integers. The pinned subscription ID, `Private` or `JobOnly`
scope and adapter are host inputs. The script constructs all IDs from
the subscription, run, attempt and nonce. Keep the group exclusive.
`Private` covers one job, one environment and one registry. `JobOnly`
covers a disposable job in an already isolated environment with separate
registry ownership. Neither scope deletes groups or discovers new targets.

The adapter receives a request dictionary and returns one dictionary with
`Id`, `Owner`, `State` and, for present resources and accepted changes,
`Generation`. Match observations to the authenticated registration. Never
echo ownership without checking it. Bind generations to a durable creation
record. Require a conditional mutation or exclusive control that precludes
replacement between observation and action. Tags and names alone cannot
prove this. Refuse an unprotected adapter.

- `Seal` permanently blocks starts and creation. Return `Draining` while
  prior actions settle and `Sealed` only after reconciliation.
- `Inspect` checks exact ID, ownership and generation. For the job, page
  through [executions][list]. `Active` includes queued work. `Idle` requires
  confirmed quiescence. `Absent` requires authoritative absence.
- `StopAll` [stops all executions][stop] of the exclusive job only.
- `Remove` removes the [job][delete], then private [environment][env] and
  registry, each by exact ID and generation.
- `Verify` returns `Released` only after checking the closed dispatch
  record, settled operations and absence of every disposable resource and
  execution. Reject unexpected resources.

Use `Pending` for inconclusive or asynchronous work. A mutation may return
`Accepted`. Persist operation handles, honor [ARM polling][poll] and
reconcile lost replies before repeating any mutation. Process denied,
malformed or conflicting observations as failures. Limit each request
to `TimeoutUtc`. The script makes up to 60 sweeps with two seconds between
them and requires two successive complete release observations. Allow
continued emergency cleanup after a missed deadline, retain all cost
reservations and report failure. Only an authenticated, timely external
record can justify the next permit's `ReleasedNonce`.

## Evidence still required

Seek a separate cost decision before any paid drill. A minimal isolated
`JobOnly` drill uses a disposable, idle-loop image, no archive credentials
and no data access. Lose the launcher and in-container supervisor, then
observe the orphan from the independent host through confirmed removal.
Record registration, UTC timings, execution states, terminal ARM results,
release confirmation and settled charges. A private deployment also needs
proof for ancillary resources and late provisioning. A job-only drill
cannot establish that result.

[cutoff]: ../tools/Yabt.RegionalValidation/supervision/Invoke-RegionalCutoff.ps1
[tests]: ../tools/Yabt.RegionalValidation/supervision/Test-RegionalCutoff.ps1
[procedure]: regional-validation.md
[schedule]: https://learn.microsoft.com/en-us/azure/automation/shared-resources/schedules
[jobs]: https://learn.microsoft.com/en-us/azure/container-apps/jobs
[list]: https://learn.microsoft.com/en-us/rest/api/resource-manager/containerapps/jobs-executions/list
[stop]: https://learn.microsoft.com/en-us/rest/api/resource-manager/containerapps/jobs/stop-multiple-executions
[delete]: https://learn.microsoft.com/en-us/rest/api/resource-manager/containerapps/jobs/delete
[env]: https://learn.microsoft.com/en-us/rest/api/resource-manager/containerapps/managed-environments/delete
[poll]: https://learn.microsoft.com/en-us/azure/azure-resource-manager/management/async-operations
