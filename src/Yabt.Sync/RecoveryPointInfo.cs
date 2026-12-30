namespace Yabt.Sync;

public sealed record RecoveryPointInfo
(
    string Id,
    DateTimeOffset CompletedUtc,
    long ObjectCount
);
