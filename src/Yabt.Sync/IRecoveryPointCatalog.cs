namespace Yabt.Sync;

public interface IRecoveryPointCatalog
{
    IAsyncEnumerable<RecoveryPointInfo> ListAsync
    (
        string sourceRoot,
        string? targetStoreId = null,
        CancellationToken cancellationToken = default
    );
}
