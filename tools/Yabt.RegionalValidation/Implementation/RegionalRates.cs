namespace Yabt.RegionalValidation.Implementation;

internal sealed record RegionalRates
(
    decimal WorkerHour,
    decimal PerTenThousandReads,
    decimal PerTenThousandLists,
    decimal PerPayloadGB,
    decimal PerExportGB,
    decimal IncidentalsPerLaunch
)
{
    internal void Validate()
    {
        if (WorkerHour <= 0 || PerTenThousandReads <= 0 || PerTenThousandLists <= 0 ||
            PerPayloadGB < 0 || PerExportGB <= 0 || IncidentalsPerLaunch <= 0)
        {
            throw new InvalidDataException("Price every cost component before arming.");
        }
    }

    internal decimal Estimate(RegionalAllowance allowance) =>
        decimal.Ceiling(1_000_000m *
        (
            WorkerHour * allowance.Seconds / 3600m +
            PerTenThousandReads * allowance.Reads / 10000m +
            PerTenThousandLists * allowance.Lists / 10000m +
            PerPayloadGB * allowance.Bytes / 1_000_000_000m +
            PerExportGB * allowance.Export / 1_000_000_000m +
            IncidentalsPerLaunch * allowance.Launches +
            allowance.ShutdownEuro
        )) / 1_000_000m;
}
