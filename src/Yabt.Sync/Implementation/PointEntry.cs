using Yabt.Metadata;

namespace Yabt.Sync.Implementation;

internal sealed record PointEntry
(
    ArchiveChangeManifestEntry Entry,
    string Sha256,
    long Length,
    DateTimeOffset? TargetLastModifiedUtc = null
);
