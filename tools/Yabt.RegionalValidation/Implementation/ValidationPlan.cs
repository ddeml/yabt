using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Yabt.Core.Models;

namespace Yabt.RegionalValidation.Implementation;

internal sealed record ValidationPlan
(
    Guid RunId,
    string Account,
    string Container,
    string Prefix,
    string ArchiveId,
    string ScopeProof,
    string? RootVersion,
    string? ExpiredLockVersion,
    string LivePrefix,
    string HistPrefix,
    long InventoryBytes,
    int InventoryCount,
    string[] SampleKeys,
    RegionalRates Rates,
    RegionalAllowance Preflight,
    decimal PreflightIncidentalsEuro,
    string Variant,
    string LedgerStorageProof,
    DateTimeOffset PreflightStartedUtc,
    int AdditionalInventoryCount = 0,
    long AdditionalInventoryBytes = 0
)
{
    private static readonly FrozenSet<string> Controls = new[]
    {
        ".yabt-root.json", ".yabt-change-manifest.json", ".yabt-change-manifest.json.br",
        ".yabt-change-manifest.invalid", ".yabt-logical-state-manifest.json",
        ".yabt-logical-state-manifest.invalid",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    internal string Endpoint => $"https://{Account}.blob.core.windows.net/{Container}";

    [JsonIgnore]
    internal string StoreIdentity => "azureBlob-v1:" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Endpoint + "\0" + Prefix)));

    [JsonIgnore]
    internal long PayloadLimit => Math.Min(3_600_000_000_000L, InventoryBytes * 11 / 10);

    internal int MaximumInventoryCount => InventoryCount + AdditionalInventoryCount;
    internal long MaximumInventoryBytes => InventoryBytes + AdditionalInventoryBytes;

    internal void Validate()
    {
        if (Variant != "A" || string.IsNullOrWhiteSpace(LedgerStorageProof) ||
            PreflightStartedUtc < RegionalPermit.Earliest || PreflightStartedUtc >= RegionalPermit.Earliest.AddMonths(1) ||
            RunId == Guid.Empty || !Regex.IsMatch(Account, @"\A[a-z0-9]{3,24}\z") ||
            !Regex.IsMatch(Container, @"\A[a-z0-9][a-z0-9-]{1,61}[a-z0-9]\z") ||
            ObjectPath.Parse(Prefix).IsRoot || string.IsNullOrWhiteSpace(ArchiveId) ||
            string.IsNullOrWhiteSpace(ScopeProof) ||
            (RootVersion != null && RegionalBlobReader.Version(RootVersion) != RootVersion) ||
            (ExpiredLockVersion != null && RegionalBlobReader.Version(ExpiredLockVersion) != ExpiredLockVersion) ||
            InventoryBytes is <= 0 or > 3_600_000_000_000L || InventoryCount is <= 0 or > 1_000_000 ||
            AdditionalInventoryCount < 0 || AdditionalInventoryCount > InventoryCount / 100 ||
            AdditionalInventoryBytes < 0 || AdditionalInventoryBytes > InventoryBytes / 100 ||
            MaximumInventoryCount > 1_000_000 || MaximumInventoryBytes > PayloadLimit ||
            SampleKeys.Length is < 1 or > 1_000 || SampleKeys.Length > InventoryCount ||
            SampleKeys.Distinct(StringComparer.Ordinal).Count() != SampleKeys.Length)
        {
            throw new InvalidDataException("Invalid regional scope, sample or reference inventory.");
        }

        var history = ObjectPath.Parse(HistPrefix);
        var live = ObjectPath.Parse(LivePrefix);
        var temporary = ObjectPath.Parse(ArchiveInternalFolderNames.TemporaryUploads);
        if (history.IsRoot || Overlap(history.Value, temporary.Value) ||
            (!live.IsRoot && (Overlap(live.Value, temporary.Value) || Overlap(live.Value, history.Value))) ||
            Controls.Any(key => Overlap(key, HistPrefix) || (!live.IsRoot && Overlap(key, LivePrefix))) ||
            SampleKeys.Any(key => !IsLive(key)))
        {
            throw new InvalidDataException("Invalid archive layout or out-of-scope sample.");
        }

        Rates.Validate();
        if (Preflight is not { Seconds: 0, Launches: 0, Reads: > 0, Lists: > 0, Bytes: >= 0, Export: >= 0 } ||
            Preflight.ShutdownEuro != 0m || PreflightIncidentalsEuro <= 0m)
        {
            throw new InvalidDataException("A prior metadata and incidental cost reservation is required.");
        }

        Preflight.Validate(this, sample: true);
    }

    internal decimal ReservedEuro(RegionalAllowance allowance) => Rates.Estimate(allowance) + PreflightIncidentalsEuro;

    internal bool IsLive(string key)
    {
        var path = ObjectPath.Parse(key);
        return !path.IsRoot && path.IsUnder(ObjectPath.Parse(LivePrefix)) && key != LivePrefix &&
            !Overlap(key, HistPrefix) && !Overlap(key, ArchiveInternalFolderNames.TemporaryUploads) &&
            path.Name != ArchiveFolderMarkerFileNames.EmptyFolder && !Controls.Contains(key);
    }

    private static bool Overlap(string first, string second) =>
        first.Equals(second, StringComparison.OrdinalIgnoreCase) ||
        first.StartsWith(second + "/", StringComparison.OrdinalIgnoreCase) ||
        second.StartsWith(first + "/", StringComparison.OrdinalIgnoreCase);
}
