namespace Yabt.Core.Abstractions;

/// <summary>
/// Creates an absent object from a single sequential source read. Staging is invisible to
/// ordinary archive reads. Only after consuming exactly the expected length and checking EOF
/// may the provider call beforeCommit and publish the complete object with create-only semantics.
/// A failed read or callback must leave the final key untouched.
/// </summary>
public interface IStagedObjectStore : IObjectStore
{
    long MinimumStagedUploadLength { get; }

    Task UploadStagedAsync
    (
        string key,
        Stream content,
        long expectedLength,
        string contentType,
        IReadOnlyDictionary<string, string> metadata,
        Func<CancellationToken, Task> beforeCommit,
        CancellationToken cancellationToken = default
    );
}
