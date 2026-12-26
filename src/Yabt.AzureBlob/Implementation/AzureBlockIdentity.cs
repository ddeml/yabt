using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Yabt.Common;

namespace Yabt.AzureBlob.Implementation;

/// <summary>
/// Block lists expose names and lengths only. Bind each 48-byte ID to this
/// uploader, blob, position and exact contents. The second tag also lets us
/// recognize our own abandoned blocks after a change to the source file.
/// </summary>
internal sealed class AzureBlockIdentity
{
    private const int IdLength = 48;
    private const int TagLength = IdLength - SHA256.HashSizeInBytes;
    private readonly byte[] _blobKey;

    public AzureBlockIdentity(BlockBlobClient blob, byte[] ownerKey)
    {
        var scope = "yabt.azure-block-v1\0" + blob.Uri.GetLeftPart(UriPartial.Path);
        _blobKey = HMACSHA256.HashData(ownerKey, Encoding.UTF8.GetBytes(scope));
    }

    public string Create(int index, ReadOnlySpan<byte> contentDigest)
    {
        Span<byte> input = stackalloc byte[sizeof(int) + SHA256.HashSizeInBytes];
        BinaryPrimitives.WriteInt32LittleEndian(input, index);
        contentDigest.CopyTo(input[sizeof(int)..]);

        Span<byte> id = stackalloc byte[IdLength];
        HMACSHA256.HashData(_blobKey, input, id[..SHA256.HashSizeInBytes]);
        GetTag(id[..SHA256.HashSizeInBytes]).CopyTo(id[^TagLength..]);
        return Convert.ToBase64String(id);
    }

    private byte[] GetTag(ReadOnlySpan<byte> digest) => HMACSHA256.HashData(_blobKey, digest)[..TagLength];

    private bool Owns(string name)
    {
        Span<byte> id = stackalloc byte[IdLength];
        return name.Length == 64 &&
            Convert.TryFromBase64String(name, id, out var length) &&
            length == IdLength &&
            CryptographicOperations.FixedTimeEquals(id[^TagLength..], GetTag(id[..SHA256.HashSizeInBytes]));
    }

    public async Task<Dictionary<string, long>> ReadStagingAsync
    (
        BlockBlobClient blob,
        CancellationToken cancellationToken
    )
    {
        var staged = new Dictionary<string, long>(StringComparer.Ordinal);
        Response<BlockList> response;
        try
        {
            response = await blob.GetBlockListAsync
            (
                BlockListTypes.Uncommitted,
                cancellationToken: cancellationToken
            );
        }
        catch (RequestFailedException ex) when (ex.Status == 404 && ex.ErrorCode == "BlobNotFound")
        {
            return staged;
        }

        foreach (var block in response.Value.UncommittedBlocks)
        {
            if (!Owns(block.Name) || !staged.TryAdd(block.Name, block.SizeLong))
            {
                // A successful block-list commit would discard omitted blocks.
                throw new InvalidDataException
                (
                    "Unrecognized uncommitted Azure blocks. Check for another writer or wait for staging to expire."
                );
            }
        }
        return staged;
    }

    // Keep the owner key private and independent of credentials and archive
    // metadata. Losing the key disables reuse of pending work, never reads of
    // committed blobs.
    internal static async Task<byte[]> LoadOwnerKeyAsync(string directory, CancellationToken cancellationToken)
    {
        TemporaryStorageValidation.ValidateDirectory(directory);
        LocalStateDirectory.CreatePrivateDirectory(directory);
        TemporaryStorageValidation.ValidateDirectory(directory);
        var path = Path.Combine(directory, "azure-block-owner-v1.key");
        if (!File.Exists(path))
        {
            var candidate = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".new");
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
            };
            if (!OperatingSystem.IsWindows()) { options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; }
            var file = new FileStream(candidate, options);
            try
            {
                await using (file)
                {
                    await file.WriteAsync(RandomNumberGenerator.GetBytes(SHA256.HashSizeInBytes), cancellationToken);
                }
                File.Move(candidate, path);
            }
            catch (IOException) when (File.Exists(path))
            {
                // A concurrent initializer won. Read its complete key below.
                File.Delete(candidate);
            }
            catch
            {
                File.Delete(candidate);
                throw;
            }
        }
        // A winning initializer can still hold its rename handle on Windows.
        await using var input = new FileStream
        (
            path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            bufferSize: 1, useAsync: true
        );
        if (input.Length != SHA256.HashSizeInBytes)
        {
            throw new InvalidDataException("Invalid local Azure block owner key.");
        }
        var key = new byte[SHA256.HashSizeInBytes];
        await input.ReadExactlyAsync(key, cancellationToken);
        return key;
    }
}
