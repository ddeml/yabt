using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Yabt.Common;

namespace Yabt.AzureBlob.Implementation;

internal sealed class AzureBlobContainerClientFactory(TokenCredential credential)
{
    private readonly TokenCredential _credential = Check.NotNull(credential);

    internal async Task<Azure.HttpAuthorization> GetSourceAuthorizationAsync
    (
        CancellationToken cancellationToken
    )
    {
        var token = await _credential.GetTokenAsync
        (
            new TokenRequestContext(["https://storage.azure.com/.default"]), cancellationToken
        );
        return new("Bearer", token.Token);
    }

    public BlobContainerClient Create(AzureBlobObjectStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        AzureComparisonDownloadLedger.ValidateSettings(options);
        return Create(options, options.CreateClientOptions());
    }

    internal BlobClient CreateComparisonClient
    (
        AzureBlobObjectStoreContext context,
        string blobName,
        string operationIdentity,
        long expectedLength,
        ETag version
    )
    {
        var options = context.Options;
        if (!options.HasComparisonDownloadBudget)
        {
            return context.ContainerClient.GetBlobClient(blobName);
        }

        // Keep the reservation policy on this read's entire SDK pipeline.
        // The returned stream can issue new requests long after the first
        // response, including from a different execution context.
        var ledger = new AzureComparisonDownloadLedger(options, operationIdentity);
        var clientOptions = options.CreateClientOptions();
        clientOptions.Transport = HttpClientTransport.Shared;
        clientOptions.AddPolicy
        (
            new AzureComparisonDownloadPolicy(ledger, expectedLength, version),
            HttpPipelinePosition.PerRetry
        );
        return Create(options, clientOptions).GetBlobClient(blobName);
    }

    private BlobContainerClient Create(AzureBlobObjectStoreOptions options, BlobClientOptions clientOptions)
    {
        var containerName = options.GetEffectiveContainerName();
        if (string.IsNullOrWhiteSpace(containerName))
        {
            throw new YabtAzureBlobException("Azure Blob object store requires a container name.");
        }

        var serviceUri = options.ServiceUri;
        if (serviceUri is not null)
        {
            ValidateServiceUri(serviceUri);
        }

        if (!string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            return new BlobContainerClient(
                options.ConnectionString,
                containerName,
                clientOptions);
        }

        if (serviceUri is null)
        {
            throw new YabtAzureBlobException
            (
                "Azure Blob object store requires a service URI when a connection string is not configured. " +
                "A token credential supplies authentication but cannot determine the storage endpoint."
            );
        }

        return new BlobServiceClient(
            serviceUri,
            _credential,
            clientOptions).GetBlobContainerClient(containerName);
    }

    private static void ValidateServiceUri(Uri serviceUri)
    {
        if (!serviceUri.IsAbsoluteUri)
        {
            throw new YabtAzureBlobException("Azure Blob object store requires an absolute service URI.");
        }

        if (!string.Equals(serviceUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new YabtAzureBlobException("Azure Blob object store service URI must use HTTPS.");
        }

        if (!string.IsNullOrEmpty(serviceUri.UserInfo) ||
            !string.IsNullOrEmpty(serviceUri.Query) ||
            !string.IsNullOrEmpty(serviceUri.Fragment))
        {
            throw new YabtAzureBlobException
            (
                "Azure Blob object store service URI must not contain user information, a query, or a fragment. " +
                "Provide credentials through runtime configuration instead of a SAS-bearing URI."
            );
        }
    }
}
