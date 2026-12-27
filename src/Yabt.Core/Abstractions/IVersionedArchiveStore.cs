using Yabt.Core.Models;

namespace Yabt.Core.Abstractions;

/// <summary>
/// Opaque versions are scoped to one store and exact key. Writes return the
/// acknowledged version, never a subsequent observation. Only comparison
/// reads consume the backup download allowance.
/// </summary>
public interface IVersionedArchiveStore :
    IArchiveMutableObjectStore, IObjectStoreOperationIdentity, IStagedObjectStore
{
    IDisposable BeginBackup(bool requireDownloadBudget = false);

    Task<ArchiveObjectInfo?> ObserveAsync(string key, CancellationToken cancellationToken);

    Task<ArchiveObjectContent> OpenComparisonAsync
    (
        string key, string version, long length, CancellationToken cancellationToken
    );

    Task<string> UploadVersionedAsync
    (
        string key, Stream content, string contentType,
        IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken
    );

    Task<string> UploadStagedVersionedAsync
    (
        string key, Stream content, long expectedLength, string contentType,
        IReadOnlyDictionary<string, string> metadata, Func<CancellationToken, Task> beforeCommit,
        CancellationToken cancellationToken
    );

    Task MoveVersionAsync
    (
        string source, string destination, string version, CancellationToken cancellationToken
    );
}
