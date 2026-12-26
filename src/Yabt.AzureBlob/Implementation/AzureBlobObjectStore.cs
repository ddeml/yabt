using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yabt.Common;
using Yabt.Core.Abstractions;
using Yabt.Core.Models;

namespace Yabt.AzureBlob.Implementation;

internal sealed class AzureBlobObjectStore
(
    IOptionsMonitor<AzureBlobObjectStoreOptions> _options,
    AzureBlobContainerClientFactory _containerClientFactory,
    ILogger<AzureBlobObjectStore> _logger,
    TimeProvider _timeProvider,
    ITemporaryContentFactory _temporaryContentFactory,
    IConfiguration? _configuration = null
) : IArchiveMutableObjectStore, IObjectStoreOperationIdentity, IStagedObjectStore
{
    private readonly object _contextLock = new();
    private AzureBlobObjectStoreContext? _context;

    public long MinimumStagedUploadLength => AzureStagedUpload.DefaultBlockSize;

    public async Task UploadStagedAsync
    (
        string key,
        Stream content,
        long expectedLength,
        string contentType,
        IReadOnlyDictionary<string, string> metadata,
        Func<CancellationToken, Task> beforeCommit,
        CancellationToken cancellationToken = default
    )
    {
        var normalizedKey = NormalizeObjectKey(key);
        _logger.LogAzureBlobObjectUpload(normalizedKey);
        try
        {
            var context = GetContext();
            var blob = context.ContainerClient.GetBlockBlobClient(GetBlobName(context, normalizedKey));
            await AzureStagedUpload.UploadAsync
            (
                blob, content, expectedLength, contentType, metadata, beforeCommit,
                _temporaryContentFactory, AzureStagedUpload.DefaultBlockSize, cancellationToken,
                _configuration?["Sync:ProgressDirectory"]
            );
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new YabtAzureBlobException($"Staged upload failed for Azure Blob object '{normalizedKey}'.", ex);
        }
    }

    public string OperationIdentity
    {
        get
        {
            var context = GetContext();
            var location = new UriBuilder(context.ContainerClient.Uri)
            {
                UserName = string.Empty,
                Password = string.Empty,
                Query = string.Empty,
                Fragment = string.Empty,
            };
            return "azureBlob-v1:" + Convert.ToHexString
            (
                SHA256.HashData(Encoding.UTF8.GetBytes(location.Uri.AbsoluteUri + "\0" + context.ObjectStorePrefix))
            );
        }
    }

    public Task<bool> IsIndependentMaterializationAsync
    (
        string key,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogTrace(nameof(IsIndependentMaterializationAsync));

        cancellationToken.ThrowIfCancellationRequested();
        _ = NormalizeObjectKey(key);
        return Task.FromResult(true);
    }

    public async Task EnsureReadyAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogTrace(nameof(EnsureReadyAsync));

        try
        {
            var context = GetContext();
            await context.ContainerClient.GetPropertiesAsync(cancellationToken: cancellationToken);
            _logger.LogAzureBlobStoreReady(context.ContainerClient.Name);
        }
        catch (Exception ex)
        {
            throw new YabtAzureBlobException(
                "Azure Blob object store could not read the existing configured container.",
                ex);
        }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogTrace(nameof(InitializeAsync));

        try
        {
            var context = GetContext();
            await context.ContainerClient.CreateIfNotExistsAsync
            (
                PublicAccessType.None,
                cancellationToken: cancellationToken
            );
            _logger.LogAzureBlobStoreReady(context.ContainerClient.Name);
        }
        catch (Exception ex)
        {
            throw new YabtAzureBlobException(
                "Azure Blob object store could not ensure the configured container exists.",
                ex);
        }
    }

    public async Task UploadAsync
    (
        string key,
        Stream content,
        string contentType,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogTrace(nameof(UploadAsync));

        var normalizedKey = NormalizeObjectKey(key);
        _logger.LogAzureBlobObjectUpload(normalizedKey);
        try
        {
            var context = GetContext();
            var blob = GetBlobClient(context, normalizedKey);
            var uploadOptions = new BlobUploadOptions
            {
                Conditions = new BlobRequestConditions
                {
                    IfNoneMatch = ETag.All,
                },
                HttpHeaders = new BlobHttpHeaders
                {
                    ContentType = string.IsNullOrWhiteSpace(contentType) ? null : contentType,
                },
                Metadata = metadata.Count == 0 ?
                    null :
                    new Dictionary<string, string>(metadata, StringComparer.Ordinal),
                TransferOptions = context.UploadTransferOptions,
            };

            await blob.UploadAsync(content, uploadOptions, cancellationToken);
        }
        catch (Exception ex)
        {
            throw new YabtAzureBlobException(
                $"Upload failed for Azure Blob object '{normalizedKey}'.",
                ex);
        }
    }

    public async Task<ArchiveObjectContent> OpenReadAsync
    (
        string key,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogTrace(nameof(OpenReadAsync));

        var normalizedKey = NormalizeObjectKey(key);
        _logger.LogAzureBlobObjectRead(normalizedKey);
        try
        {
            var context = GetContext();
            var blob = GetBlobClient(context, normalizedKey);
            var download = await blob.DownloadStreamingAsync(cancellationToken: cancellationToken);
            var details = download.Value.Details;

            return new
            (
                download.Value.Content,
                string.IsNullOrWhiteSpace(details.ContentType) ?
                    "application/octet-stream" :
                    details.ContentType,
                details.Metadata.Count == 0 ?
                    null :
                    new Dictionary<string, string>(details.Metadata, StringComparer.Ordinal)
            );
        }
        catch (Exception ex)
        {
            throw new YabtAzureBlobException(
                $"Open read failed for Azure Blob object '{normalizedKey}'.",
                ex);
        }
    }

    public async Task<bool> TryReplaceIfContentHashMatchesAsync
    (
        string key,
        string expectedContentHash,
        Stream replacementContent,
        string contentType,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogTrace(nameof(TryReplaceIfContentHashMatchesAsync));

        ArgumentNullException.ThrowIfNull(replacementContent);
        ArgumentNullException.ThrowIfNull(metadata);
        ValidateExpectedContentHash(expectedContentHash);

        var normalizedKey = NormalizeObjectKey(key);
        _logger.LogAzureBlobObjectConditionalReplace(normalizedKey);
        try
        {
            var context = GetContext();
            var blob = GetBlobClient(context, normalizedKey);
            _logger.LogAzureBlobConditionalMutationRead(normalizedKey);
            var current = await ReadCurrentHashAndETagAsync(blob, cancellationToken);
            if (!string.Equals(
                    current.ContentHash,
                    expectedContentHash,
                    StringComparison.Ordinal))
            {
                return false;
            }

            await blob.UploadAsync
            (
                replacementContent,
                new BlobUploadOptions
                {
                    Conditions = new BlobRequestConditions
                    {
                        IfMatch = current.ETag,
                    },
                    HttpHeaders = new BlobHttpHeaders
                    {
                        ContentType = string.IsNullOrWhiteSpace(contentType) ?
                            null :
                            contentType,
                    },
                    Metadata = metadata.Count == 0 ?
                        null :
                        new Dictionary<string, string>(metadata, StringComparer.Ordinal),
                    TransferOptions = context.UploadTransferOptions,
                },
                cancellationToken
            );
            return true;
        }
        catch (Exception ex)
        {
            if (IsMissingOrConditionFailed(ex))
            {
                return false;
            }

            throw new YabtAzureBlobException(
                $"Conditional replacement failed for Azure Blob object '{normalizedKey}'.",
                ex);
        }
    }

    public async Task<bool> TryDeleteIfContentHashMatchesAsync
    (
        string key,
        string expectedContentHash,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogTrace(nameof(TryDeleteIfContentHashMatchesAsync));

        ValidateExpectedContentHash(expectedContentHash);

        var normalizedKey = NormalizeObjectKey(key);
        _logger.LogAzureBlobObjectConditionalDelete(normalizedKey);
        try
        {
            var context = GetContext();
            var blob = GetBlobClient(context, normalizedKey);
            _logger.LogAzureBlobConditionalMutationRead(normalizedKey);
            var current = await ReadCurrentHashAndETagAsync(blob, cancellationToken);
            if (!string.Equals(
                    current.ContentHash,
                    expectedContentHash,
                    StringComparison.Ordinal))
            {
                return false;
            }

            await blob.DeleteAsync
            (
                DeleteSnapshotsOption.IncludeSnapshots,
                new BlobRequestConditions
                {
                    IfMatch = current.ETag,
                },
                cancellationToken
            );
            return true;
        }
        catch (Exception ex)
        {
            if (IsMissingOrConditionFailed(ex))
            {
                return false;
            }

            throw new YabtAzureBlobException(
                $"Conditional deletion failed for Azure Blob object '{normalizedKey}'.",
                ex);
        }
    }

    public async Task<bool> ExistsAsync
    (
        string key,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogTrace(nameof(ExistsAsync));

        var normalizedKey = NormalizeObjectKey(key);
        try
        {
            var context = GetContext();
            return await ExistsAsync(context, normalizedKey, cancellationToken);
        }
        catch (Exception ex)
        {
            throw new YabtAzureBlobException(
                $"Azure Blob object existence check failed for '{normalizedKey}'.",
                ex);
        }
    }

    public async IAsyncEnumerable<ArchiveFolderItem> GetFolderItemsAsync
    (
        string? folderPrefix,
        bool recursive = false,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        _logger.LogTrace(nameof(GetFolderItemsAsync));

        var context = GetContext();
        var container = context.ContainerClient;
        var objectStorePrefix = context.ObjectStorePrefix;
        var requestedPrefix = NormalizeObjectPrefix(folderPrefix);
        _logger.LogAzureBlobFolderList(requestedPrefix, recursive);
        var blobPrefix = ToBlobFolderPrefix(CombineBlobNameParts(
            objectStorePrefix,
            requestedPrefix));
        if (recursive)
        {
            var recursiveBlobs = container.GetBlobsAsync
            (
                BlobTraits.None,
                BlobStates.None,
                prefix: string.IsNullOrEmpty(blobPrefix) ? null : blobPrefix,
                cancellationToken: cancellationToken
            );

            await foreach (var blob in recursiveBlobs)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var key = ToObjectStoreKey(objectStorePrefix, blob.Name);
                if (IsEmptyFolderMarker(key))
                {
                    continue;
                }

                yield return ArchiveFolderItem.CreateObject(
                    GetObjectName(key),
                    new
                    (
                        key,
                        blob.Properties.ContentLength,
                        blob.Properties.LastModified,
                        ToContentHash(blob.Properties.ContentHash)
                    ));
            }

            yield break;
        }

        var blobs = container.GetBlobsByHierarchyAsync
        (
            BlobTraits.None,
            BlobStates.None,
            delimiter: "/",
            prefix: string.IsNullOrEmpty(blobPrefix) ? null : blobPrefix,
            cancellationToken: cancellationToken
        );

        await foreach (var blobItem in blobs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (blobItem.IsPrefix)
            {
                var folderKey = ToObjectStoreKey(
                    objectStorePrefix,
                    blobItem.Prefix[..^1]);
                yield return ArchiveFolderItem.CreateFolder(
                    GetObjectName(folderKey),
                    folderKey);
                continue;
            }

            var blob = blobItem.Blob;
            var key = ToObjectStoreKey(objectStorePrefix, blob.Name);
            if (IsEmptyFolderMarker(key))
            {
                continue;
            }

            yield return ArchiveFolderItem.CreateObject(
                GetObjectName(key),
                new
                (
                    key,
                    blob.Properties.ContentLength,
                    blob.Properties.LastModified,
                    ToContentHash(blob.Properties.ContentHash)
                ));
        }
    }

    public async Task MoveAsync
    (
        string source,
        string destination,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogTrace(nameof(MoveAsync));

        var normalizedSource = NormalizeObjectKey(source);
        var normalizedDestination = NormalizeObjectKey(destination);
        try
        {
            var context = GetContext();
            await MoveAsync
            (
                context,
                normalizedSource,
                normalizedDestination,
                cancellationToken
            );
        }
        catch (Exception ex)
        {
            throw new YabtAzureBlobException(
                $"Move failed for Azure Blob object '{normalizedSource}' to '{normalizedDestination}'.",
                ex);
        }
    }

    public async Task MoveFolderAsync
    (
        string sourcePrefix,
        string destinationPrefix,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogTrace(nameof(MoveFolderAsync));

        var normalizedSourcePrefix = NormalizeObjectKey(sourcePrefix);
        var normalizedDestinationPrefix = NormalizeObjectKey(destinationPrefix);
        _logger.LogAzureBlobFolderMove(
            normalizedSourcePrefix,
            normalizedDestinationPrefix);
        if (ArchiveLayout.IsUnderPrefix(normalizedDestinationPrefix, normalizedSourcePrefix))
        {
            throw new YabtAzureBlobException(
                "Azure Blob folder destination must not be the source folder or one of its descendants.");
        }

        try
        {
            var context = GetContext();
            var container = context.ContainerClient;
            var objectStorePrefix = context.ObjectStorePrefix;
            var blobPrefix = ToBlobFolderPrefix(GetBlobName(context, normalizedSourcePrefix));
            var moves = new List<(string Source, string Destination)>();
            _logger.LogAzureBlobFolderList(normalizedSourcePrefix, recursive: true);
            var blobs = container.GetBlobsAsync
            (
                BlobTraits.None,
                BlobStates.None,
                prefix: blobPrefix,
                cancellationToken: cancellationToken
            );

            await foreach (var blob in blobs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourceKey = ToObjectStoreKey(objectStorePrefix, blob.Name);
                var relativePath = ArchiveLayout.RemovePrefix(
                    sourceKey,
                    normalizedSourcePrefix);
                var destinationKey = ArchiveLayout.CombinePrefixAndRelativePath(
                    normalizedDestinationPrefix,
                    relativePath);
                moves.Add((sourceKey, destinationKey));
            }

            if (moves.Count == 0)
            {
                throw new YabtAzureBlobException(
                    $"Azure Blob source folder '{normalizedSourcePrefix}' does not exist.");
            }

            if (await ExistsAsync(context, normalizedDestinationPrefix, cancellationToken))
            {
                throw new YabtAzureBlobException(
                    $"Azure Blob destination path '{normalizedDestinationPrefix}' already exists as an object.");
            }

            var destinationBlobPrefix = ToBlobFolderPrefix
            (
                GetBlobName(context, normalizedDestinationPrefix)
            );
            _logger.LogAzureBlobFolderList(normalizedDestinationPrefix, recursive: true);
            var destinationBlobs = container.GetBlobsAsync
            (
                BlobTraits.None,
                BlobStates.None,
                prefix: destinationBlobPrefix,
                cancellationToken: cancellationToken
            );
            await using (var destinationEnumerator = destinationBlobs.GetAsyncEnumerator(cancellationToken))
            {
                if (await destinationEnumerator.MoveNextAsync())
                {
                    throw new YabtAzureBlobException(
                        $"Azure Blob destination folder '{normalizedDestinationPrefix}' already exists.");
                }
            }

            foreach (var move in moves)
            {
                await MoveAsync(context, move.Source, move.Destination, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            throw new YabtAzureBlobException(
                $"Move failed for Azure Blob folder '{normalizedSourcePrefix}' to '{normalizedDestinationPrefix}'.",
                ex);
        }
    }

    private async Task MoveAsync
    (
        AzureBlobObjectStoreContext context,
        string source,
        string destination,
        CancellationToken cancellationToken
    )
    {
        _logger.LogTrace(nameof(MoveAsync));
        _logger.LogAzureBlobObjectMove(source, destination);

        var sourceBlob = GetBlobClient(context, source);
        var destinationBlob = GetBlobClient(context, destination);
        var properties = await sourceBlob.GetPropertiesAsync(cancellationToken: cancellationToken);
        var sourceConditions = new BlobRequestConditions
        {
            IfMatch = properties.Value.ETag,
        };

        if (await TryCopyAndDeleteAsync
            (
                sourceBlob,
                destinationBlob,
                properties.Value,
                sourceConditions,
                cancellationToken
            ))
        {
            return;
        }

        await MoveByDownloadUploadDeleteAsync
        (
            sourceBlob,
            destinationBlob,
            properties.Value,
            sourceConditions,
            context.UploadTransferOptions,
            cancellationToken
        );
    }

    private async Task<bool> ExistsAsync
    (
        AzureBlobObjectStoreContext context,
        string key,
        CancellationToken cancellationToken
    )
    {
        _logger.LogTrace(nameof(ExistsAsync));
        _logger.LogAzureBlobObjectExists(key);

        var blob = GetBlobClient(context, key);
        var response = await blob.ExistsAsync(cancellationToken);

        return response.Value;
    }

    private async Task<bool> TryCopyAndDeleteAsync
    (
        BlobClient sourceBlob,
        BlobClient destinationBlob,
        BlobProperties properties,
        BlobRequestConditions sourceConditions,
        CancellationToken cancellationToken
    )
    {
        _logger.LogTrace(nameof(TryCopyAndDeleteAsync));

        try
        {
            var sourceUri = GetCopySourceUri(sourceBlob);
            await destinationBlob.SyncCopyFromUriAsync(
                sourceUri,
                new BlobCopyFromUriOptions
                {
                    Metadata = ToMetadataDictionary(properties),
                    SourceConditions = sourceConditions,
                    DestinationConditions = CreateDestinationCreateConditions(),
                },
                cancellationToken);
        }
        catch (Exception ex)
        {
            if (cancellationToken.IsCancellationRequested) { throw; }
            _logger.LogFallingBackToDownloadedAzureBlobMove(ex, sourceBlob.Name, destinationBlob.Name);
            return false;
        }

        await sourceBlob.DeleteAsync(
            DeleteSnapshotsOption.IncludeSnapshots,
            sourceConditions,
            cancellationToken);

        return true;
    }

    private static async Task<(string ContentHash, ETag ETag)> ReadCurrentHashAndETagAsync
    (
        BlobClient blob,
        CancellationToken cancellationToken
    )
    {
        var download = await blob.DownloadStreamingAsync(cancellationToken: cancellationToken);
        await using (download.Value.Content)
        {
            var contentHash = await ArchiveHash.ComputeAsync(
                download.Value.Content,
                cancellationToken);
            return (contentHash, download.Value.Details.ETag);
        }
    }

    private static async Task MoveByDownloadUploadDeleteAsync
    (
        BlobClient sourceBlob,
        BlobClient destinationBlob,
        BlobProperties properties,
        BlobRequestConditions sourceConditions,
        StorageTransferOptions uploadTransferOptions,
        CancellationToken cancellationToken
    )
    {
        var destinationConditions = CreateDestinationCreateConditions();
        var download = await sourceBlob.DownloadStreamingAsync(
            new BlobDownloadOptions
            {
                Conditions = sourceConditions,
            },
            cancellationToken);

        await using (download.Value.Content)
        {
            await destinationBlob.UploadAsync(
                download.Value.Content,
                new BlobUploadOptions
                {
                    Conditions = destinationConditions,
                    HttpHeaders = ToBlobHttpHeaders(properties),
                    Metadata = ToMetadataDictionary(properties),
                    TransferOptions = uploadTransferOptions,
                },
                cancellationToken);
        }

        await sourceBlob.DeleteAsync(
            DeleteSnapshotsOption.IncludeSnapshots,
            sourceConditions,
            cancellationToken);
    }

    private Uri GetCopySourceUri(BlobClient sourceBlob)
    {
        return sourceBlob.CanGenerateSasUri ?
            sourceBlob.GenerateSasUri(BlobSasPermissions.Read, _timeProvider.GetUtcNow().AddMinutes(10)) :
            sourceBlob.Uri;
    }

    private static BlobRequestConditions CreateDestinationCreateConditions()
    {
        return new()
        {
            IfNoneMatch = ETag.All,
        };
    }

    private static Dictionary<string, string>? ToMetadataDictionary(BlobProperties properties)
    {
        return properties.Metadata.Count == 0 ?
            null :
            new Dictionary<string, string>(properties.Metadata, StringComparer.Ordinal);
    }

    private BlobClient GetBlobClient
    (
        AzureBlobObjectStoreContext context,
        string key
    )
    {
        _logger.LogTrace(nameof(GetBlobClient));

        try
        {
            return context.ContainerClient.GetBlobClient(GetBlobName(context, key));
        }
        catch (Exception ex)
        {
            throw new YabtAzureBlobException(
                $"Azure Blob object path for '{key}' could not be resolved.",
                ex);
        }
    }

    internal AzureBlobObjectStoreContext GetContext()
    {
        _logger.LogTrace(nameof(GetContext));

        lock (_contextLock)
        {
            var options = _options.CurrentValue;
            if (_context is null || !ReferenceEquals(_context.Options, options))
            {
                _context = new
                (
                    options,
                    _containerClientFactory.Create(options),
                    NormalizeObjectPrefix(options.Prefix)
                );
            }

            return _context;
        }
    }

    private static string GetBlobName
    (
        AzureBlobObjectStoreContext context,
        string key
    )
    {
        return CombineBlobNameParts(context.ObjectStorePrefix, key);
    }

    internal static string CombineBlobNameParts(params IEnumerable<string?> parts)
    {
        var normalizedParts = parts
            .Select(NormalizeObjectPrefix)
            .Where(part => !string.IsNullOrEmpty(part));

        return string.Join("/", normalizedParts);
    }

    private static string ToBlobFolderPrefix(string value)
    {
        return string.IsNullOrEmpty(value) || value.EndsWith("/", StringComparison.Ordinal) ?
            value :
            $"{value}/";
    }

    private static string NormalizeObjectKey(string? value)
    {
        var normalized = NormalizeObjectPrefix(value);
        if (string.IsNullOrEmpty(normalized))
        {
            throw new YabtAzureBlobException("Azure Blob object name must not be empty.");
        }

        return normalized;
    }

    private static string NormalizeObjectPrefix(string? value)
    {
        return ArchiveLayout.NormalizeObjectKey(value);
    }

    private static void ValidateExpectedContentHash(string expectedContentHash)
    {
        if (!ArchiveHash.IsValid(expectedContentHash))
        {
            throw new ArgumentException
            (
                "The expected content hash must be a canonical YABT xxHash128 hash.",
                nameof(expectedContentHash)
            );
        }
    }

    private static bool IsMissingOrConditionFailed(Exception exception)
    {
        return exception is RequestFailedException requestException &&
            requestException.Status is 404 or 412;
    }

    internal static string ToObjectStoreKey
    (
        string objectStorePrefix,
        string blobName
    )
    {
        try
        {
            var normalizedBlobName = NormalizeObjectKey(blobName);
            return ArchiveLayout.RemovePrefix(normalizedBlobName, objectStorePrefix);
        }
        catch (Exception exception)
        {
            throw new YabtAzureBlobException
            (
                $"Blob name '{blobName}' under object-store prefix '{objectStorePrefix}' " +
                    "cannot be represented as a canonical archive object key.",
                exception
            );
        }
    }

    private static string GetObjectName(string key)
    {
        var normalizedKey = NormalizeObjectKey(key);
        var separator = normalizedKey.LastIndexOf('/');

        return separator < 0 ? normalizedKey : normalizedKey[(separator + 1)..];
    }

    private static bool IsEmptyFolderMarker(string key)
    {
        return string.Equals(
            GetObjectName(key),
            ArchiveFolderMarkerFileNames.EmptyFolder,
            StringComparison.Ordinal);
    }

    private static string? ToContentHash(byte[]? contentHash)
    {
        // Azure exposes BlobItemProperties.ContentHash as Content-MD5. Keep the provider checksum
        // explicitly tagged so it is never compared as if it were YABT's xxHash128 content hash.
        if (contentHash is null || contentHash.Length == 0)
        {
            return null;
        }

        var encodedHash = Convert.ToBase64String(contentHash)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        return $"md5:{encodedHash}";
    }

    private static BlobHttpHeaders ToBlobHttpHeaders(BlobProperties properties) =>
        new()
        {
            CacheControl = properties.CacheControl,
            ContentDisposition = properties.ContentDisposition,
            ContentEncoding = properties.ContentEncoding,
            ContentHash = properties.ContentHash,
            ContentLanguage = properties.ContentLanguage,
            ContentType = properties.ContentType,
        };
}
