using Yabt.Core.Models;

namespace Yabt.Core.Abstractions;

public interface IBackupRootStoreResolver
{
    string StoreKind { get; }

    /// <summary>Supports independent materializations and atomic history moves under the writer lock.</summary>
    bool SupportsRecoveryPoints => false;

    IObjectStore ResolveStore
    (
        BackupRootStore store,
        string descriptorRootPath
    );
}
