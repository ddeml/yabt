using System.Runtime.CompilerServices;
using Yabt.Common;
using Yabt.Core.Abstractions;
using Yabt.Core.Models;
using Yabt.Metadata;

namespace Yabt.Sync.Implementation;

internal sealed class PointWriter
(
    IArchiveMutableObjectStore store,
    BackupRootDescriptor descriptor,
    DiskDictionary<PointEntry> verified,
    ITemporaryContentFactory temp,
    TimeProvider clock
)
{
    private readonly PointFiles _files = new(store, descriptor);
    private long _count;

    internal PointLocations Locations { get; } = new(store, descriptor.Layout, descriptor.ArchiveId, temp);

    internal bool MatchesTarget(string relativePath, ArchiveObjectInfo target) =>
        verified.TryGetValue(relativePath, out var item) && MatchesTarget(item, target);

    private static bool MatchesTarget(PointEntry item, ArchiveObjectInfo target) =>
        item.TargetLastModifiedUtc.HasValue &&
        item.TargetLastModifiedUtc == target.LastModifiedUtc && item.Length == target.ContentLength;

    // Reuse is permitted only for an acknowledged generation and the exact
    // valid live manifest. A lost candidate or interrupted mutation costs a
    // full comparison. No earlier history is interpreted as a complete state.
    internal async Task<bool> PrepareAsync
    (
        ArchiveChangeManifest? previous, BackupRootDocument? archivedRoot, bool full, CancellationToken token
    )
    {
        await _files.BindAsync(true, token);
        if (full || previous is null || archivedRoot is null ||
            await _files.CandidateAsync(token) is not { } id)
        {
            return false;
        }
        var commit = await RecoveryPointCatalog.ReadCommitAsync(_files, descriptor, id, token);
        if (previous.ManifestHash != commit.ManifestHash ||
            commit.DescriptorSha256 != await RecoveryPointCatalog.HashAsync(archivedRoot, token))
        {
            return false;
        }

        using var prior = previous.Entries.GetEnumerator();
        await foreach (var item in new PointTree(_files).ReadAsync(commit.Tree, commit.ObjectCount, token))
        {
            if (!prior.MoveNext() || item.Entry != prior.Current)
            {
                throw new YabtSyncException("Recovery point and live manifest entries disagree.");
            }
            verified.Add(item.Entry.RelativePath, item);
        }
        if (prior.MoveNext()) { throw new YabtSyncException("Incomplete recovery point evidence."); }
        return true;
    }

    internal async Task<string> PublishAsync
    (
        ArchiveChangeManifest manifest, BackupRootDocument document, CancellationToken token
    )
    {
        var digest = await RecoveryPointCatalog.HashAsync(document, token);
        var key = PointFiles.Key(RecoveryPointCatalog.Descriptors, digest);
        if (await store.ExistsAsync(key, token))
        {
            await using var old = await store.OpenReadAsync(key, token);
            var prior = await System.Security.Cryptography.SHA256.HashDataAsync(old.Content, token);
            if (Convert.ToHexString(prior) != digest)
            {
                throw new YabtSyncException("The saved recovery point descriptor is damaged.");
            }
        }
        else
        {
            using var stream = document.OpenRead();
            await store.UploadAsync(key, stream, "application/json", ArchiveManifestStore.EmptyMetadata, token);
        }

        var tree = await new PointTree(_files).SaveAsync(CaptureAsync(manifest, token), token);
        var commit = new PointCommit(
            RecoveryPointCatalog.DocumentType, 1, Guid.NewGuid(), clock.GetUtcNow(),
            descriptor.ArchiveId, descriptor.Layout, digest, manifest.ManifestHash,
            manifest.RootFormat!, _count, tree);
        var bytes = PointFiles.Serialize(commit);
        var id = PointFiles.Hash(bytes);
        await _files.PublishAsync(bytes, id, token);
        return id;
    }

    private async IAsyncEnumerable<PointEntry> CaptureAsync
    (
        ArchiveChangeManifest manifest, [EnumeratorCancellation] CancellationToken token
    )
    {
        // One listing, including brand new files, supplies target-side change
        // evidence for the next incremental run. Never list a folder per file.
        using var index = TemporaryIndex.Create();
        using var live = index.CreateDictionary<ArchiveObjectInfo>();
        await foreach (var item in store.GetFolderItemsAsync(descriptor.Layout.LivePrefix, true, token))
        {
            if (item.Object is { } info) { live.Add(item.Key, info); }
        }
        foreach (var entry in manifest.Entries)
        {
            token.ThrowIfCancellationRequested();
            var key = descriptor.Layout.ToLiveObjectKey(entry.RelativePath);
            if (!await store.IsIndependentMaterializationAsync(key, token))
            {
                throw new YabtSyncException($"Recovery point requires independent materialization at '{key}'.");
            }
            var marker = ArchivePathRules.IsEmptyFolderMarker(entry.RelativePath);
            if (!live.TryGetValue(key, out var info) && !marker)
            {
                throw new YabtSyncException($"Missing recovery point payload at '{key}'.");
            }
            if (info is not null) { live.Remove(key); }
            ++_count;
            if (info is not null && verified.TryGetValue(entry.RelativePath, out var previous) &&
                MatchesTarget(previous, info) && previous.Entry == entry)
            {
                yield return previous;
                continue;
            }

            await using var opened = await store.OpenReadAsync(key, token);
            using var hashing = new ContentHashingReadStream(opened.Content, includeSha256: true);
            await hashing.CopyToAsync(Stream.Null, token);
            if (hashing.CompleteHash() != entry.ContentHash ||
                entry.ArtifactLength is { } length && length != hashing.BytesRead ||
                info?.ContentLength is { } observed && observed != hashing.BytesRead ||
                marker && hashing.BytesRead != 0)
            {
                throw new YabtSyncException($"Recovery point read-back failed for '{key}'.");
            }
            yield return new(entry, hashing.Sha256!, hashing.BytesRead, info?.LastModifiedUtc);
        }
        if (live.LongCount != 0) { throw new YabtSyncException("Unexpected payload outside the point manifest."); }
    }
}
