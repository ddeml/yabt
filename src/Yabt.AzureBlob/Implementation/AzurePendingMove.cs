using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Yabt.Core.Models;

namespace Yabt.AzureBlob.Implementation;

/// <summary>One outstanding server copy per archive, serialized by the archive lock.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record AzurePendingMove
(
    int SchemaVersion,
    string Source,
    string Destination,
    string SourceETag,
    long Length,
    Guid Nonce,
    string? CopyId,
    bool CleaningFailedCopy = false
)
{
    public const string Key = ".yabt-tmp/azure-pending-move.json";
    public const string MetadataName = "yabt_move_id";
    private const string ChecksumName = "yabt_move_sha256";
    private const int MaximumBytes = 64 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
    };

    // The destination metadata binds the pre-dispatch intent, including the
    // original source version, even if the start response never arrived.
    public string GetStamp() => Convert.ToHexString
    (
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this with { CopyId = null, CleaningFailedCopy = false }, Options))
    );

    internal static bool IsVersion(string? value) =>
        value is { Length: >= 3 } && value[0] == '"' && value[^1] == '"' &&
        !value.AsSpan(1, value.Length - 2).ContainsAny('"', '\r', '\n');

    public static async Task<(AzurePendingMove Move, ETag Version)?> ReadAsync
    (
        BlobClient marker,
        CancellationToken cancellationToken
    )
    {
        Response<BlobDownloadStreamingResult> response;
        try { response = await marker.DownloadStreamingAsync(cancellationToken: cancellationToken); }
        catch (RequestFailedException ex) when (ex.Status == 404 && ex.ErrorCode == "BlobNotFound")
        {
            return null;
        }
        using (response.Value)
        {
            var stream = response.Value.Content;
            var length = response.Value.Details.ContentLength;
            if (length is <= 0 or > MaximumBytes)
            {
                throw new InvalidDataException("Invalid pending Azure move document length.");
            }
            var bytes = new byte[(int)length];
            await stream.ReadExactlyAsync(bytes, cancellationToken);
            if (!response.Value.Details.Metadata.TryGetValue(ChecksumName, out var checksum) ||
                checksum != Convert.ToHexString(SHA256.HashData(bytes)))
            {
                throw new InvalidDataException("Invalid pending Azure move checksum.");
            }
            var move = JsonSerializer.Deserialize<AzurePendingMove>(bytes, Options);
            if (move is not { SchemaVersion: 1, Length: > AzureHistoryCopy.SynchronousLimit } ||
                move.Nonce == Guid.Empty || string.IsNullOrEmpty(move.Source) ||
                string.IsNullOrEmpty(move.Destination) || !IsVersion(move.SourceETag) ||
                move.CopyId is not null && string.IsNullOrWhiteSpace(move.CopyId) ||
                move.CleaningFailedCopy && move.CopyId is null ||
                move.Source == move.Destination ||
                move.Source != ArchiveLayout.NormalizeObjectKey(move.Source) ||
                move.Destination != ArchiveLayout.NormalizeObjectKey(move.Destination) ||
                !IsVersion(response.Value.Details.ETag.ToString()))
            {
                throw new InvalidDataException("Invalid pending Azure move.");
            }
            return (move, response.Value.Details.ETag);
        }
    }

    public async Task<ETag> SaveAsync(BlobClient marker, ETag? previous, CancellationToken cancellationToken)
    {
        var content = JsonSerializer.SerializeToUtf8Bytes(this, Options);
        if (content.Length > MaximumBytes)
        {
            throw new InvalidDataException("Pending Azure move exceeds the control document limit.");
        }
        var written = await marker.UploadAsync
        (
            new BinaryData(content),
            new BlobUploadOptions
            {
                Conditions = previous.HasValue ?
                    new BlobRequestConditions { IfMatch = previous.Value } :
                    new BlobRequestConditions { IfNoneMatch = ETag.All },
                HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" },
                Metadata = new Dictionary<string, string> { [ChecksumName] = Convert.ToHexString(SHA256.HashData(content)) },
            },
            cancellationToken
        );
        if (!IsVersion(written.Value.ETag.ToString())) { throw new InvalidDataException("Invalid Azure move record ETag."); }
        return written.Value.ETag;
    }
}
