using System.Globalization;
using System.IO.Hashing;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using Yabt.Core.Models;

namespace Yabt.RegionalValidation.Implementation;

// Deliberately only List Blobs and conditional Get Blob. No redirects, SDK
// retry pipeline, stream retry, decompression or service mutation operations.
internal sealed class RegionalBlobReader
{
    private readonly ValidationPlan _plan;
    private readonly RegionalPermit _permit;
    private readonly TimeProvider _clock;
    private readonly HttpClient _client;
    private readonly string _sas;
    private readonly byte[] _buffer = new byte[128 * 1024];
    internal long Reads { get; private set; }
    internal long Lists { get; private set; }
    internal long Bytes { get; private set; }

    internal RegionalBlobReader
    (
        ValidationPlan plan,
        RegionalPermit permit,
        TimeProvider clock,
        HttpClient client,
        string sas
    )
    {
        _plan = plan;
        _permit = permit;
        _clock = clock;
        _client = client;
        _sas = sas.Trim().TrimStart('?');
        var fields = _sas.Split('&').Select(pair => pair.Split('=', 2))
            .ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1]), StringComparer.OrdinalIgnoreCase);
        if (_sas.Any(char.IsWhiteSpace) || _sas.IndexOfAny(['#', '?']) >= 0 ||
            fields.GetValueOrDefault("sp") != "rl" || fields.GetValueOrDefault("sr") != "c" ||
            fields.GetValueOrDefault("spr") != "https" || string.IsNullOrEmpty(fields.GetValueOrDefault("sig")) ||
            fields.Keys.Any(field => field is not ("sp" or "st" or "se" or "spr" or "sv" or "sr" or
                "sig" or "sip" or "skoid" or "sktid" or "skt" or "ske" or "sks" or "skv" or "scid")) ||
            !DateTimeOffset.TryParse(fields.GetValueOrDefault("se"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var expiry) ||
            expiry <= clock.GetUtcNow() || expiry > permit.StopUtc)
        {
            throw new InvalidDataException("A short-lived HTTPS read/list container SAS is required.");
        }
    }

    internal static string Version(string etag)
    {
        var bare = etag.Length >= 2 && etag[0] == '"' && etag[^1] == '"' ? etag[1..^1] : etag;
        if (bare.Length is < 1 or > 128 || bare.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
        {
            throw new InvalidDataException("Invalid Azure version.");
        }

        return $"\"{bare}\"";
    }

    internal void CheckTime(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _clock.GetUtcNow();
        if (now < _permit.StartUtc || now >= _permit.StopUtc)
        {
            throw new TimeoutException("The regional authorization window is closed.");
        }
    }

    internal async IAsyncEnumerable<RegionalBlob> ListAsync
    (
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        var prefix = _plan.Prefix + "/";
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        var marker = "";
        var rootSeen = false;
        var expiredLockSeen = false;
        do
        {
            CheckTime(cancellationToken);
            if (++Lists > _permit.Reserve.Lists)
            {
                throw new InvalidOperationException("List allowance exhausted.");
            }

            var url = _plan.Endpoint + "?restype=container&comp=list&include=copy&maxresults=5000&prefix=" +
                Uri.EscapeDataString(prefix) + "&marker=" + Uri.EscapeDataString(marker) + "&" + _sas;
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await SendAsync(request, cancellationToken);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var xml = XmlReader.Create(stream, new XmlReaderSettings
            {
                Async = true,
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 32L << 20,
            });
            var page = (await XDocument.LoadAsync(xml, LoadOptions.None, cancellationToken)).Root;
            if (page?.Name != "EnumerationResults" || (string?)page.Attribute("ContainerName") != _plan.Container ||
                (string?)page.Element("Prefix") != prefix || ((string?)page.Element("Marker") ?? "") != marker ||
                page.Elements("Blobs").Single() is not { } entries)
            {
                throw new InvalidDataException("Invalid list page or continuation.");
            }

            foreach (var item in entries.Elements())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.Name != "Blob") { throw new InvalidDataException("Unexpected list entry."); }
                var name = item.Elements("Name").Single();
                var path = (bool?)name.Attribute("Encoded") == true ? Uri.UnescapeDataString(name.Value) : name.Value;
                if (!path.StartsWith(prefix, StringComparison.Ordinal) || path.Length == prefix.Length)
                {
                    throw new InvalidDataException("List escaped the approved scope.");
                }

                var key = path[prefix.Length..];
                var properties = item.Elements("Properties").Single();
                if (key == ".yabt-root.json")
                {
                    if (rootSeen || Version(properties.Elements("Etag").Single().Value) != _plan.RootVersion)
                    {
                        throw new InvalidDataException("Archive descriptor changed.");
                    }

                    rootSeen = true;
                }

                if (key == ".yabt-tmp/archive-mutation-lock.json")
                {
                    if (expiredLockSeen || Version(properties.Elements("Etag").Single().Value) != _plan.ExpiredLockVersion)
                    {
                        throw new InvalidDataException("Unexpected archive lock.");
                    }

                    expiredLockSeen = true;
                }

                if (key == ".yabt-tmp/azure-pending-move.json")
                {
                    throw new InvalidDataException("Writer or outstanding history move detected.");
                }

                if (!_plan.IsLive(key)) { continue; }
                var length = (long)properties.Elements("Content-Length").Single();
                if (length < 0 || (string?)properties.Element("AccessTier") != "Hot" ||
                    (string?)properties.Element("BlobType") != "BlockBlob" ||
                    (string?)properties.Element("CopyStatus") is not (null or "success"))
                {
                    throw new InvalidDataException("Unexpected tier, blob type or copy state.");
                }

                yield return new(key, Version(properties.Elements("Etag").Single().Value), length);
            }

            marker = page.Elements("NextMarker").Single().Value;
            if (marker.Length > 8192 || !tokens.Add(marker)) { throw new InvalidDataException("Invalid continuation."); }
        }
        while (marker.Length != 0);

        if (rootSeen != (_plan.RootVersion != null) || expiredLockSeen != (_plan.ExpiredLockVersion != null))
        {
            throw new InvalidDataException("Archive descriptor or lock presence changed.");
        }
    }

    internal async Task<RegionalDigest> HashAsync(RegionalBlob blob, CancellationToken cancellationToken)
    {
        CheckTime(cancellationToken);
        if (!_plan.IsLive(blob.Key) || Reads >= _permit.Reserve.Reads || blob.Length < 0 ||
            blob.Length > _permit.Reserve.Bytes - Bytes)
        {
            throw new InvalidOperationException("Out-of-scope blob or read allowance exhausted.");
        }

        var name = string.Join('/', (_plan.Prefix + "/" + blob.Key).Split('/').Select(Uri.EscapeDataString));
        using var request = new HttpRequestMessage(HttpMethod.Get, _plan.Endpoint + "/" + name + "?" + _sas);
        request.Headers.IfMatch.ParseAdd(Version(blob.Version));
        Bytes += blob.Length;
        Reads++;
        using var response = await SendAsync(request, cancellationToken);
        if (response.Headers.ETag?.ToString() != blob.Version ||
            response.Content.Headers.ContentLength != blob.Length || response.Content.Headers.ContentRange != null)
        {
            throw new InvalidDataException("Conditional read did not return the listed version and length.");
        }

        await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var xx = new XxHash128();
        long remaining = blob.Length;
        while (true)
        {
            var count = await content.ReadAsync(_buffer, cancellationToken);
            if (count == 0) { break; }
            if (count > remaining) { throw new InvalidDataException("Oversized blob response."); }
            sha.AppendData(_buffer, 0, count);
            xx.Append(_buffer.AsSpan(0, count));
            remaining -= count;
        }

        CheckTime(cancellationToken);
        if (remaining != 0) { throw new EndOfStreamException("Truncated blob."); }
        return new(blob.Key, blob.Version, blob.Length, Convert.ToHexString(sha.GetHashAndReset()),
            ArchiveHash.Format(xx.GetHashAndReset()));
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Add("x-ms-version", "2023-11-03");
        var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.OK) { return response; }

        response.Dispose();
        throw new HttpRequestException($"Regional read failed with HTTP {(int)response.StatusCode}.");
    }
}
