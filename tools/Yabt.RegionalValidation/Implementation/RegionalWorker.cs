using System.Text.Json;
using Yabt.Common;
using Yabt.Core.Models;

namespace Yabt.RegionalValidation.Implementation;

internal static class RegionalWorker
{
    internal static async Task<string> RunAsync
    (
        RegionalLedger ledger,
        int attempt,
        Guid nonce,
        byte[] key,
        string sas,
        string output,
        HttpClient client,
        TimeProvider clock,
        CancellationToken cancellationToken = default
    )
    {
        var start = clock.GetTimestamp();
        var permit = ledger.Claim(attempt, nonce, clock);
        var plan = ledger.Plan;
        using var timer = new CancellationTokenSource(permit.StopUtc - clock.GetUtcNow(), clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        var token = linked.Token;
        var reader = new RegionalBlobReader(plan, permit, clock, client, sas);
        using var index = TemporaryIndex.Create();
        using var listing = index.CreateDictionary<RegionalBlob>();
        long total = 0;
        await foreach (var blob in reader.ListAsync(token))
        {
            if (!listing.TryAdd(blob.Key, blob) || listing.Count > plan.MaximumInventoryCount ||
                blob.Length > plan.MaximumInventoryBytes - total)
            {
                throw new InvalidDataException("Duplicate or increased inventory. Reconcile before proceeding.");
            }

            total += blob.Length;
        }

        ledger.PinInventory(permit, listing.Count, total, clock);

        var sample = permit.Stage == "sample";
        var selection = sample ? plan.SampleKeys.ToHashSet(StringComparer.Ordinal) : null;
        if (selection != null) { ValidateSample(selection, listing, permit); }

        var partial = output + ".partial";
        using var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var export = new RegionalExport(stream, key, plan, permit);
        var pending = new List<RegionalDigest>(128);
        foreach (var (name, blob) in listing)
        {
            token.ThrowIfCancellationRequested();
            if (selection != null && !selection.Contains(name)) { continue; }
            var row = ledger.Find(blob);
            if (row is null)
            {
                row = await reader.HashAsync(blob, token);
                pending.Add(row);
                if (pending.Count >= 128 || row.Length >= 256L << 20)
                {
                    reader.CheckTime(token);
                    ledger.Save(permit, pending, clock);
                    pending.Clear();
                }
            }

            export.Append(row);
        }

        reader.CheckTime(token);
        if (pending.Count > 0) { ledger.Save(permit, pending, clock); }
        if (export.Count != (selection?.Count ?? listing.Count) || (!sample && export.Bytes != total))
        {
            throw new InvalidDataException("Incomplete inventory export.");
        }

        // A second metadata pass detects additions, removals and changed ETags.
        // Removal also rejects duplicate entries in this second listing.
        await foreach (var blob in reader.ListAsync(token))
        {
            if (!listing.TryGetValue(blob.Key, out var previous) || previous != blob || !listing.Remove(blob.Key))
            {
                throw new InvalidDataException("Inventory changed during validation.");
            }
        }

        if (listing.Count != 0) { throw new InvalidDataException("Incomplete final listing."); }
        reader.CheckTime(token);
        export.Finish();
        stream.Flush(flushToDisk: true);
        stream.Close();
        reader.CheckTime(token);
        File.Move(partial, output, overwrite: false);
        ledger.Finish(permit, clock);
        return JsonSerializer.Serialize(new
        {
            plan.RunId, permit.Stage, permit.Attempt, export.Count, export.Bytes,
            ExportBytes = export.Written, reader.Reads, reader.Lists, RequestedBytes = reader.Bytes,
            ElapsedSeconds = clock.GetElapsedTime(start).TotalSeconds,
            ReservedEuro = plan.Rates.Estimate(permit.Reserve),
        });
    }

    private static void ValidateSample
    (
        HashSet<string> selection,
        DiskDictionary<RegionalBlob> listing,
        RegionalPermit permit
    )
    {
        const string suffix = ArchivePackageManifestFileNames.AdjacentSuffix;
        long bytes = 0;
        foreach (var key in selection)
        {
            if (!listing.TryGetValue(key, out var blob) ||
                (listing.ContainsKey(key + suffix) && !selection.Contains(key + suffix)) ||
                (key.EndsWith(suffix, StringComparison.Ordinal) && !selection.Contains(key[..^suffix.Length])))
            {
                throw new InvalidDataException("Missing sample or incomplete sample package group.");
            }

            bytes = checked(bytes + blob.Length);
        }

        if (bytes > permit.Reserve.Bytes || selection.Count > permit.Reserve.Reads)
        {
            throw new InvalidOperationException("Sample exceeds its envelope.");
        }
    }
}
