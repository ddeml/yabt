using System.Collections.Frozen;

namespace Yabt.Cli.Implementation;

internal static class YabtCliCommandNames
{
    public const string Backup = "backup";
    public const string SyncAlias = "sync";
    public const string Restore = "restore";
    public const string Points = "points";
    public const string VerifyRestore = "verify-restore";
    public const string Scan = "scan";
    public const string Verify = "verify";
    public const string Pack = "pack";
    public const string Reconcile = "reconcile";
    public const string Deduplicate = "deduplicate";

    public static readonly FrozenSet<string> Known = new[]
    {
        Backup,
        Restore,
        Points,
        VerifyRestore,
        Scan,
        Verify,
        Pack,
        Reconcile,
        Deduplicate,
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
}
