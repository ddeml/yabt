using System.Net.Http.Headers;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;

namespace Yabt.AzureBlob.Implementation;

internal sealed class AzureComparisonDownloadPolicy
(
    AzureComparisonDownloadLedger _ledger,
    long _expectedLength,
    ETag _version
) : HttpPipelineSynchronousPolicy
{
    public override void OnSendingRequest(HttpMessage message)
    {
        message.CancellationToken.ThrowIfCancellationRequested();
        var request = message.Request;
        if (request.Method != RequestMethod.Get || _expectedLength <= 0 ||
            !request.Headers.TryGetValue("If-Match", out var version) ||
            version != _version.ToString() || version != AzureBlobObjectStore.CanonicalVersion(_version) ||
            !HasBoundedRange(request))
        {
            throw new YabtAzureBlobException("Refusing an unbounded or unversioned Azure comparison download.");
        }

        // Reserve conservatively even if the SDK restarts at a later offset.
        _ledger.Reserve(_expectedLength);
    }

    private bool HasBoundedRange(Request request)
    {
        var hasAzureRange = request.Headers.TryGetValue("x-ms-range", out var azureRange);
        var hasRange = request.Headers.TryGetValue("Range", out var range);
        return hasAzureRange != hasRange &&
            RangeHeaderValue.TryParse(azureRange ?? range, out var parsed) &&
            parsed.Unit == "bytes" && parsed.Ranges.Count == 1 &&
            parsed.Ranges.First() is { From: >= 0, To: { } end } && end == _expectedLength - 1;
    }
}
