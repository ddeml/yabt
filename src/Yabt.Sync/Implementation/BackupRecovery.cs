using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Yabt.Common;
using Yabt.Core.Abstractions;
using Yabt.Core.Models;

namespace Yabt.Sync.Implementation;

/// <summary>
/// A receipt describes just the exact target bytes. Rebuild the projection
/// from the current source, including every role in a generated package.
/// Never promote a weak source fingerprint to content evidence.
/// </summary>
internal sealed class BackupRecovery
(
    IVersionedArchiveStore _store,
    RecoveryPages _pages,
    bool _writeChanges,
    DiskDictionary<RecoveryDigest>? _inventory,
    ITemporaryContentFactory _temporary,
    ILogger _logger
) : IDisposable
{
    private long _sourceBytes;
    private long _comparisonBytes;
    private long _avoidedBytes;
    private long _matches;
    private long _imports;
    private long _reads;

    internal static string Binding(ArchiveSyncContext context, string targetIdentity) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Scheme = 1,
            Target = targetIdentity,
            context.TargetDescriptor.ArchiveId,
            context.TargetDescriptor.Layout,
            Source = (context.SourceStore as IObjectStoreOperationIdentity)?.OperationIdentity,
            context.SourcePrefix,
            context.SourceDocument?.ContentHash,
            context.Policy.Format,
        })));

    internal async Task<ProjectedObjectComparison> CompareAsync
    (
        ArchiveProjectedObject projected, ArchiveObjectInfo target, bool byteForByte,
        CancellationToken cancellationToken
    )
    {
        _logger.LogTrace(nameof(CompareAsync));
        if (target.Version is not { Length: > 0 } version || target.ContentLength is not >= 0)
        {
            throw new InvalidDataException("A versioned comparison requires a listed version and length.");
        }
        var length = target.ContentLength.Value;
        var key = target.Key;
        _logger.ReportObjectReadOperation(projected.RelativePath, "backup source comparison");
        await using var replay = _temporary.Create();
        RecoveryDigest current;
        ArchiveObjectContent source;
        await using (source = await projected.OpenContentAsync(cancellationToken))
        {
            using var hashing = new ContentHashingReadStream(source.Content, includeSha256: true);
            await hashing.CopyToAsync(replay, ArchiveContentTransfer.DefaultBufferSize, cancellationToken);
            var contentHash = hashing.CompleteHash();
            if (projected.ContentLength is long expected && hashing.BytesRead != expected)
            {
                throw new InvalidDataException("Source length changed during comparison.");
            }
            current = new(version, hashing.BytesRead, hashing.Sha256!, contentHash);
            _sourceBytes += hashing.BytesRead;
        }
        await replay.SealAsync(cancellationToken);

        var matches = false;
        if (current.Length == length)
        {
            var known = byteForByte ? null : await _pages.FindAsync(key, cancellationToken);
            var persisted = known?.Version == version && known.Length == length && known.IsValid();
            if (!persisted && !byteForByte && _inventory is not null &&
                _inventory.TryGetValue(key, out var imported) && imported.Version == version && imported.Length == length)
            {
                known = imported;
                _imports++;
            }

            if (known?.Version == version && known.Length == length && known.IsValid())
            {
                _avoidedBytes += length;
                matches = current == known;
                if (matches) { _matches++; }
            }
            else if (!byteForByte && length == 0)
            {
                // There is only one possible zero-byte payload.
                matches = true;
            }
            else
            {
                _logger.ReportObjectReadOperation(projected.RelativePath, "backup target comparison");
                _reads++;
                _comparisonBytes += length;
                await using var original = replay.OpenRead();
                await using var remote = await _store.OpenComparisonAsync(key, version, length, cancellationToken);
                if (remote.Version != version) { throw new InvalidDataException("Comparison version mismatch."); }
                matches = await EqualAsync(original, remote.Content, length, cancellationToken);
            }
            if (matches && !persisted && _writeChanges)
            {
                await _pages.RecordAsync(key, current, cancellationToken);
            }
        }

        if (matches)
        {
            return new(true, ArchiveContentTransfer.CreateManifestEntry(
                projected.RelativePath, projected, length, current.ContentHash), null);
        }

        return new(false, null, !_writeChanges ? null :
            new ArchiveObjectContent(replay.OpenRead(), source.ContentType, source.Metadata));
    }

    private static async Task<bool> EqualAsync
    (
        Stream source, Stream target, long length, CancellationToken cancellationToken
    )
    {
        var local = ArrayPool<byte>.Shared.Rent(ArchiveContentTransfer.DefaultBufferSize);
        var remote = ArrayPool<byte>.Shared.Rent(ArchiveContentTransfer.DefaultBufferSize);
        try
        {
            var equal = true;
            while (length > 0)
            {
                var count = (int)Math.Min(length, ArchiveContentTransfer.DefaultBufferSize);
                await source.ReadExactlyAsync(local.AsMemory(0, count), cancellationToken);
                await target.ReadExactlyAsync(remote.AsMemory(0, count), cancellationToken);
                equal &= local.AsSpan(0, count).SequenceEqual(remote.AsSpan(0, count));
                length -= count;
            }
            if (await target.ReadAsync(remote.AsMemory(0, 1), cancellationToken) != 0)
            {
                throw new InvalidDataException("Comparison response exceeded the observed length.");
            }
            return equal;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(local);
            ArrayPool<byte>.Shared.Return(remote);
        }
    }

    public void Dispose() => _logger.LogBackupRecovery
    (
        _matches, _imports, _sourceBytes, _avoidedBytes, _reads, _comparisonBytes
    );
}
