namespace Yabt.Sync;

public sealed record SyncRunResult
(
    bool Completed,
    string Message,
    int NewCount = default,
    int ChangedCount = default,
    int ExtraCount = default,
    int UnchangedCount = default,
    IReadOnlyList<SyncItemFailure>? Failures = default,
    string? PointId = null
)
{
    public int FailedCount => Failures?.Count ?? 0;
}
