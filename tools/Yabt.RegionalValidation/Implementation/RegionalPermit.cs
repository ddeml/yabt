namespace Yabt.RegionalValidation.Implementation;

// Issued by a trusted operator after checking the environment outside the worker.
// Arm before provisioning and charge the WHOLE envelope, even on a lost response.
internal sealed record RegionalPermit
(
    Guid RunId,
    int Attempt,
    string Stage,
    DateTimeOffset CheckedUtc,
    DateTimeOffset StartUtc,
    DateTimeOffset StopUtc,
    DateTimeOffset ReleaseByUtc,
    int ShutdownSeconds,
    Guid Nonce,
    Guid? ReleasedNonce,
    string ShutdownProof,
    string Region,
    decimal UncommittedCreditEuro,
    bool RenewalVerified,
    bool NoOutstandingWorkers,
    bool ScopeAndRoutingVerified,
    bool SampleAccepted,
    long ForecastSeconds,
    RegionalRates Rates,
    RegionalAllowance Reserve
)
{
    internal static readonly DateTimeOffset Earliest = new(2026, 12, 31, 23, 0, 0, TimeSpan.Zero);

    internal void Validate(ValidationPlan plan, DateTimeOffset now)
    {
        var window = Stage == "sample" ? RegionalAllowance.SampleSeconds : RegionalAllowance.JobSeconds;
        if (RunId != plan.RunId || Attempt < 1 || Stage is not ("sample" or "full") ||
            CheckedUtc < plan.PreflightStartedUtc || CheckedUtc > now || now > StartUtc ||
            ReleaseByUtc - plan.PreflightStartedUtc > TimeSpan.FromSeconds(window) ||
            StartUtc - CheckedUtc > TimeSpan.FromMinutes(30) || StopUtc <= StartUtc ||
            Nonce == Guid.Empty || Nonce == RunId || Nonce == ReleasedNonce ||
            ShutdownSeconds <= 0 || ReleaseByUtc - StopUtc < TimeSpan.FromSeconds(ShutdownSeconds) ||
            ReleaseByUtc > Earliest.AddMonths(1) ||
            Reserve is not { Seconds: > 0 and <= RegionalAllowance.JobSeconds, Reads: > 0, Lists: > 0,
                Bytes: > 0, Export: > 0, Launches: 1, ShutdownEuro: > 0 } ||
            ReleaseByUtc - CheckedUtc > TimeSpan.FromSeconds(Reserve.Seconds) ||
            string.IsNullOrWhiteSpace(ShutdownProof) || Region != "westeurope" ||
            !RenewalVerified || !NoOutstandingWorkers ||
            !ScopeAndRoutingVerified || Rates != plan.Rates || (Stage == "full" && !SampleAccepted) ||
            ForecastSeconds <= 0 || ForecastSeconds >= (StopUtc - StartUtc).TotalSeconds)
        {
            throw new InvalidOperationException("Regional dispatch prerequisites are not satisfied.");
        }
    }

    internal void CheckWindow(TimeProvider clock, bool starting = false)
    {
        var now = clock.GetUtcNow();
        if (now < StartUtc || now >= StopUtc || (starting && (StopUtc - now).TotalSeconds <= ForecastSeconds))
        {
            throw new InvalidOperationException("Attempt outside its funded execution window.");
        }
    }
}
