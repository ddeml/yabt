using System.Globalization;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using Microsoft.Extensions.Logging;

namespace Yabt.AzureBlob.Implementation;

internal sealed class AzureHistoryCopy
(
    AzureBlobObjectStoreContext _context,
    AzureBlobContainerClientFactory _clients,
    TimeProvider _clock,
    ILogger _logger
)
{
    internal const long SynchronousLimit = 256L * 1024 * 1024;
    private readonly BlobClient _marker = Client(_context, AzurePendingMove.Key);

    public async Task CheckPendingAsync(Func<string, string, bool>? canResume, CancellationToken cancellationToken)
    {
        _logger.LogTrace(nameof(CheckPendingAsync));
        var saved = await AzurePendingMove.ReadAsync(_marker, cancellationToken);
        if (saved is not { } pending) { return; }
        if (canResume is null)
        {
            throw new InvalidDataException("A previous Azure history move requires backup recovery.");
        }
        if (!canResume(pending.Move.Source, pending.Move.Destination))
        {
            throw new InvalidDataException("Pending Azure move is outside the expected live and history layout.");
        }
        await ContinueAsync(pending.Move, pending.Version, cancellationToken, recovering: true);
    }

    public async Task MoveAsync
    (
        string sourceKey, string destinationKey, CancellationToken cancellationToken, string? expectedVersion = null
    )
    {
        _logger.LogTrace(nameof(MoveAsync));
        var source = Client(_context, sourceKey);
        var destination = Client(_context, destinationKey);
        var properties = await ReadSourceAsync(source, cancellationToken);
        if (expectedVersion is not null && AzureBlobObjectStore.CanonicalVersion(properties.ETag) != expectedVersion)
        {
            throw new InvalidDataException("The Azure history source changed since its listing.");
        }
        if (properties.ContentLength <= SynchronousLimit)
        {
            var copyOptions = CopyOptions(properties, properties.Metadata);
            var uri = source.Uri;
            if (source.CanGenerateSasUri)
            {
                uri = source.GenerateSasUri(BlobSasPermissions.Read, _clock.GetUtcNow().AddMinutes(10));
            }
            else if (string.IsNullOrWhiteSpace(_context.Options.ConnectionString))
            {
                copyOptions.SourceAuthentication = await _clients.GetSourceAuthorizationAsync(cancellationToken);
            }
            var result = await destination.SyncCopyFromUriAsync(uri, copyOptions, cancellationToken);
            if (result.Value.CopyStatus != CopyStatus.Success || string.IsNullOrEmpty(result.Value.CopyId))
            {
                throw new InvalidDataException("Azure did not confirm the synchronous history copy.");
            }
            await DeleteSourceAsync(source, properties.ETag, destination, result.Value.ETag, cancellationToken);
            return;
        }

        var saved = await AzurePendingMove.ReadAsync(_marker, cancellationToken);
        if (saved is { } pending)
        {
            if (pending.Move.Source != sourceKey || pending.Move.Destination != destinationKey ||
                pending.Move.SourceETag != properties.ETag.ToString() || pending.Move.Length != properties.ContentLength)
            {
                throw new InvalidDataException("Another Azure move is unresolved. The source was retained.");
            }
            await ContinueAsync(pending.Move, pending.Version, cancellationToken);
            return;
        }

        var move = new AzurePendingMove
        (
            1, sourceKey, destinationKey, properties.ETag.ToString(), properties.ContentLength, Guid.NewGuid(), null
        );
        var options = StartOptions(move, properties);
        var version = await move.SaveAsync(_marker, null, cancellationToken);
        await StartAsync(move, version, options, cancellationToken);
    }

    private async Task StartAsync
    (
        AzurePendingMove move,
        ETag version,
        BlobCopyFromUriOptions options,
        CancellationToken cancellationToken
    )
    {
        _logger.LogTrace(nameof(StartAsync));
        var destination = Client(_context, move.Destination);
        var copy = await destination.StartCopyFromUriAsync
        (
            UnsignedUri(Client(_context, move.Source)), options, cancellationToken
        );
        if (string.IsNullOrWhiteSpace(copy.Id)) { throw new InvalidDataException("Missing Azure copy ID."); }
        move = move with { CopyId = copy.Id };
        version = await move.SaveAsync(_marker, version, cancellationToken);
        await ContinueAsync(move, version, cancellationToken);
    }

    private async Task ContinueAsync
    (
        AzurePendingMove move,
        ETag version,
        CancellationToken cancellationToken,
        bool recovering = false
    )
    {
        _logger.LogTrace(nameof(ContinueAsync));
        var source = Client(_context, move.Source);
        var destination = Client(_context, move.Destination);
        var expectedSource = new ETag(move.SourceETag);
        var start = _clock.GetTimestamp();
        var delay = TimeSpan.FromSeconds(1);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BlobProperties target;
            try
            {
                var response = await destination.GetPropertiesAsync(cancellationToken: cancellationToken);
                // The SDK's default enum value is Pending even if Azure omitted
                // the status header. Missing evidence is a protocol failure.
                if (!response.GetRawResponse().Headers.Contains("x-ms-copy-status"))
                {
                    throw new InvalidDataException("Missing Azure history copy status.");
                }
                target = RequireLength(response);
            }
            catch (RequestFailedException ex) when (recovering && IsMissing(ex) &&
                (move.CopyId is null || move.CleaningFailedCopy))
            {
                var original = await ReadSourceAsync(source, cancellationToken);
                if (move.CleaningFailedCopy || original.ETag != expectedSource)
                {
                    // A late start cannot pass its original source condition.
                    await RetireAsync(version, cancellationToken);
                    return;
                }
                // A missing destination alone cannot exclude a late dispatch.
                // Fence the original request by using the same reserved key,
                // create-only condition, nonce and exact original version.
                await StartAsync(move, version, StartOptions(move, original), cancellationToken);
                return;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!AzurePendingMove.IsVersion(target.ETag.ToString()) || string.IsNullOrWhiteSpace(target.CopyId) ||
                move.CopyId is not null && target.CopyId != move.CopyId ||
                target.CopySource != UnsignedUri(source) ||
                !target.Metadata.TryGetValue(AzurePendingMove.MetadataName, out var stamp) || stamp != move.GetStamp())
            {
                throw new InvalidDataException("Azure history copy ownership or source could not be established.");
            }
            if (move.CopyId is null)
            {
                move = move with { CopyId = target.CopyId };
                version = await move.SaveAsync(_marker, version, cancellationToken);
            }
            if (target.CopyStatus == CopyStatus.Pending)
            {
                if (_clock.GetElapsedTime(start) >= TimeSpan.FromMinutes(30))
                {
                    throw new TimeoutException("Azure history copy still pending. Resume this backup to recheck it.");
                }
                await Task.Delay(delay, _clock, cancellationToken);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 15));
                continue;
            }
            if (recovering && target.ContentLength == 0 &&
                target.CopyStatus is CopyStatus.Failed or CopyStatus.Aborted)
            {
                // An attributable empty failed copy has no history bytes.
                // Only discard it while the original is still intact.
                var original = await ReadSourceAsync(source, cancellationToken);
                if (original.ETag != expectedSource || original.ContentLength != move.Length)
                {
                    throw new InvalidDataException("Live Azure version changed before failed copy cleanup.");
                }
                version = await (move with { CleaningFailedCopy = true }).SaveAsync(_marker, version, cancellationToken);
                await destination.DeleteAsync
                (
                    DeleteSnapshotsOption.None, new BlobRequestConditions { IfMatch = target.ETag }, cancellationToken
                );
                await RetireAsync(version, cancellationToken);
                return;
            }
            if (move.CleaningFailedCopy || target.CopyStatus != CopyStatus.Success || target.ContentLength != move.Length)
            {
                throw new InvalidDataException("The Azure history copy is incomplete. Source deletion refused.");
            }

            // Confirm the operation record still belongs to this copy.
            await _marker.GetPropertiesAsync(new BlobRequestConditions { IfMatch = version }, cancellationToken);
            if (!recovering || await IsOriginalAsync(source, expectedSource, cancellationToken))
            {
                await DeleteSourceAsync(source, expectedSource, destination, target.ETag, cancellationToken);
            }
            // A previous delete may already have succeeded. Leave any new
            // occupant for the locked backup's ordinary live reconciliation.
            await RetireAsync(version, cancellationToken);
            return;
        }
    }

    private static BlobProperties RequireLength(Response<BlobProperties> response)
    {
        if (!response.GetRawResponse().Headers.TryGetValue("Content-Length", out var value) ||
            !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var length) ||
            length != response.Value.ContentLength)
        {
            throw new InvalidDataException("Missing or invalid Azure blob length.");
        }
        return response.Value;
    }

    private static async Task<BlobProperties> ReadSourceAsync(BlobClient source, CancellationToken cancellationToken)
    {
        var response = await source.GetPropertiesAsync(cancellationToken: cancellationToken);
        var properties = RequireLength(response);
        if (!AzurePendingMove.IsVersion(properties.ETag.ToString()) ||
            (properties.CopyId is not null || response.GetRawResponse().Headers.Contains("x-ms-copy-status")) &&
            (string.IsNullOrWhiteSpace(properties.CopyId) || properties.CopyStatus != CopyStatus.Success))
        {
            throw new InvalidDataException("The Azure source has no stable version to move.");
        }
        return properties;
    }

    private Task<Response> RetireAsync(ETag version, CancellationToken cancellationToken) =>
        _marker.DeleteAsync(DeleteSnapshotsOption.None, new BlobRequestConditions { IfMatch = version }, cancellationToken);

    private static async Task<bool> IsOriginalAsync(BlobClient source, ETag original, CancellationToken cancellationToken)
    {
        try
        {
            var current = await ReadSourceAsync(source, cancellationToken);
            return current.ETag == original;
        }
        catch (RequestFailedException ex) when (IsMissing(ex)) { return false; }
    }

    private async Task DeleteSourceAsync
    (
        BlobClient source,
        ETag original,
        BlobClient destination,
        ETag copied,
        CancellationToken cancellationToken
    )
    {
        _logger.LogTrace(nameof(DeleteSourceAsync));
        if (!AzurePendingMove.IsVersion(copied.ToString())) { throw new InvalidDataException("Invalid history copy ETag."); }
        // Keep the destination version intact while conditionally removing the
        // original. Bound the delete (including SDK retries) inside the lease.
        var lease = destination.GetBlobLeaseClient();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40), _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        await lease.AcquireAsync(TimeSpan.FromSeconds(60), new RequestConditions { IfMatch = copied }, linked.Token);
        var releaseLease = false;
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            await source.DeleteAsync
            (
                DeleteSnapshotsOption.None, new BlobRequestConditions { IfMatch = original }, linked.Token
            );
            releaseLease = true;
        }
        catch (RequestFailedException ex) when (ex.Status == 412 || IsMissing(ex))
        {
            releaseLease = true;
            throw;
        }
        finally
        {
            // Cancellation and transport failures leave service execution
            // uncertain. Keep the remaining lease in that case.
            if (releaseLease) { await ReleaseAsync(lease); }
        }
    }

    private async Task ReleaseAsync(BlobLeaseClient lease)
    {
        _logger.LogTrace(nameof(ReleaseAsync));
        try
        {
            using var release = new CancellationTokenSource(TimeSpan.FromSeconds(5), _clock);
            await lease.ReleaseAsync(cancellationToken: release.Token);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "History lease release failed. The finite lease will expire.");
        }
    }

    private static BlobCopyFromUriOptions StartOptions(AzurePendingMove move, BlobProperties properties)
    {
        var metadata = new Dictionary<string, string>(properties.Metadata, StringComparer.OrdinalIgnoreCase);
        if (properties.ETag.ToString() != move.SourceETag || properties.ContentLength != move.Length ||
            !metadata.TryAdd(AzurePendingMove.MetadataName, move.GetStamp()))
        {
            throw new InvalidDataException("Azure source version changed or reserved move metadata is present.");
        }
        return CopyOptions(properties, metadata);
    }

    private static BlobCopyFromUriOptions CopyOptions(BlobProperties properties, IDictionary<string, string> metadata) =>
        new()
        {
            Metadata = metadata,
            SourceConditions = new BlobRequestConditions { IfMatch = properties.ETag },
            DestinationConditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
        };

    private static BlobClient Client(AzureBlobObjectStoreContext context, string key) =>
        context.ContainerClient.GetBlobClient(AzureBlobObjectStore.CombineBlobNameParts(context.ObjectStorePrefix, key));

    private static Uri UnsignedUri(BlobClient blob) => new(blob.Uri.GetLeftPart(UriPartial.Path));

    // HEAD responses have no error document. The SDK may expose the code
    // only in the raw response headers.
    private static bool IsMissing(RequestFailedException ex) =>
        ex.Status == 404 && (ex.ErrorCode == "BlobNotFound" ||
            ex.ErrorCode is null && ex.GetRawResponse()?.Headers.TryGetValue("x-ms-error-code", out var code) == true &&
            code == "BlobNotFound");
}
