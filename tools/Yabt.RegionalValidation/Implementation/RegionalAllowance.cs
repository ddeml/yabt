namespace Yabt.RegionalValidation.Implementation;

internal sealed record RegionalAllowance
(
    long Seconds = 0,
    long Reads = 0,
    long Lists = 0,
    long Bytes = 0,
    long Export = 0,
    int Launches = 0,
    decimal ShutdownEuro = 0m
)
{
    internal const int SampleSeconds = 1800;
    internal const int JobSeconds = 48 * 3600;
    internal const decimal EmergencyLimitEuro = 30m;

    internal RegionalAllowance Plus(RegionalAllowance other) => new
    (
        checked(Seconds + other.Seconds),
        checked(Reads + other.Reads),
        checked(Lists + other.Lists),
        checked(Bytes + other.Bytes),
        checked(Export + other.Export),
        checked(Launches + other.Launches),
        ShutdownEuro + other.ShutdownEuro
    );

    internal void Validate(ValidationPlan plan, bool sample)
    {
        if (Seconds < 0 || Reads < 0 || Lists < 0 || Bytes < 0 || Export < 0 || Launches < 0 || ShutdownEuro < 0 ||
            Seconds > (sample ? SampleSeconds : JobSeconds) || Reads > (sample ? 1000 : 1_000_000) ||
            Lists > 1000 || Bytes > (sample ? 10L << 30 : plan.PayloadLimit) ||
            Export > 256L << 20 || Launches > 4 ||
            (sample ? plan.ReservedEuro(this) > 1m : plan.ReservedEuro(this) >= EmergencyLimitEuro))
        {
            throw new InvalidOperationException("The cumulative regional allowance would be exceeded.");
        }
    }
}
