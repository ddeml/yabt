using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Yabt.Common;
using Yabt.Core.Abstractions;
using Yabt.Core.Models;
using Yabt.Metadata;

namespace Yabt.Sync.Implementation;

// Only the selected point defines this namespace. Each node links to its first
// child and next sibling in the disposable index. Listing a folder reads just
// its children, regardless of the total archive or history size.
internal sealed class RecoveryPointView : IObjectStore, IObjectStoreOperationIdentity, IDisposable
{
    private sealed record Node(string? FirstChild = null, string? NextSibling = null, PointEntry? Payload = null);

    private static readonly string EmptyHash = ArchiveHash.Compute(ReadOnlySpan<byte>.Empty);
    private static readonly string EmptySha256 = Convert.ToHexString(SHA256.HashData(ReadOnlySpan<byte>.Empty));
    private readonly TemporaryIndex _index = TemporaryIndex.Create();
    private readonly DiskDictionary<Node> _nodes;
    private readonly Func<PointEntry, CancellationToken, Task<ArchiveObjectContent>> _openPayload;
    private readonly Func<CancellationToken, Task<ArchiveObjectContent>> _openRoot;
    private bool _disposed;

    public string OperationIdentity { get; }

    internal RecoveryPointView
    (
        ArchiveLayout layout,
        IEnumerable<PointEntry> entries,
        Func<PointEntry, CancellationToken, Task<ArchiveObjectContent>> openPayload,
        Func<CancellationToken, Task<ArchiveObjectContent>> openRoot,
        CancellationToken cancellationToken,
        string? operationIdentity = null
    )
    {
        _openPayload = openPayload;
        _openRoot = openRoot;
        OperationIdentity = operationIdentity ?? $"point:{Guid.NewGuid():N}";
        _nodes = _index.CreateDictionary<Node>();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArchivePathRules.ValidateInternalLayoutPrefixes(layout);
            var live = ObjectPath.Parse(layout.LivePrefix);
            if (live.IsRoot) { throw new YabtSyncException("Recovery points require an explicit live prefix."); }

            _nodes.Add(string.Empty, new());
            Add(live, null, cancellationToken);
            foreach (var point in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = ObjectPath.Parse(point.Entry.RelativePath);
                if
                (
                    path.IsRoot || !ArchiveHash.IsValid(point.Entry.ContentHash) ||
                    point.Length < 0 || point.Entry.ArtifactLength is { } length && length != point.Length ||
                    point.Sha256 is not { Length: 64 } || !point.Sha256.All(char.IsAsciiHexDigitUpper) ||
                    path.Name == ArchiveFolderMarkerFileNames.EmptyFolder &&
                    (point.Length != 0 || point.Sha256 != EmptySha256 || point.Entry.ContentHash != EmptyHash)
                )
                {
                    throw new YabtSyncException($"Recovery point lacks valid content evidence for '{path}'.");
                }

                Add(live.Combine(path), point, cancellationToken);
            }
        }
        catch (Exception)
        {
            Dispose();
            throw;
        }
    }

    private void Add(ObjectPath path, PointEntry? payload, CancellationToken cancellationToken)
    {
        var parent = path.Parent;
        if (!_nodes.TryGetValue(parent.Value, out var folder))
        {
            var missing = new Stack<ObjectPath>();
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                missing.Push(parent);
                parent = parent.Parent;
            }
            while (!_nodes.TryGetValue(parent.Value, out folder));

            while (missing.TryPop(out var child))
            {
                folder = AddChild(child, folder, null);
            }
        }
        AddChild(path, folder, payload);
    }

    private Node AddChild(ObjectPath path, Node folder, PointEntry? payload)
    {
        var marker = payload is not null && path.Name == ArchiveFolderMarkerFileNames.EmptyFolder;
        var child = new Node(NextSibling: folder.FirstChild, Payload: payload);
        if
        (
            folder.Payload is not null ||
            folder.FirstChild is { } first &&
            (marker || first.EndsWith("/" + ArchiveFolderMarkerFileNames.EmptyFolder, StringComparison.Ordinal) &&
                _nodes[first].Payload is not null) ||
            !_nodes.TryAdd(path.Value, child)
        )
        {
            throw new YabtSyncException($"Recovery point contains conflicting or duplicate path '{path}'.");
        }
        _nodes[path.Parent.Value] = folder with { FirstChild = path.Value };
        return child;
    }

    private void CheckReady(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
    }

    public Task EnsureReadyAsync(CancellationToken cancellationToken = default)
    {
        CheckReady(cancellationToken);
        return Task.CompletedTask;
    }

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        CheckReady(cancellationToken);
        return Task.FromResult
        (
            key == BackupRootFileNames.Primary ||
            _nodes.TryGetValue(ObjectPath.Parse(key).Value, out var node) && node.Payload is not null
        );
    }

    public Task<ArchiveObjectContent> OpenReadAsync(string key, CancellationToken cancellationToken = default)
    {
        CheckReady(cancellationToken);
        if (key == BackupRootFileNames.Primary) { return _openRoot(cancellationToken); }
        if (_nodes.TryGetValue(ObjectPath.Parse(key).Value, out var node) && node.Payload is { } point)
        {
            return _openPayload(point, cancellationToken);
        }
        throw new FileNotFoundException($"Object '{key}' does not exist in this recovery point.", key);
    }

    public async IAsyncEnumerable<ArchiveFolderItem> GetFolderItemsAsync
    (
        string? folderPrefix,
        bool recursive = false,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        await EnsureReadyAsync(cancellationToken);
        var path = ObjectPath.Parse(folderPrefix);
        if (path.IsRoot)
        {
            yield return ArchiveFolderItem.CreateObject(BackupRootFileNames.Primary, new(BackupRootFileNames.Primary));
        }
        if (!_nodes.TryGetValue(path.Value, out var folder) || folder.FirstChild is null) { yield break; }

        var pending = new Stack<string>();
        pending.Push(folder.FirstChild);
        while (pending.TryPop(out var key))
        {
            CheckReady(cancellationToken);
            var node = _nodes[key];
            if (node.NextSibling is not null) { pending.Push(node.NextSibling); }
            var name = ObjectPath.Parse(key).Name;
            if (node.Payload is null)
            {
                if (!recursive) { yield return ArchiveFolderItem.CreateFolder(name, key); }
                else if (node.FirstChild is not null) { pending.Push(node.FirstChild); }
                continue;
            }

            if (name == ArchiveFolderMarkerFileNames.EmptyFolder) { continue; }
            var entry = node.Payload.Entry;
            var hasTime = ArchiveChangeFingerprint.TryParse(entry.ChangeFingerprint, out _, out var time);
            yield return ArchiveFolderItem.CreateObject
            (
                name,
                new
                (
                    key, node.Payload.Length, hasTime ? time : null, entry.ContentHash,
                    entry.ChangeFingerprint, entry.Projection
                )
            );
        }
    }

    private static NotSupportedException ReadOnly() => new("A recovery point is read-only.");

    public Task InitializeAsync(CancellationToken cancellationToken = default) => throw ReadOnly();

    public Task UploadAsync
    (
        string key,
        Stream content,
        string contentType,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken = default
    ) => throw ReadOnly();

    public Task MoveAsync
    (
        string source,
        string destination,
        CancellationToken cancellationToken = default
    ) => throw ReadOnly();

    public Task MoveFolderAsync
    (
        string sourcePrefix,
        string destinationPrefix,
        CancellationToken cancellationToken = default
    ) => throw ReadOnly();

    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true;
        _nodes.Dispose();
        _index.Dispose();
    }
}
