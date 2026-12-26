using System.Buffers.Binary;
using Azure;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Yabt.Common;

namespace Yabt.AzureBlob.Implementation;

internal static class AzureStagedUpload
{
    internal const int DefaultBlockSize = 8 * 1024 * 1024;

    internal static async Task UploadAsync
    (
        BlockBlobClient blob,
        Stream content,
        long expectedLength,
        string contentType,
        IReadOnlyDictionary<string, string> metadata,
        Func<CancellationToken, Task> beforeCommit,
        ITemporaryContentFactory temporaryContentFactory,
        long blockSize,
        CancellationToken cancellationToken
    )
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

        var buffer = new byte[81_920];
        var blockIds = new List<string>();
        // Match the SDK's 48-byte IDs so a previous interrupted SDK upload can coexist.
        // Each new attempt owns its block IDs, including when another writer races the commit.
        var idBytes = new byte[48];
        Guid.NewGuid().TryWriteBytes(idBytes.AsSpan(8));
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
                await block.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            }

            await block.SealAsync(cancellationToken);
            await using var reader = block.OpenRead();
            BinaryPrimitives.WriteInt64LittleEndian(idBytes, blockIds.Count);
            var blockId = Convert.ToBase64String(idBytes);
            await blob.StageBlockAsync(blockId, reader, cancellationToken: cancellationToken);
            blockIds.Add(blockId);
            remaining -= blockLength;
        }

        if (await content.ReadAsync(buffer.AsMemory(0, 1), cancellationToken) != 0)
        {
            throw new InvalidDataException($"Source contains more than the expected {expectedLength} bytes.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        await beforeCommit(cancellationToken);
        await blob.CommitBlockListAsync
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
    }
}
