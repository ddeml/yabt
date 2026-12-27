using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Yabt.Common;

namespace Yabt.AzureBlob.Implementation;

/// <summary>
/// A durable allowance under operator control, independent of all disposable
/// progress and receipt data. Only the external initializer can grant credit.
/// </summary>
internal sealed class AzureComparisonDownloadLedger
{
    private static readonly Lock Gate = new();
    private readonly string _path;
    private readonly string _scope;
    private readonly long _limit;

    internal AzureComparisonDownloadLedger(AzureBlobObjectStoreOptions options, string operationIdentity)
    {
        ValidateSettings(options);
        _path = Path.GetFullPath(options.ComparisonDownloadLedger ??
            throw new YabtAzureBlobException("Missing Azure comparison download allowance."));
        _limit = options.ComparisonDownloadLimitBytes!.Value;
        _scope = FormattableString.Invariant
        (
            $"yabt.azure-comparison-download-v1\n{operationIdentity}\n{options.ComparisonDownloadJobId:D}\n{_limit:D19}\n"
        );
    }

    internal static void ValidateSettings(AzureBlobObjectStoreOptions options)
    {
        if (!options.HasComparisonDownloadBudget) { return; }
        if (string.IsNullOrWhiteSpace(options.ComparisonDownloadLedger) ||
            !Path.IsPathFullyQualified(options.ComparisonDownloadLedger) ||
            options.ComparisonDownloadLimitBytes is not >= 0 ||
            options.ComparisonDownloadJobId is not { } job || job == Guid.Empty)
        {
            throw new YabtAzureBlobException
            (
                "A comparison download budget requires an absolute ComparisonDownloadLedger path, " +
                "nonnegative ComparisonDownloadLimitBytes and a nonempty ComparisonDownloadJobId."
            );
        }
    }

    internal static void Validate(AzureBlobObjectStoreOptions options, string operationIdentity)
    {
        if (options.HasComparisonDownloadBudget)
        {
            new AzureComparisonDownloadLedger(options, operationIdentity).Read();
        }
    }

    internal (long ReservedBytes, long Attempts) Read() => Access(null);

    internal void Reserve(long requestedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(requestedBytes);
        Access(requestedBytes);
    }

    private (long ReservedBytes, long Attempts) Access(long? requestedBytes)
    {
        // Serialize in-process requests and fail closed on competing processes.
        // A torn in-place update must leave an invalid checksum, never a new
        // file with a replenished counter. Flush before dispatch, never refund.
        lock (Gate)
        {
            TemporaryStorageValidation.ValidateDirectory(Path.GetDirectoryName(_path)!);
            if (File.GetAttributes(_path).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new YabtAzureBlobException("The Azure comparison download ledger cannot be a link.");
            }
            using var file = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (file.Length is <= 0 or > 512) { throw InvalidLedger(); }
            Span<byte> data = stackalloc byte[(int)file.Length];
            file.ReadExactly(data);
            var fields = Encoding.UTF8.GetString(data).Split('\n');
            if (fields.Length != 8 ||
                !long.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out var reserved) ||
                !long.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out var attempts) ||
                reserved > _limit || attempts == 0 && reserved != 0 ||
                !data.SequenceEqual(Format(reserved, attempts)))
            {
                throw InvalidLedger();
            }
            if (requestedBytes is not { } count) { return (reserved, attempts); }
            if (count > _limit - reserved)
            {
                throw new YabtAzureBlobException
                (
                    $"Azure comparison download limit would be exceeded. Reserved {reserved} of {_limit} bytes " +
                    $"across {attempts} attempts. Refused another {count} bytes before dispatch."
                );
            }

            reserved += count;
            attempts = checked(attempts + 1);
            file.Position = 0;
            file.Write(Format(reserved, attempts));
            file.Flush(flushToDisk: true);
            return (reserved, attempts);
        }
    }

    internal byte[] Format(long reserved, long attempts)
    {
        var body = _scope + FormattableString.Invariant($"{reserved:D19}\n{attempts:D19}\n");
        var checksum = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        return Encoding.UTF8.GetBytes(body + checksum + "\n");
    }

    private static YabtAzureBlobException InvalidLedger() =>
        new("Invalid Azure comparison download ledger, job, target or limit. Reconcile before resuming.");
}
