namespace Yabt.Sync;

public sealed record SyncRunRequest
(
    string SourceRoot,
    bool DryRun = default,
    string? TargetStoreId = default,
    bool ByteForByte = default,
    string? DestinationRoot = default,
    bool ReplaceRootDescriptor = default,
    string? PointId = null
);
