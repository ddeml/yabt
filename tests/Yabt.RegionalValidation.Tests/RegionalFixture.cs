using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Yabt.RegionalValidation.Implementation;

namespace Yabt.RegionalValidation.Tests;

internal sealed class RegionalFixture : HttpMessageHandler
{
    internal sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2027, 1, 3, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private readonly Guid[] _nonces = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
    internal Clock Time { get; } = new();
    internal byte[] Key { get; } = RandomNumberGenerator.GetBytes(32);
    internal string Database => Path.Combine(_folder.FullName, "ledger.db");
    internal string Output(int attempt) => Path.Combine(_folder.FullName, $"attempt-{attempt}.ndjson");
    internal int Gets { get; private set; }
    internal int Lists { get; private set; }
    internal int ExtraObjects { get; set; }
    internal string Version { get; set; } = "0xAA";
    internal string Tier { get; set; } = "Hot";
    internal Action<XElement>? MutatePage { get; set; }
    internal Action<HttpResponseMessage>? MutateGet { get; set; }
    internal ValidationPlan Plan { get; set; } = new
    (
        Guid.NewGuid(), "fixture", "archive", "example/seed", "synthetic", "proof", "\"root\"", null, "", ".yabt-hist",
        43, 2, ["a # %.txt"], new(0.10m, 0.02m, 0.1m, 0m, 0.1m, 0.05m),
        new(Reads: 1, Lists: 1, Bytes: 1), 0.01m, "A", "synthetic-volume", new Clock().Now
    );

    internal RegionalPermit Permit(int attempt = 1, string stage = "sample") => new
    (
        Plan.RunId, attempt, stage, Time.Now, Time.Now, Time.Now.AddMinutes(4),
        Time.Now.AddMinutes(5), 60, _nonces[attempt - 1], attempt == 1 ? null : _nonces[attempt - 2],
        "test-only", "westeurope", 100, true, true, true, stage == "full", 20, Plan.Rates,
        new(300, 10, 4, stage == "sample" ? 3 : 43, 20000, 1, 0.05m)
    );

    internal RegionalLedger Open(bool enroll = false) => new(Database, Plan, Key, enroll);

    internal async Task<string> RunAsync
    (
        RegionalLedger ledger,
        RegionalPermit permit,
        CancellationToken cancellationToken = default
    )
    {
        var expires = Uri.EscapeDataString(permit.StopUtc.ToString("O"));
        using var client = new HttpClient(this, disposeHandler: false);
        return await RegionalWorker.RunAsync
        (
            ledger, permit.Attempt, permit.Nonce, Key, $"sp=rl&sr=c&spr=https&sig=fake&se={expires}",
            Output(permit.Attempt), client, Time, cancellationToken
        );
    }

    protected override Task<HttpResponseMessage> SendAsync
    (
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        Assert.AreEqual(HttpMethod.Get, request.Method);
        Assert.AreEqual("fixture.blob.core.windows.net", request.RequestUri!.Host);
        if (request.RequestUri.Query.Contains("comp=list", StringComparison.Ordinal))
        {
            Lists++;
            Assert.Contains("prefix=example%2Fseed%2F", request.RequestUri.Query);
            var page = new XElement
            (
                "EnumerationResults",
                new XAttribute("ContainerName", "archive"),
                new XElement("Prefix", "example/seed/"),
                new XElement
                (
                    "Blobs",
                    Item(".yabt-root.json", "root"),
                    Item(".yabt-tmp/page", "skip"),
                    Item(".yabt-hist/old", "skip"),
                    Item("empty/.yabt-empty", "skip"),
                    Item(".yabt-change-manifest.invalid", "skip"),
                    Item("a # %.txt", Version),
                    Item("b", "\"0xBB\"")
                ),
                new XElement("NextMarker", "")
            );
            for (var index = 0; index < ExtraObjects; index++)
            {
                page.Element("Blobs")!.Add(Item($"extra-{index}", Version));
            }

            MutatePage?.Invoke(page);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(page.ToString(), Encoding.UTF8, "application/xml"),
            });
        }

        Gets++;
        var path = request.RequestUri.AbsolutePath;
        Assert.IsTrue(path is "/archive/example/seed/a%20%23%20%25.txt" or "/archive/example/seed/b" ||
            path.StartsWith("/archive/example/seed/extra-", StringComparison.Ordinal));
        var first = !path.EndsWith('b');
        var expected = new EntityTagHeaderValue(first ? $"\"{Version}\"" : "\"0xBB\"");
        Assert.AreEqual(expected, request.Headers.IfMatch.Single());
        var result = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Encoding.ASCII.GetBytes(first ? "abc" : new string('b', 40))),
        };
        result.Headers.ETag = expected;
        MutateGet?.Invoke(result);
        return Task.FromResult(result);
    }

    internal XElement Item(string name, string tag) => new
    (
        "Blob",
        new XElement("Name", "example/seed/" + name),
        new XElement
        (
            "Properties",
            new XElement("Content-Length", name == "b" ? 40 : 3),
            new XElement("AccessTier", Tier),
            new XElement("BlobType", "BlockBlob"),
            new XElement("Etag", tag)
        )
    );

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _folder.Delete(recursive: true); }
        base.Dispose(disposing);
    }
}
