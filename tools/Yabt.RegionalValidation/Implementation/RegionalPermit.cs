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
    private static readonly DateTimeOffset Earliest = new(2026, 12, 31, 23, 0, 0, TimeSpan.Zero);

    internal void Validate(ValidationPlan plan, DateTimeOffset now)
    {
        if (RunId != plan.RunId || Attempt < 1 || Stage is not ("sample" or "full") ||
            CheckedUtc < Earliest || CheckedUtc > now || now > StartUtc ||
            StartUtc - CheckedUtc > TimeSpan.FromMinutes(30) || StopUtc <= StartUtc ||
            StopUtc > Earliest.AddMonths(1) || StopUtc - now > TimeSpan.FromSeconds(Reserve.Seconds) ||
            string.IsNullOrWhiteSpace(ShutdownProof) || Region != "westeurope" ||
            UncommittedCreditEuro < 10 || !RenewalVerified || !NoOutstandingWorkers ||
            !ScopeAndRoutingVerified || Rates != plan.Rates || (Stage == "full" && !SampleAccepted) ||
            ForecastSeconds <= 0 || ForecastSeconds >= (StopUtc - StartUtc).TotalSeconds ||
            Reserve is not { Seconds: > 0, Reads: > 0, Lists: > 0, Bytes: > 0, Export: > 0, Launches: 1 })
        {
            throw new InvalidOperationException("Regional dispatch prerequisites are not satisfied.");
        }
    }
}
