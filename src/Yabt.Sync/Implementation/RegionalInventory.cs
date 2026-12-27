using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yabt.Common;
using Yabt.Core.Models;

namespace Yabt.Sync.Implementation;

/// <summary>
/// Import only into an isolated operation index. Nothing can use a row until
/// the entire framing, binding, counters and authenticator have been checked.
/// </summary>
internal static class RegionalInventory
{
    private const int MaximumLineBytes = 65_536;
    private const long MaximumExportBytes = 256L * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    internal static async Task<DiskDictionary<RecoveryDigest>?> OpenAsync
    (
        YabtSyncOptions options, TemporaryIndex index, string? storeIdentity, string archiveId,
        ArchiveLayout layout, CancellationToken cancellationToken
    )
    {
        if (options.RegionalInventoryPath is null && options.RegionalInventoryKeyPath is null &&
            options.RegionalInventoryRunId is null) { return null; }

        if (storeIdentity is null || options.RegionalInventoryRunId is not Guid runId || runId == Guid.Empty)
        {
            throw new InvalidDataException("A regional import requires a versioned destination and an explicit run ID.");
        }

        using var mac = CreateAuthenticator(options.RegionalInventoryKeyPath);
        await using var input = OpenPrivateFile(options.RegionalInventoryPath);
        if (input.Length > MaximumExportBytes) { throw new InvalidDataException("Regional inventory is too large."); }
        var entries = index.CreateDictionary<RecoveryDigest>();
        try
        {
            var pending = new byte[MaximumLineBytes];
            var used = 0;
            long total = 0;
            long bytes = 0;
            var header = false;
            var footer = false;
            while (true)
            {
                var read = await input.ReadAsync(pending.AsMemory(used), cancellationToken);
                if (read == 0) { break; }
                total += read;
                if (total > MaximumExportBytes) { throw new InvalidDataException("Regional inventory is too large."); }
                used += read;
                var start = 0;
                while (Array.IndexOf(pending, (byte)'\n', start, used - start) is var end && end >= 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (footer || end == start) { throw new InvalidDataException("Unexpected inventory data."); }
                    var line = pending.AsSpan(start, end - start);
                    if (!header)
                    {
                        var expected = new Header("yabt.regional.v1", runId.ToString("D"), storeIdentity,
                            archiveId, layout.LivePrefix, "full");
                        if (JsonSerializer.Deserialize<Header>(line, Options) != expected)
                        {
                            throw new InvalidDataException("Regional inventory scope, stage or run differs.");
                        }
                        header = true;
                    }
                    else if (IsFooter(line))
                    {
                        var summary = JsonSerializer.Deserialize<Footer>(line, Options) ??
                            throw new InvalidDataException("Missing regional inventory summary.");
                        mac.AppendData(Encoding.ASCII.GetBytes(
                            FormattableString.Invariant($"{entries.LongCount}\n{bytes}\n")));
                        if (summary.Count != entries.LongCount || summary.Bytes != bytes ||
                            !CryptographicOperations.FixedTimeEquals(mac.GetHashAndReset(), Convert.FromHexString(summary.Mac)))
                        {
                            throw new InvalidDataException("Regional inventory totals or authentication failed.");
                        }
                        footer = true;
                    }
                    else
                    {
                        var row = JsonSerializer.Deserialize<Row>(line, Options) ??
                            throw new InvalidDataException("Missing regional inventory row.");
                        var digest = new RecoveryDigest(row.Version, row.Length, row.Sha256, row.ContentHash);
                        var relative = ArchiveLayout.RemovePrefix(row.Key, layout.LivePrefix);
                        ArchivePathRules.ValidateProjectedLiveObjectPath(relative, layout);
                        if (!digest.IsValid() || relative.Length == 0 || ArchivePathRules.IsEmptyFolderMarker(relative) ||
                            layout.ToLiveObjectKey(relative) != row.Key || !entries.TryAdd(row.Key, digest))
                        {
                            throw new InvalidDataException("Invalid or duplicate regional target evidence.");
                        }
                        bytes = checked(bytes + row.Length);
                    }
                    if (!footer) { mac.AppendData(pending.AsSpan(start, end - start + 1)); }
                    start = end + 1;
                }
                used -= start;
                if (used == pending.Length) { throw new InvalidDataException("Oversized regional inventory record."); }
                if (used > 0) { Buffer.BlockCopy(pending, start, pending, 0, used); }
            }

            if (!footer || used != 0) { throw new InvalidDataException("Truncated regional inventory."); }
            return entries;
        }
        catch
        {
            entries.Dispose();
            throw;
        }
    }

    private static bool IsFooter(ReadOnlySpan<byte> line)
    {
        var reader = new Utf8JsonReader(line);
        return reader.Read() && reader.TokenType == JsonTokenType.StartObject &&
            reader.Read() && reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("Count");
    }

    private static IncrementalHash CreateAuthenticator(string? path)
    {
        using var file = OpenPrivateFile(path);
        Span<byte> key = stackalloc byte[32];
        try
        {
            file.ReadExactly(key);
            if (file.ReadByte() != -1) { throw new InvalidDataException("Expected a 32-byte inventory key."); }
            return IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static FileStream OpenPrivateFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            throw new InvalidDataException("An absolute regional inventory and private key path are required.");
        }
        TemporaryStorageValidation.ValidateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("Regional inventory inputs must be ordinary files.");
        }
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, MaximumLineBytes,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private sealed record Header
    (
        string Schema, string RunId, string StoreIdentity, string ArchiveId, string LivePrefix, string Stage
    );

    private sealed record Row(string Key, string Version, long Length, string Sha256, string ContentHash);
    private sealed record Footer(long Count, long Bytes, string Mac);
}
