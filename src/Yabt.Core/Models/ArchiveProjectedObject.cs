namespace Yabt.Core.Models;

public sealed record ArchiveProjectedObject
(
    string RelativePath,
    Func<CancellationToken, Task<ArchiveObjectContent>> OpenContentAsync,
    long? ContentLength = default,
    DateTimeOffset? LastModifiedUtc = default,
    string? ContentHash = default,
    string? ChangeFingerprint = default,
    ArchiveProjectionProvenance? Projection = default
)
{
    /// <summary>True when opening content reads an ordinary source file without generating an artifact.</summary>
    public bool IsDirectSourceFile { get; init; }
}
