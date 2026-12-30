using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Yabt.Common;
using Yabt.Core.Abstractions;
using Yabt.Core.Models;
using Yabt.Metadata;

namespace Yabt.Sync.Implementation;

internal sealed record PointCommit
(
    string DocumentType,
    int SchemaVersion,
    Guid RunId,
    DateTimeOffset CompletedUtc,
    string ArchiveId,
    ArchiveLayout Layout,
    string DescriptorSha256,
    string ManifestHash,
    string RootFormat,
    long ObjectCount,
    string Tree
);

internal sealed record PointSnapshot(RecoveryPointView View, ArchiveChangeManifest Manifest) : IDisposable
{
    public void Dispose()
    {
        View.Dispose();
        Manifest.Dispose();
    }
}

internal sealed class RecoveryPointCatalog
(
    ArchiveOperationContextFactory contexts,
    IChangeManifestSerializer manifests,
    IBackupRootSerializer roots,
    ITemporaryContentFactory temp
) : IRecoveryPointCatalog
{
    internal const string Descriptors = PointFiles.Prefix + "/descriptors";
    internal const string DocumentType = "yabt.recoveryPoint";

    internal static async Task<string> HashAsync(BackupRootDocument document, CancellationToken token)
    {
        using var content = document.OpenRead();
        return Convert.ToHexString(await SHA256.HashDataAsync(content, token));
    }

    private static IArchiveMutableObjectStore RequireStore(RestoreContext context) =>
        context.ArchiveStore as IArchiveMutableObjectStore ??
            throw new YabtSyncException("The selected store lacks recovery point materialization checks.");

    public async IAsyncEnumerable<RecoveryPointInfo> ListAsync
    (
        string sourceRoot,
        string? targetStoreId = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        var context = await contexts.CreateRestoreContextAsync(
            new(sourceRoot, TargetStoreId: targetStoreId), cancellationToken, listingPoints: true);
        var store = RequireStore(context);
        await store.EnsureReadyAsync(cancellationToken);
        var files = new PointFiles(store, context.Descriptor);
        await files.BindAsync(false, cancellationToken);
        await foreach (var item in store.GetFolderItemsAsync(PointFiles.Commits, cancellationToken: cancellationToken))
        {
            if (!item.IsObject || !item.Name.EndsWith(".json", StringComparison.Ordinal))
            {
                throw new YabtSyncException("Unexpected entry in the recovery point catalog.");
            }
            var id = item.Name[..^5];
            var commit = await ReadCommitAsync(files, context.Descriptor, id, cancellationToken);
            yield return new(id, commit.CompletedUtc, commit.ObjectCount);
        }
    }

    internal static async Task<PointCommit> ReadCommitAsync
    (
        PointFiles files, BackupRootDescriptor descriptor, string id, CancellationToken token
    )
    {
        var commit = await files.ReadAsync<PointCommit>(PointFiles.Key(PointFiles.Commits, id), id, token);
        if (commit.DocumentType != DocumentType || commit.SchemaVersion != 1 ||
            commit.ArchiveId != descriptor.ArchiveId || commit.Layout != descriptor.Layout ||
            commit.CompletedUtc.Offset != TimeSpan.Zero || commit.RunId == Guid.Empty ||
            commit.ObjectCount < 0 || !PointFiles.IsDigest(commit.Tree) ||
            !PointFiles.IsDigest(commit.DescriptorSha256) || !ArchiveHash.IsValid(commit.ManifestHash))
        {
            throw new YabtSyncException("Invalid recovery point or archive binding.");
        }
        return commit;
    }

    internal async Task<PointSnapshot> OpenAsync(RestoreContext context, string id, CancellationToken token)
    {
        var store = RequireStore(context);
        await store.EnsureReadyAsync(token);
        var files = new PointFiles(store, context.Descriptor);
        await files.BindAsync(false, token);
        var commit = await ReadCommitAsync(files, context.Descriptor, id, token);
        var descriptorKey = PointFiles.Key(Descriptors, commit.DescriptorSha256);
        await using var opened = await store.OpenReadAsync(descriptorKey, token);
        var document = await roots.ReadDocumentAsync(opened.Content, token, descriptorKey);
        if (await HashAsync(document, token) != commit.DescriptorSha256 ||
            document.Descriptor.ArchiveId != commit.ArchiveId ||
            document.Descriptor.RecoveryPoints != true || document.Descriptor.Layout != commit.Layout)
        {
            throw new YabtSyncException("Recovery point descriptor failed validation.");
        }

        using var index = TemporaryIndex.Create();
        using var entries = index.CreateCollection<PointEntry>();
        await foreach (var entry in new PointTree(files).ReadAsync(commit.Tree, commit.ObjectCount, token))
        {
            entries.Add(entry);
        }
        var manifest = manifests.Create(entries.Select(item => item.Entry), commit.RootFormat,
            document.ContentHash, document.ContentLength);
        try
        {
            if (manifest.ManifestHash != commit.ManifestHash)
            {
                throw new YabtSyncException("Recovery point does not reproduce the original change manifest.");
            }

            var locations = new PointLocations(store, commit.Layout, commit.ArchiveId, temp);
            var view = new RecoveryPointView(
                commit.Layout, entries, locations.OpenAsync,
                _ => Task.FromResult(new ArchiveObjectContent(document.OpenRead(), "application/json")),
                token, $"{(store as IObjectStoreOperationIdentity)?.OperationIdentity}/point/{id}");
            return new(view, manifest);
        }
        catch
        {
            manifest.Dispose();
            throw;
        }
    }
}
