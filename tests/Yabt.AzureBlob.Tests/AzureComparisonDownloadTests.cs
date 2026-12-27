using Azure;
using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Yabt.AzureBlob.Implementation;
using Yabt.Common;
using Yabt.Tests;

namespace Yabt.AzureBlob.Tests;

[TestClass]
public sealed class AzureComparisonDownloadTests
{
    private static readonly ETag Version = new("\"version-1\"");
    private static readonly Guid Job = Guid.Parse("427c7bc0-0921-4e1d-b056-49ce5b44abf5");
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    private readonly AzureBlobContainerClientFactory _factory = new(new TestTokenCredential());
    private string LedgerPath => Path.Combine(_directory.FullName, "comparison.ledger");

    [TestCleanup]
    public void CleanUp() => _directory.Delete(recursive: true);

    [TestMethod]
    public void InitializerOutputIsAcceptedWithoutGrantingNewCredit()
    {
        // Generated offline with tools/Initialize-AzureComparisonDownloadLedger.ps1.
        File.WriteAllText
        (
            LedgerPath,
            "yabt.azure-comparison-download-v1\n" +
            "azureBlob-v1:2BE8E5995053B76AF6429A6CFB576F03BE7E95F194F2ADB18E5381F94205271E\n" +
            "427c7bc0-0921-4e1d-b056-49ce5b44abf5\n" +
            "0000000000000314159\n0000000000000000000\n0000000000000000000\n" +
            "D4ED8B8E0296FC7CD3EF6BC1DC0A5A8E6223EB5C2509F9AFD8C18023F5B68818\n"
        );
        var options = new AzureBlobObjectStoreOptions
        {
            ServiceUri = new("https://example.blob.core.windows.net"),
            ContainerName = "test",
            Prefix = "test-prefix",
            ComparisonDownloadJobId = Job,
            ComparisonDownloadLimitBytes = 314159,
            ComparisonDownloadLedger = LedgerPath,
        };
        var identity = CreateStore(options).OperationIdentity;
        AzureComparisonDownloadLedger.Validate(options, identity);
        var ledger = new AzureComparisonDownloadLedger(options, identity);
        ledger.Reserve(314159);
        AzureComparisonDownloadLedger.Validate(options, identity);
        Assert.AreEqual((314159L, 1L), ledger.Read());
        Assert.Throws<YabtAzureBlobException>(() => ledger.Reserve(1));
    }

    [TestMethod]
    public async Task PreflightRejectsMissingCorruptOrMismatchedLedgerBeforeAnyRequest()
    {
        await using var fixture = new AzureBlobProtocolFixture();
        var options = Options(fixture);
        var identity = fixture.Store.OperationIdentity;
        Assert.Throws<FileNotFoundException>(() => AzureComparisonDownloadLedger.Validate(options, identity));
        var ledger = Initialize(fixture);
        ledger.Reserve(1);
        Assert.Throws<YabtAzureBlobException>(() => AzureComparisonDownloadLedger.Validate(options, identity + "x"));
        Assert.Throws<YabtAzureBlobException>(() => AzureComparisonDownloadLedger.Validate(Options(fixture, 9), identity));
        Assert.Throws<YabtAzureBlobException>
        (
            () => AzureComparisonDownloadLedger.Validate(Options(fixture, job: Guid.NewGuid()), identity)
        );
        using (TemporaryStorageValidation.BeginOperation(_ => throw new InvalidOperationException("overlap")))
        {
            Assert.Throws<InvalidOperationException>(() => ledger.Reserve(1));
        }
        Assert.AreEqual((1L, 1L), ledger.Read());
        var damaged = File.ReadAllBytes(LedgerPath);
        damaged[^3] ^= 1;
        File.WriteAllBytes(LedgerPath, damaged);
        Assert.Throws<YabtAzureBlobException>(() => AzureComparisonDownloadLedger.Validate(options, identity));
        File.WriteAllBytes(LedgerPath, []);
        Assert.Throws<YabtAzureBlobException>(() => AzureComparisonDownloadLedger.Validate(options, identity));
        Assert.IsEmpty(fixture.Server.Requests);
    }

    [TestMethod]
    public void IncompleteOrMalformedBudgetCannotBecomeAnUnlimitedGrant()
    {
        Assert.Throws<YabtAzureBlobException>
        (
            () => _factory.Create(new() { ComparisonDownloadLimitBytes = 0, ConnectionString = "UseDevelopmentStorage=true" })
        );
        foreach (var (path, limit, job) in new (string, long, Guid)[]
        {
            ("relative", 1, Job),
            (LedgerPath, -1, Job),
            (LedgerPath, 0, Guid.Empty),
        })
        {
            Assert.Throws<YabtAzureBlobException>
            (
                () => _factory.Create(new()
                {
                    ConnectionString = "UseDevelopmentStorage=true",
                    ComparisonDownloadLedger = path,
                    ComparisonDownloadLimitBytes = limit,
                    ComparisonDownloadJobId = job,
                })
            );
        }
    }

    [TestMethod]
    public async Task StoreChecksBeforeTraversalAndPinsAllowanceThroughOptionsReload()
    {
        await using var fixture = new AzureBlobProtocolFixture();
        fixture.SetContent("input", "test");
        var monitor = new TestOptionsMonitor<AzureBlobObjectStoreOptions>(Options(fixture, 4));
        var store = new AzureBlobObjectStore
        (
            monitor, _factory, NullLogger<AzureBlobObjectStore>.Instance, TimeProvider.System,
            AzureTestServices.TemporaryContent
        );
        Assert.Throws<FileNotFoundException>(() => store.BeginBackup());
        Assert.IsEmpty(fixture.Server.Requests);
        var ledger = Initialize(fixture, 4);
        using (store.BeginBackup())
        {
            monitor.Set(fixture.Store.GetContext().Options);
            await using var result = await store.OpenComparisonAsync("input", Version.ToString(), 4, default);
            Assert.AreEqual("test", await new StreamReader(result.Content).ReadToEndAsync());
            await Assert.ThrowsAsync<YabtAzureBlobException>
            (
                () => store.OpenComparisonAsync("input", Version.ToString(), 4, default)
            );
            Assert.HasCount(1, fixture.Server.Requests);
        }
        // Explicit restore reads remain independent of comparison limits.
        await using var restore = await store.OpenReadAsync("input");
        Assert.AreEqual("test", await new StreamReader(restore.Content).ReadToEndAsync());
        Assert.AreEqual((4L, 1L), ledger.Read());
    }

    [TestMethod]
    public async Task ConcurrentReadersCannotOverspend()
    {
        await using var fixture = new AzureBlobProtocolFixture();
        fixture.SetContent("input", "test");
        var ledger = Initialize(fixture, 4);
        var attempts = Enumerable.Range(0, 4).Select(async _ =>
        {
            try
            {
                using var result = (await Client(fixture, 4).DownloadStreamingAsync(Conditions())).Value;
                return true;
            }
            catch (YabtAzureBlobException exception)
            {
                StringAssert.Contains(exception.Message, "Reserved 4 of 4");
                return false;
            }
        });
        Assert.AreEqual(1, (await Task.WhenAll(attempts)).Count(granted => granted));
        Assert.AreEqual((4L, 1L), ledger.Read());
        Assert.HasCount(1, fixture.Server.Requests);
    }

    [TestMethod]
    public async Task EveryRetryReservesInAdvanceAndRestartCannotResetBudget()
    {
        await using var fixture = new AzureBlobProtocolFixture();
        fixture.SetContent("input", "test");
        var ledger = Initialize(fixture);
        var charges = new List<(long, long)>();
        fixture.Intercept = _ =>
        {
            charges.Add(ledger.Read());
            return charges.Count == 1 ? AzureBlobProtocolFixture.Error(503, "ServerBusy") : null;
        };

        using var response = (await Client(fixture).DownloadStreamingAsync(Conditions())).Value;
        Assert.AreEqual("test", await new StreamReader(response.Content).ReadToEndAsync());
        CollectionAssert.AreEqual(new[] { (4L, 1L), (8L, 2L) }, charges);
        var refused = await Assert.ThrowsAsync<YabtAzureBlobException>
        (
            () => Client(fixture).DownloadStreamingAsync(Conditions())
        );
        StringAssert.Contains(refused.Message, "Reserved 8 of 8 bytes");
        Assert.HasCount(2, fixture.Server.Requests);
    }

    [TestMethod]
    public async Task RejectedVersionDoesNotRefundItsReservationOrAllowAnExtraRequest()
    {
        await using var fixture = new AzureBlobProtocolFixture();
        fixture.SetContent("input", "test");
        fixture.SetContent("input", "edit");
        var ledger = Initialize(fixture, 4);
        var failure = await Assert.ThrowsAsync<RequestFailedException>
        (
            () => Client(fixture, 4).DownloadStreamingAsync(Conditions())
        );
        Assert.AreEqual(412, failure.Status);
        Assert.AreEqual((4L, 1L), ledger.Read());
        await Assert.ThrowsAsync<YabtAzureBlobException>(() => Client(fixture, 4).DownloadStreamingAsync(Conditions()));
        Assert.HasCount(1, fixture.Server.Requests);
    }

    [TestMethod]
    public async Task RefuseUnboundedOrUnversionedRequestsAndZeroAllowance()
    {
        await using var fixture = new AzureBlobProtocolFixture();
        var ledger = Initialize(fixture, 0);
        var client = Client(fixture, 0);
        foreach (var options in new BlobDownloadOptions[]
        {
            new() { Conditions = new BlobRequestConditions { IfMatch = Version } },
            new() { Range = new HttpRange(0, 4) },
            new() { Range = new HttpRange(0, 5), Conditions = new BlobRequestConditions { IfMatch = Version } },
            new() { Range = new HttpRange(0, 4), Conditions = new BlobRequestConditions { IfMatch = ETag.All } },
            Conditions(),
        })
        {
            await Assert.ThrowsAsync<YabtAzureBlobException>(() => client.DownloadStreamingAsync(options));
        }
        Assert.AreEqual((0L, 0L), ledger.Read());
        Assert.IsEmpty(fixture.Server.Requests);
    }

    [TestMethod]
    [DataRow(4)]
    [DataRow(8)]
    public async Task StreamingRetriesAfterHeadersAreAlsoCharged(long limit)
    {
        await using var fixture = new AzureBlobProtocolFixture();
        var ledger = Initialize(fixture, limit);
        fixture.Intercept = request =>
        {
            var first = request.Headers["x-ms-range"] == "bytes=0-3";
            return new HttpTestResponse
            (
                206, first ? "te"u8.ToArray() : "st"u8.ToArray(),
                new Dictionary<string, string>
                {
                    ["ETag"] = Version.ToString(),
                    ["Content-Length"] = first ? "4" : "2",
                    ["Content-Range"] = first ? "bytes 0-3/4" : "bytes 2-3/4",
                    ["x-ms-blob-type"] = "BlockBlob",
                }
            );
        };
        using var download = (await Client(fixture, limit).DownloadStreamingAsync(Conditions())).Value;
        Assert.AreEqual((4L, 1L), ledger.Read());
        using var reader = new StreamReader(download.Content);
        if (limit == 8)
        {
            Assert.AreEqual("test", await reader.ReadToEndAsync());
            Assert.AreEqual((8L, 2L), ledger.Read());
            Assert.HasCount(2, fixture.Server.Requests);
        }
        else
        {
            await Assert.ThrowsAsync<YabtAzureBlobException>(() => reader.ReadToEndAsync());
            Assert.AreEqual((4L, 1L), ledger.Read());
            Assert.HasCount(1, fixture.Server.Requests);
        }
    }

    private AzureBlobObjectStoreOptions Options(AzureBlobProtocolFixture fixture, long limit = 8, Guid? job = null) =>
        new()
        {
            ConnectionString = fixture.Store.GetContext().Options.ConnectionString,
            Prefix = "scope",
            ComparisonDownloadJobId = job ?? Job,
            ComparisonDownloadLimitBytes = limit,
            ComparisonDownloadLedger = LedgerPath,
            Retry = new() { MaximumRetries = 1, Delay = TimeSpan.FromMilliseconds(1) },
        };

    private AzureBlobObjectStore CreateStore(AzureBlobObjectStoreOptions options) => new
    (
        new TestOptionsMonitor<AzureBlobObjectStoreOptions>(options), _factory,
        NullLogger<AzureBlobObjectStore>.Instance, TimeProvider.System, AzureTestServices.TemporaryContent
    );

    private AzureComparisonDownloadLedger Initialize(AzureBlobProtocolFixture fixture, long limit = 8)
    {
        var ledger = new AzureComparisonDownloadLedger(Options(fixture, limit), fixture.Store.OperationIdentity);
        File.WriteAllBytes(LedgerPath, ledger.Format(0, 0));
        return ledger;
    }

    private BlobClient Client(AzureBlobProtocolFixture fixture, long limit = 8)
    {
        var store = CreateStore(Options(fixture, limit));
        return _factory.CreateComparisonClient(store.GetContext(), "scope/input", store.OperationIdentity, 4, Version);
    }

    private static BlobDownloadOptions Conditions() => new()
    {
        Range = new HttpRange(0, 4),
        Conditions = new BlobRequestConditions { IfMatch = Version },
    };
}
