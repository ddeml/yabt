using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yabt.Common;
using Yabt.Core.Abstractions;
using Yabt.Core.Models;

namespace Yabt.Sync.Implementation;

// Only the final content-addressed commit is visible to readers. A writer may
// leave unreachable pages, a newer hint or move intents at any other boundary.
internal sealed class PointFiles(IArchiveMutableObjectStore store, BackupRootDescriptor descriptor)
{
    internal const string Prefix = BackupRootDescriptor.RecoveryPointPrefix + "/v1";
    internal const string BindingKey = BackupRootDescriptor.RecoveryPointPrefix + "/archive.json";
    internal const string Commits = Prefix + "/commits";
    private const string HintKey = Prefix + "/candidate.json";
    private const int MaximumBytes = 4 * 1024 * 1024;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private sealed record Binding(string DocumentType, int SchemaVersion, string ArchiveId, ArchiveLayout Layout);

    private Binding Expected => new("yabt.pointCatalog", 1, descriptor.ArchiveId, descriptor.Layout);

    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    internal static bool IsDigest(string? id) =>
        id is { Length: 64 } && id.All(char.IsAsciiHexDigitUpper);

    internal static string Key(string folder, string id)
    {
        if (!IsDigest(id)) { throw new YabtSyncException("Invalid recovery point identifier or digest."); }
        return $"{folder}/{id}.json";
    }

    internal static async Task RejectProtectedTargetAsync(IObjectStore target, CancellationToken token)
    {
        if (await target.ExistsAsync(BindingKey, token) || await target.ExistsAsync(HintKey, token))
        {
            throw new YabtSyncException("This target is protected by a recovery point catalog.");
        }
        await foreach (var _ in target.GetFolderItemsAsync(Commits, cancellationToken: token))
        {
            throw new YabtSyncException("Recovery point commits survive without their catalog binding.");
        }
    }

    internal async Task BindAsync(bool create, CancellationToken token)
    {
        if (await store.ExistsAsync(BindingKey, token))
        {
            if (await ReadAsync<Binding>(BindingKey, null, token) != Expected)
            {
                throw new YabtSyncException("Recovery point catalog belongs to a different archive or layout.");
            }
            return;
        }
        if (!create) { throw new YabtSyncException("No recovery point catalog was found."); }
        await foreach (var _ in store.GetFolderItemsAsync(
            BackupRootDescriptor.RecoveryPointPrefix, cancellationToken: token))
        {
            throw new YabtSyncException("Refusing to adopt an unbound .yabt-points directory.");
        }
        await CreateAsync(BindingKey, Serialize(Expected), token);
    }

    internal static byte[] Serialize<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length > MaximumBytes)
        {
            throw new YabtSyncException("Recovery point metadata page is too large.");
        }
        return bytes;
    }

    internal async Task<T> ReadAsync<T>(string key, string? digest, CancellationToken token)
    {
        await using var opened = await store.OpenReadAsync(key, token);
        var bytes = await SmallDocument.ReadAllBytesAsync(opened.Content, MaximumBytes, key, token);
        if (digest is not null && Hash(bytes) != digest)
        {
            throw new YabtSyncException($"Recovery point metadata checksum mismatch at '{key}'.");
        }
        return JsonSerializer.Deserialize<T>(bytes, Json) ??
            throw new YabtSyncException($"Missing recovery point document at '{key}'.");
    }

    internal async Task CreateAsync(string key, byte[] bytes, CancellationToken token)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        await store.UploadAsync(key, stream, "application/json", ArchiveManifestStore.EmptyMetadata, token);
    }

    internal async Task<string> SavePageAsync<T>(T value, CancellationToken token)
    {
        var bytes = Serialize(value);
        var hash = Hash(bytes);
        var key = PageKey(hash);
        if (!await store.ExistsAsync(key, token))
        {
            await CreateAsync(key, bytes, token);
        }
        else
        {
            // Never reuse a damaged page merely because its name matches.
            await using var opened = await store.OpenReadAsync(key, token);
            var prior = await SmallDocument.ReadAllBytesAsync(opened.Content, MaximumBytes, key, token);
            if (!prior.AsSpan().SequenceEqual(bytes))
            {
                throw new YabtSyncException($"Existing recovery point page is damaged at '{key}'.");
            }
        }
        return hash;
    }

    internal static string PageKey(string hash)
    {
        if (!IsDigest(hash)) { throw new YabtSyncException("Invalid recovery point page identifier."); }
        return $"{Prefix}/pages/{hash[..2]}/{hash}.json";
    }

    internal async Task<string?> CandidateAsync(CancellationToken token)
    {
        if (!await store.ExistsAsync(HintKey, token)) { return null; }
        string id;
        try { id = await ReadAsync<string>(HintKey, null, token); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or YabtSyncException)
        {
            // A damaged hint only costs another full comparison.
            return null;
        }
        return IsDigest(id) && await store.ExistsAsync(Key(Commits, id), token) ? id : null;
    }

    internal async Task PublishAsync(byte[] commit, string id, CancellationToken token)
    {
        var bytes = Serialize(id);
        if (await store.ExistsAsync(HintKey, token))
        {
            var prior = await ArchiveContentTransfer.ComputeStoredObjectHashAsync(store, HintKey, token);
            using var stream = new MemoryStream(bytes, writable: false);
            if (!await store.TryReplaceIfContentHashMatchesAsync(
                HintKey, prior, stream, "application/json", ArchiveManifestStore.EmptyMetadata, token))
            {
                throw new YabtSyncException("Recovery point candidate changed during publication.");
            }
        }
        else
        {
            await CreateAsync(HintKey, bytes, token);
        }
        await CreateAsync(Key(Commits, id), commit, token);
    }
}
