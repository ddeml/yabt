using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Yabt.AzureBlob.Implementation;
using Yabt.Tests;

namespace Yabt.AzureBlob.Tests;

/// <summary>
/// Controlled HTTP responses exercise the actual Azure SDK transport and provider code.
/// Only the small subset used by these contracts is modeled; service integration is separate.
/// </summary>
internal sealed class AzureBlobProtocolFixture : IAsyncDisposable
{
    private readonly Dictionary<string, BlobState> _blobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, byte[]>> _blocks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _leases = new(StringComparer.Ordinal);
    private long _version;

    public AzureBlobProtocolFixture(long? comparisonLimit = null)
    {
        Server = new ScriptedHttpServer(Handle);
        var serviceEndpoint = new Uri(Server.Endpoint, "testaccount");
        var options = new AzureBlobObjectStoreOptions
        {
            ConnectionString = "DefaultEndpointsProtocol=http;AccountName=testaccount;" +
                $"AccountKey={Convert.ToBase64String(new byte[32])};BlobEndpoint={serviceEndpoint}",
            ContainerName = "archive",
            Prefix = "scope",
            ComparisonDownloadLimitBytes = comparisonLimit,
            ComparisonDownloadJobId = comparisonLimit is null ? null : Guid.NewGuid(),
            ComparisonDownloadLedger = comparisonLimit is null ? null : Path.Combine(ProgressDirectory.FullName, "ledger"),
            Retry = new AzureBlobRetryOptions { MaximumRetries = 0 },
        };
        Store = new
        (
            new TestOptionsMonitor<AzureBlobObjectStoreOptions>(options),
            new AzureBlobContainerClientFactory(new TestTokenCredential()),
            NullLogger<AzureBlobObjectStore>.Instance,
            TimeProvider.System,
            AzureTestServices.TemporaryContent,
            new ConfigurationBuilder().AddInMemoryCollection
            (
                new Dictionary<string, string?> { ["Sync:ProgressDirectory"] = ProgressDirectory.FullName }
            ).Build()
        );
        if (comparisonLimit.HasValue)
        {
            Ledger = new(options, Store.OperationIdentity);
            File.WriteAllBytes(options.ComparisonDownloadLedger!, Ledger.Format(0, 0));
        }
    }

    public ScriptedHttpServer Server { get; }
    public AzureBlobObjectStore Store { get; }
    internal AzureComparisonDownloadLedger? Ledger { get; }
    internal bool BareListVersions { get; init; }
    internal string[] Keys => _blobs.Keys.Select(name => name["scope/".Length..]).ToArray();
    internal DirectoryInfo ProgressDirectory { get; } = Directory.CreateTempSubdirectory();
    public int UncommittedBlockLimit { get; init; } = 100_000;
    public Func<HttpTestRequest, HttpTestResponse?>? Intercept { get; set; }
    public Action<Dictionary<string, string>>? OnCopyProperties { get; set; }
    public bool IsLeased(string key) => _leases.ContainsKey($"scope/{key}");

    public int UncommittedBlockCount(string key) => _blocks.GetValueOrDefault($"scope/{key}")?.Count ?? 0;

    public void SetContent(string key, string value, long? virtualLength = null, string? origin = null)
    {
        var name = $"scope/{key}";
        var metadata = origin is null ? null : new Dictionary<string, string> { ["x-ms-meta-origin"] = origin };
        _blobs[name] = new(Encoding.UTF8.GetBytes(value), $"\"version-{++_version}\"", virtualLength, metadata);
        _blocks.Remove(name);
    }

    public string? GetContent(string key) => _blobs.TryGetValue($"scope/{key}", out var blob) ?
        Encoding.UTF8.GetString(blob.Bytes) : null;

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        ProgressDirectory.Delete(recursive: true);
    }

    public static HttpTestResponse Error(int statusCode, string code) => new
    (
        statusCode,
        Encoding.UTF8.GetBytes(new XElement("Error", new XElement("Code", code), new XElement("Message", code)).ToString()),
        new Dictionary<string, string> { ["x-ms-error-code"] = code, ["Content-Type"] = "application/xml" }
    );

    private HttpTestResponse Handle(HttpTestRequest request)
    {
        if (Intercept?.Invoke(request) is { } intercepted) { return intercepted; }
        var uri = new Uri(Server.Endpoint, request.Target);
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(parts => Uri.UnescapeDataString(parts[0]), parts => parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : "");
        if (query.TryGetValue("comp", out var component) && component == "list")
        {
            return List(query);
        }
        if (query.TryGetValue("restype", out var resourceType) && resourceType == "container")
        {
            return new(request.Method == "PUT" ? 201 : 200, Headers: StandardHeaders());
        }

        if (!uri.AbsolutePath.StartsWith("/testaccount/archive/", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Unexpected Azure fixture request: {request.Method} {request.Target} -> {uri}");
        }
        var name = Uri.UnescapeDataString(uri.AbsolutePath)["/testaccount/archive/".Length..];
        _blocks.TryGetValue(name, out var pending);
        if (request.Method == "PUT" && component == "block")
        {
            var id = query["blockid"];
            pending ??= _blocks[name] = new(StringComparer.Ordinal);
            if (pending.Count >= UncommittedBlockLimit && !pending.ContainsKey(id))
            {
                return Error(409, "BlockCountExceedsLimit");
            }
            pending[id] = request.Body;
            return new(201, Headers: StandardHeaders());
        }
        _blobs.TryGetValue(name, out var existing);
        if (request.Headers.TryGetValue("If-Match", out var ifMatch) && ifMatch != existing?.ETag ||
            request.Headers.TryGetValue("If-None-Match", out var ifNoneMatch) && ifNoneMatch == "*" && existing is not null)
        {
            return Error(412, "ConditionNotMet");
        }

        if (request.Method == "PUT" && component == "lease")
        {
            if (existing is null) { return Error(404, "BlobNotFound"); }
            return Lease(request, name, existing);
        }
        if (_leases.TryGetValue(name, out var lease) && (request.Method is "DELETE" or "PUT") &&
            request.Headers.GetValueOrDefault("x-ms-lease-id") != lease)
        {
            return Error(412, "LeaseIdMismatchWithBlobOperation");
        }
        if (request.Method == "GET" && component == "blocklist")
        {
            if (existing is null && pending is null) { return Error(404, "BlobNotFound"); }
            if (query.GetValueOrDefault("blocklisttype") != "uncommitted") { return Error(400, "InvalidQueryParameterValue"); }
            var document = new XElement("BlockList", new XElement("UncommittedBlocks",
                pending?.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair =>
                    new XElement("Block", new XElement("Name", pair.Key), new XElement("Size", pair.Value.Length)))));
            var headers = StandardHeaders();
            headers["Content-Type"] = "application/xml";
            return new(200, Encoding.UTF8.GetBytes(document.ToString()), headers);
        }
        if (request.Method is "GET" or "HEAD")
        {
            if (existing is null && request.Method == "HEAD")
            {
                return new(404, Headers: new Dictionary<string, string> { ["x-ms-error-code"] = "BlobNotFound" });
            }
            if (existing is null) { return Error(404, "BlobNotFound"); }
            // A sentinel models a huge payload. Never synthesize its body or serve a truncated GET.
            if (request.Method == "GET" && existing.VirtualLength.HasValue) { return Error(500, "UnexpectedPayloadRead"); }
            var headers = BlobHeaders(existing);
            if (existing.CopyId is not null && request.Method == "HEAD") { OnCopyProperties?.Invoke(headers); }
            return new(200, existing.Bytes, headers, OmitContentLength: !headers.ContainsKey("Content-Length"));
        }
        if (request.Method == "DELETE")
        {
            if (existing is null) { return Error(404, "BlobNotFound"); }
            _blobs.Remove(name);
            return new(202);
        }
        if (request.Method == "PUT")
        {
            var bytes = request.Body;
            if (component == "blocklist")
            {
                using var blockDocument = new MemoryStream(request.Body);
                var blocks = XElement.Load(blockDocument);
                using var content = new MemoryStream();
                foreach (var block in blocks.Elements())
                {
                    if (pending is null || !pending.TryGetValue(block.Value, out var staged))
                    {
                        return Error(400, "InvalidBlockList");
                    }
                    content.Write(staged);
                }
                bytes = content.ToArray();
            }
            long? virtualLength = null;
            var synchronous = string.Equals(request.Headers.GetValueOrDefault("x-ms-requires-sync"),
                "true", StringComparison.OrdinalIgnoreCase);
            if (request.Headers.TryGetValue("x-ms-copy-source", out var copySource))
            {
                var sourceName = Uri.UnescapeDataString(new Uri(copySource).AbsolutePath)["/testaccount/archive/".Length..];
                if (!_blobs.TryGetValue(sourceName, out var source)) { return Error(404, "BlobNotFound"); }
                if (request.Headers.TryGetValue("x-ms-source-if-match", out var sourceMatch) && sourceMatch != source.ETag)
                {
                    return Error(412, "ConditionNotMet");
                }
                if (synchronous && source.VirtualLength > 256L * 1024 * 1024)
                {
                    return Error(409, "CopyBlobSourceSizeTooLarge");
                }
                bytes = source.Bytes;
                virtualLength = source.VirtualLength;
            }

            var metadata = request.Headers
                .Where(header => header.Key.StartsWith("x-ms-meta-", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(header => header.Key, header => header.Value, StringComparer.OrdinalIgnoreCase);
            var blob = new BlobState(bytes, $"\"version-{++_version}\"", virtualLength, metadata, copySource,
                copySource is null ? null : Guid.NewGuid().ToString());
            _blobs[name] = blob;
            _blocks.Remove(name);
            var headers = BlobHeaders(blob);
            headers["Content-Length"] = "0";
            if (copySource is not null && !synchronous)
            {
                headers["x-ms-copy-status"] = "pending";
            }
            return new(copySource is null ? 201 : 202, Headers: headers);
        }

        return Error(400, "UnsupportedFixtureRequest");
    }

    private HttpTestResponse Lease(HttpTestRequest request, string name, BlobState blob)
    {
        var headers = StandardHeaders();
        headers["ETag"] = blob.ETag;
        switch (request.Headers["x-ms-lease-action"])
        {
            case "acquire":
                var id = request.Headers.GetValueOrDefault("x-ms-proposed-lease-id") ?? Guid.NewGuid().ToString();
                if (!_leases.TryAdd(name, id)) { return Error(409, "LeaseAlreadyPresent"); }
                headers["x-ms-lease-id"] = id;
                return new(201, Headers: headers);
            case "release":
                if (!_leases.TryGetValue(name, out var current) || current != request.Headers["x-ms-lease-id"])
                {
                    return Error(409, "LeaseIdMismatchWithLeaseOperation");
                }
                _leases.Remove(name);
                return new(200, Headers: headers);
            default:
                return Error(400, "InvalidHeaderValue");
        }
    }

    private HttpTestResponse List(IReadOnlyDictionary<string, string> query)
    {
        var prefix = query.GetValueOrDefault("prefix") ?? "";
        var delimiter = query.GetValueOrDefault("delimiter");
        var nodes = new SortedDictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var (name, blob) in _blobs)
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) { continue; }
            var remainder = name[prefix.Length..];
            if (delimiter is not null && remainder.IndexOf(delimiter, StringComparison.Ordinal) is var separator && separator >= 0)
            {
                var folder = name[..(prefix.Length + separator + delimiter.Length)];
                nodes[folder] = new XElement("BlobPrefix", new XElement("Name", folder));
                continue;
            }

            nodes[name] = new XElement
            (
                "Blob",
                new XElement("Name", name),
                new XElement
                (
                    "Properties",
                    new XElement("Last-Modified", "Mon, 01 Jan 2024 00:00:00 GMT"),
                    new XElement("Etag", BareListVersions ? blob.ETag.Trim('"') : blob.ETag),
                    new XElement("Content-Length", blob.VirtualLength ?? blob.Bytes.Length),
                    new XElement("Content-Type", "application/octet-stream"),
                    new XElement("BlobType", "BlockBlob")
                )
            );
        }

        // Deliberately tiny pages exercise continuation through the real SDK's pageable API.
        var offset = int.TryParse(query.GetValueOrDefault("marker"), out var parsed) ? parsed : 0;
        var next = offset + 2 < nodes.Count ? (offset + 2).ToString(CultureInfo.InvariantCulture) : "";
        var document = new XElement
        (
            "EnumerationResults",
            new XAttribute("ServiceEndpoint", Server.Endpoint),
            new XAttribute("ContainerName", "archive"),
            new XElement("Prefix", prefix),
            new XElement("Delimiter", delimiter),
            new XElement("Marker", offset == 0 ? "" : offset.ToString(CultureInfo.InvariantCulture)),
            new XElement("MaxResults", 2),
            new XElement("Blobs", nodes.Values.Skip(offset).Take(2)),
            new XElement("NextMarker", next)
        );
        return new
        (
            200,
            Encoding.UTF8.GetBytes(document.ToString()),
            new Dictionary<string, string> { ["Content-Type"] = "application/xml" }
        );
    }

    private static Dictionary<string, string> StandardHeaders() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["ETag"] = "\"container\"",
        ["Last-Modified"] = "Mon, 01 Jan 2024 00:00:00 GMT",
        ["x-ms-request-id"] = "fixture",
        ["x-ms-version"] = "2025-11-05",
    };

    private static Dictionary<string, string> BlobHeaders(BlobState blob)
    {
        var headers = StandardHeaders();
        headers["ETag"] = blob.ETag;
        headers["Content-Length"] = (blob.VirtualLength ?? blob.Bytes.Length).ToString(CultureInfo.InvariantCulture);
        headers["x-ms-blob-type"] = "BlockBlob";
        if (blob.CopyId is not null)
        {
            headers["x-ms-copy-id"] = blob.CopyId;
            headers["x-ms-copy-status"] = "success";
            headers["x-ms-copy-source"] = blob.CopySource!;
        }
        if (blob.Metadata is not null)
        {
            foreach (var header in blob.Metadata) { headers[header.Key] = header.Value; }
        }
        return headers;
    }

    private sealed record BlobState
    (
        byte[] Bytes,
        string ETag,
        long? VirtualLength = null,
        IReadOnlyDictionary<string, string>? Metadata = null,
        string? CopySource = null,
        string? CopyId = null
    );
}
