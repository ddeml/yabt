using System.Security.Cryptography;
using Azure;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Yabt.Common;

namespace Yabt.AzureBlob.Implementation;

internal static class AzureStagedUpload
{
    internal const int DefaultBlockSize = 8 * 1024 * 1024;

    internal static long GetBlockSize(BlockBlobClient blob, long expectedLength, long blockSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expectedLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockSize);
        // Use the smallest larger block that fits this stream in the service's block list.
        var minimumBlockSize = expectedLength == 0 ? 0 : 1 + (expectedLength - 1) / blob.BlockBlobMaxBlocks;
        blockSize = Math.Max(blockSize, minimumBlockSize);
        if (blockSize > blob.BlockBlobMaxStageBlockLongBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedLength), "Object exceeds Azure's block blob size limit.");
        }
        return blockSize;
    }

    internal static async Task<ETag> UploadAsync
    (
        BlockBlobClient blob,
        Stream content,
        long expectedLength,
        string contentType,
        IReadOnlyDictionary<string, string> metadata,
        Func<CancellationToken, Task> beforeCommit,
        ITemporaryContentFactory temporaryContentFactory,
        long blockSize,
        CancellationToken cancellationToken,
        string? progressDirectory = null
    )
    {
        blockSize = GetBlockSize(blob, expectedLength, blockSize);

        cancellationToken.ThrowIfCancellationRequested();
        var ownerKey = await AzureBlockIdentity.LoadOwnerKeyAsync
        (
            progressDirectory is null ? LocalStateDirectory.GetProgressDirectory() : Path.GetFullPath(progressDirectory),
            cancellationToken
        );
        var identity = new AzureBlockIdentity(blob, ownerKey);
        var staged = await identity.ReadStagingAsync(blob, cancellationToken);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81_920];
        var blockIds = new List<string>();
        var remaining = expectedLength;
        while (remaining > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var block = temporaryContentFactory.Create();
            var blockLength = Math.Min(blockSize, remaining);
            while (block.Length < blockLength)
            {
                var requested = (int)Math.Min(buffer.Length, blockLength - block.Length);
                var count = await content.ReadAsync(buffer.AsMemory(0, requested), cancellationToken);
                if (count == 0)
                {
                    throw new InvalidDataException($"Source ended before the expected {expectedLength} bytes.");
                }
                hash.AppendData(buffer, 0, count);
                await block.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            }

            await block.SealAsync(cancellationToken);
            var blockId = identity.Create(blockIds.Count, hash.GetHashAndReset());
            if (staged.TryGetValue(blockId, out var length))
            {
                if (length != blockLength)
                {
                    throw new InvalidDataException("Staged Azure block length conflicts with its content identity.");
                }
            }
            else
            {
                await using var reader = block.OpenRead();
                await blob.StageBlockAsync(blockId, reader, cancellationToken: cancellationToken);
                staged.Add(blockId, blockLength);
            }
            blockIds.Add(blockId);
            remaining -= blockLength;
        }

        if (await content.ReadAsync(buffer.AsMemory(0, 1), cancellationToken) != 0)
        {
            throw new InvalidDataException($"Source contains more than the expected {expectedLength} bytes.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        await beforeCommit(cancellationToken);
        // Commit discards omitted blocks. Detect new staging even from another
        // process sharing this user profile. The archive lock serializes YABT
        // writers across the final observation and the conditional commit.
        var current = await identity.ReadStagingAsync(blob, cancellationToken);
        if (current.Any(pair => !staged.TryGetValue(pair.Key, out var size) || pair.Value != size))
        {
            throw new InvalidDataException("Azure staging changed during upload. Check for another writer.");
        }
        var committed = await blob.CommitBlockListAsync
        (
            blockIds,
            new CommitBlockListOptions
            {
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
                HttpHeaders = new BlobHttpHeaders { ContentType = string.IsNullOrWhiteSpace(contentType) ? null : contentType },
                Metadata = metadata.Count == 0 ? null : new Dictionary<string, string>(metadata, StringComparer.Ordinal),
            },
            cancellationToken
        );
        return committed.Value.ETag;
    }
}
