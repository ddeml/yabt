using System.Text;
using System.Text.Json;
using Yabt.Common;
using Yabt.Core.Abstractions;
using Yabt.Core.Models;

namespace Yabt.Sync.Implementation;

/// <summary>
/// Maps a live path and content version to its first proven history copy.
/// The archive writer records the intended location before a move. A reader
/// can still use the matching live bytes until the move takes effect.
/// </summary>
internal sealed class PointLocations
(
    IArchiveMutableObjectStore _store,
    ArchiveLayout _layout,
    string _archiveId,
    ITemporaryContentFactory _temp
)
{
    private const int MaximumLocationBytes = 1 << 20;
    private const string DocumentType = "yabt.pointLocation";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Digest Empty = new(0, PointFiles.Hash([]), ArchiveHash.Compute([]));

    internal async Task BeforeMoveAsync
    (
        string sourceKey,
        string destinationKey,
        bool isFolder,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ArchiveHistoryKeyAllocator.IsHistoryMove(_layout, sourceKey, destinationKey))
        {
            throw new YabtSyncException($"Invalid recovery point move from '{sourceKey}' to '{destinationKey}'.");
        }

        if (!isFolder)
        {
            await RecordAsync(sourceKey, destinationKey, cancellationToken);
            return;
        }

        // Record every payload before allowing the single physical folder move.
        var descendants = _store.GetFolderItemsAsync(sourceKey, recursive: true, cancellationToken);
        await foreach (var item in descendants)
        {
            if (item.IsFolder) { continue; }
            var suffix = ArchiveLayout.RemovePrefix(item.Key, sourceKey);
            if (suffix.Length == 0)
            {
                throw new YabtSyncException($"Ambiguous recovery point folder '{sourceKey}'.");
            }
            await RecordAsync(item.Key, $"{destinationKey}/{suffix}", cancellationToken);
        }
    }

    internal async Task<ArchiveObjectContent> OpenAsync(PointEntry entry, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var relativePath = entry.Entry.RelativePath;
        var live = _layout.ToLiveObjectKey(relativePath);
        if (entry.Length < 0 || !PointFiles.IsDigest(entry.Sha256) ||
            !ArchiveHash.IsValid(entry.Entry.ContentHash) ||
            entry.Entry.ArtifactLength is { } length && length != entry.Length)
        {
            throw new YabtSyncException($"Invalid recovery point evidence for '{live}'.");
        }
        var digest = new Digest(entry.Length, entry.Sha256, entry.Entry.ContentHash!);

        // Folder listings hide these markers. Their exact bytes are recoverable
        // from the point even if the entire folder moved in a single rename.
        if (ArchivePathRules.IsEmptyFolderMarker(relativePath))
        {
            if (digest != Empty) { throw new YabtSyncException($"Invalid recovery point marker '{live}'."); }
            return new(new MemoryStream([], writable: false));
        }

        var location = await ReadLocationAsync(LocationKey(live, entry.Sha256), live, digest, cancellationToken);
        var key = location is not null && await _store.ExistsAsync(location.History, cancellationToken) ?
            location.History : live;

        // Only expose a sealed, verified lease. A concurrent rename can fail
        // this read, but cannot substitute a different version into a restore.
        await using var buffer = _temp.Create();
        await using var opened = await OpenIndependentAsync(key, cancellationToken);
        await CopyAsync(opened.Content, buffer, key, digest, cancellationToken);
        await buffer.SealAsync(cancellationToken);
        return new(buffer.OpenRead(), opened.ContentType, opened.Metadata);
    }

    private async Task RecordAsync(string live, string history, CancellationToken cancellationToken)
    {
        if (await _store.ExistsAsync(history, cancellationToken))
        {
            throw new YabtSyncException($"Recovery point history destination '{history}' is already occupied.");
        }

        Digest digest;
        await using (var opened = await OpenIndependentAsync(live, cancellationToken))
        {
            digest = await CopyAsync(opened.Content, Stream.Null, live, null, cancellationToken);
        }

        var key = LocationKey(live, digest.Sha256);
        var previous = await ReadLocationAsync(key, live, digest, cancellationToken);
        if (previous is not null && await _store.ExistsAsync(previous.History, cancellationToken))
        {
            await using var backing = await OpenIndependentAsync(previous.History, cancellationToken);
            await CopyAsync(backing.Content, Stream.Null, previous.History, digest, cancellationToken);
            return;
        }

        var location = new Location(DocumentType, 1, _archiveId, _layout, live, history, digest);
        var document = new Document(location, PointFiles.Hash(PointFiles.Serialize(location)));
        var bytes = PointFiles.Serialize(document);
        if (bytes.Length > MaximumLocationBytes)
        {
            throw new YabtSyncException($"Recovery point location exceeds size limit for '{live}'.");
        }

        using var content = new MemoryStream(bytes, writable: false);
        if (previous is null)
        {
            await _store.UploadAsync
            (
                key, content, "application/json", ArchiveManifestStore.EmptyMetadata, cancellationToken
            );
            return;
        }

        // An interrupted move left only its intent. The current live version
        // has just been read in full. Retarget only this exact dangling record.
        var replaced = await _store.TryReplaceIfContentHashMatchesAsync
        (
            key, previous.ContentHash, content, "application/json", ArchiveManifestStore.EmptyMetadata, cancellationToken
        );
        if (!replaced) { throw new YabtSyncException($"Recovery point location '{key}' changed during move."); }
    }

    private async Task<Existing?> ReadLocationAsync
    (
        string key,
        string live,
        Digest digest,
        CancellationToken cancellationToken
    )
    {
        if (!await _store.ExistsAsync(key, cancellationToken)) { return null; }

        try
        {
            await using var opened = await OpenIndependentAsync(key, cancellationToken);
            var bytes = await SmallDocument.ReadAllBytesAsync
            (
                opened.Content, MaximumLocationBytes, key, cancellationToken
            );
            var document = JsonSerializer.Deserialize<Document>(bytes, PointFiles.Json);
            if (document?.Location is not { } location ||
                location != new Location(DocumentType, 1, _archiveId, _layout, live, location.History, digest) ||
                !ArchiveHistoryKeyAllocator.IsHistoryMove(_layout, live, location.History) ||
                document.Checksum != PointFiles.Hash(PointFiles.Serialize(location)))
            {
                throw new InvalidDataException("Invalid location binding, history path or checksum.");
            }
            return new(location.History, ArchiveHash.Compute(bytes));
        }
        catch (Exception ex)
        {
            throw new YabtSyncException($"Failed to read recovery point location '{key}' for '{live}'.", ex);
        }
    }

    private async Task<ArchiveObjectContent> OpenIndependentAsync(string key, CancellationToken cancellationToken)
    {
        if (!await _store.IsIndependentMaterializationAsync(key, cancellationToken))
        {
            throw new YabtSyncException($"Recovery point object '{key}' is not independently materialized.");
        }
        return await _store.OpenReadAsync(key, cancellationToken);
    }

    private static async Task<Digest> CopyAsync
    (
        Stream source,
        Stream destination,
        string key,
        Digest? expected,
        CancellationToken cancellationToken
    )
    {
        if (expected is not null && source.CanSeek && source.Length != expected.Length)
        {
            throw new YabtSyncException($"Recovery point length mismatch for '{key}'.");
        }

        using var hashing = new ContentHashingReadStream(source, includeSha256: true);
        await hashing.CopyToAsync(destination, cancellationToken);
        var contentHash = hashing.CompleteHash();
        var actual = new Digest(hashing.BytesRead, hashing.Sha256!, contentHash);
        if (expected is not null && actual != expected)
        {
            throw new YabtSyncException($"Recovery point content mismatch for '{key}'.");
        }
        return actual;
    }

    private static string LocationKey(string live, string sha256)
    {
        var token = PointFiles.Hash(StrictUtf8.GetBytes($"{live}\0{sha256}"));
        return $"{PointFiles.Prefix}/locations/{token[..2]}/{token}.json";
    }

    private sealed record Digest(long Length, string Sha256, string ContentHash);
    private sealed record Location
    (
        string DocumentType,
        int SchemaVersion,
        string ArchiveId,
        ArchiveLayout Layout,
        string Live,
        string History,
        Digest Digest
    );

    private sealed record Document(Location Location, string Checksum);
    private sealed record Existing(string History, string ContentHash);
}
