namespace Yabt.RegionalValidation.Implementation;

internal sealed record RegionalAllowance
(
    long Seconds = 0,
    long Reads = 0,
    long Lists = 0,
    long Bytes = 0,
    long Export = 0,
    int Launches = 0
)
{
    internal RegionalAllowance Plus(RegionalAllowance other) => new
    (
        checked(Seconds + other.Seconds),
        checked(Reads + other.Reads),
        checked(Lists + other.Lists),
        checked(Bytes + other.Bytes),
        checked(Export + other.Export),
        checked(Launches + other.Launches)
    );

    internal void Validate(ValidationPlan plan, bool sample)
    {
        if (Seconds > (sample ? 1800 : 48 * 3600) || Reads > (sample ? 1000 : 1_000_000) ||
            Lists > 1000 || Bytes > (sample ? 10L << 30 : plan.PayloadLimit) ||
            Export > 256L << 20 || Launches > 4 || plan.ReservedEuro(this) > (sample ? 1m : 8m))
        {
            throw new InvalidOperationException("The cumulative regional allowance would be exceeded.");
        }
    }
}
