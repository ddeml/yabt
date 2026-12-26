namespace Yabt.Core.Abstractions;

/// <summary>
/// For stores whose server-side moves can outlive a process. Only a locked
/// backup can finish a previous history move. Other callers must refuse an
/// unresolved move before trusting live or history contents. The backup
/// supplies a predicate over the saved source and destination keys. Null
/// requests a read-only check that fails if any move is outstanding.
/// </summary>
public interface IArchiveMoveRecovery
{
    Task CheckPendingMoveAsync
    (
        Func<string, string, bool>? canResume,
        CancellationToken cancellationToken = default
    );
}
