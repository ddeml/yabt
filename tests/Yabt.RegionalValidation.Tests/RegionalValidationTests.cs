using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Yabt.Core.Models;
using Yabt.RegionalValidation.Implementation;

namespace Yabt.RegionalValidation.Tests;

[TestClass]
public sealed class RegionalValidationTests
{
    [TestMethod]
    public async Task DiscoveryPinsGrowthForFullExportWithoutIncreasingTheReadAllowance()
    {
        using var fixture = new RegionalFixture { ExtraObjects = 99 };
        fixture.Plan = fixture.Plan with
        {
            InventoryCount = 100, InventoryBytes = 337, AdditionalInventoryCount = 1, AdditionalInventoryBytes = 3,
        };
        Assert.AreEqual(370L, fixture.Plan.PayloadLimit);
        var sample = fixture.Permit();
        using (var ledger = fixture.Open(true))
        {
            ledger.Arm(sample, fixture.Time);
            await fixture.RunAsync(ledger, sample);
        }

        using var reopened = fixture.Open();
        var status = JsonSerializer.Deserialize<JsonElement>(reopened.Status());
        Assert.AreEqual(101, status.GetProperty("ObservedInventoryCount").GetInt32());
        Assert.AreEqual(340L, status.GetProperty("ObservedInventoryBytes").GetInt64());
        fixture.Time.Now = sample.ReleaseByUtc.AddSeconds(1);
        var full = fixture.Permit(2, "full") with { Reserve = new(300, 101, 4, 340, 65536, 1, 0.05m) };
        reopened.Arm(full, fixture.Time);
        var result = JsonSerializer.Deserialize<JsonElement>(await fixture.RunAsync(reopened, full));
        Assert.AreEqual(101, result.GetProperty("Count").GetInt32());
        Assert.AreEqual(340L, result.GetProperty("Bytes").GetInt64());
        Assert.AreEqual(101, fixture.Gets);
    }

    [TestMethod]
    [DataRow(0, 0, 99)]
    [DataRow(1, 2, 99)]
    [DataRow(0, 3, 99)]
    [DataRow(1, 3, 100)]
    [DataRow(1, 3, 97)]
    public async Task DiscoveryNeverAllowsUnapprovedGrowthOrShrinkage(int additionalCount, int additionalBytes, int extras)
    {
        using var fixture = new RegionalFixture { ExtraObjects = extras };
        fixture.Plan = fixture.Plan with
        {
            InventoryCount = 100, InventoryBytes = 337,
            AdditionalInventoryCount = additionalCount, AdditionalInventoryBytes = additionalBytes,
        };
        using var ledger = fixture.Open(true);
        var sample = fixture.Permit();
        ledger.Arm(sample, fixture.Time);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.RunAsync(ledger, sample));
        Assert.AreEqual(0, fixture.Gets);
    }

    [TestMethod]
    public void DiscoveryBoundsCannotExceedOnePercent()
    {
        using var fixture = new RegionalFixture();
        var plan = fixture.Plan with { InventoryCount = 100, InventoryBytes = 337 };
        Assert.Throws<InvalidDataException>(() => (plan with { AdditionalInventoryCount = 2 }).Validate());
        Assert.Throws<InvalidDataException>(() => (plan with { AdditionalInventoryBytes = 4 }).Validate());
        Assert.Throws<InvalidDataException>(() => (plan with { AdditionalInventoryBytes = -1 }).Validate());
        Assert.Throws<InvalidDataException>(() => (plan with { AdditionalInventoryCount = -1 }).Validate());
    }

    [TestMethod]
    public async Task DriftingWithinDiscoveryIntervalAfterSampleIsRejectedBeforeFullPayloads()
    {
        using var fixture = new RegionalFixture { ExtraObjects = 98 };
        fixture.Plan = fixture.Plan with
        {
            InventoryCount = 100, InventoryBytes = 337, AdditionalInventoryCount = 1, AdditionalInventoryBytes = 3,
        };
        using var ledger = fixture.Open(true);
        var sample = fixture.Permit();
        ledger.Arm(sample, fixture.Time);
        await fixture.RunAsync(ledger, sample);
        Assert.AreEqual(1, fixture.Gets);
        fixture.Time.Now = sample.ReleaseByUtc.AddSeconds(1);
        fixture.ExtraObjects++;
        var full = fixture.Permit(2, "full") with { Reserve = new(300, 101, 4, 340, 65536, 1, 0.05m) };
        ledger.Arm(full, fixture.Time);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.RunAsync(ledger, full));
        Assert.AreEqual(1, fixture.Gets);
        Assert.IsFalse(File.Exists(fixture.Output(2)));
    }

    [TestMethod]
    public async Task ReopensAuthenticatedLedgerAndReusesExactlyOneVerifiedSampleInFullRun()
    {
        using var fixture = new RegionalFixture();
        var sample = fixture.Permit();
        using (var ledger = fixture.Open(enroll: true))
        {
            ledger.Arm(sample, fixture.Time);
            await fixture.RunAsync(ledger, sample);
            Assert.AreEqual(1, fixture.Gets);
            Assert.AreEqual(2, fixture.Lists);
        }

        var lines = File.ReadAllText(fixture.Output(1)).Split('\n');
        Assert.AreEqual(4, lines.Length);
        Assert.AreEqual("", lines[3]);
        var header = JsonSerializer.Deserialize<JsonElement>(lines[0]);
        Assert.AreEqual("yabt.regional.v1", header.GetProperty("Schema").GetString());
        var identity = SHA256.HashData("https://fixture.blob.core.windows.net/archive\0example/seed"u8);
        Assert.AreEqual("azureBlob-v1:" + Convert.ToHexString(identity), header.GetProperty("StoreIdentity").GetString());
        var row = JsonSerializer.Deserialize<JsonElement>(lines[1]);
        Assert.AreEqual("\"0xAA\"", row.GetProperty("Version").GetString());
        Assert.AreEqual("a # %.txt", row.GetProperty("Key").GetString());
        Assert.AreEqual(ArchiveHash.Compute("abc"u8), row.GetProperty("ContentHash").GetString());
        Assert.AreEqual("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD",
            row.GetProperty("Sha256").GetString());
        var message = Encoding.UTF8.GetBytes($"{lines[0]}\n{lines[1]}\n1\n3\n");
        var footer = JsonSerializer.Deserialize<JsonElement>(lines[2]);
        Assert.AreEqual(Convert.ToHexString(HMACSHA256.HashData(fixture.Key, message)), footer.GetProperty("Mac").GetString());

        using var reopened = fixture.Open();
        fixture.Time.Now = sample.ReleaseByUtc.AddSeconds(1);
        var full = fixture.Permit(2, "full");
        reopened.Arm(full, fixture.Time);
        await fixture.RunAsync(reopened, full);
        Assert.AreEqual(2, fixture.Gets);
        Assert.AreEqual(4, fixture.Lists);
        Assert.AreEqual(4, File.ReadLines(fixture.Output(2)).Count());
        fixture.Time.Now = full.ReleaseByUtc.AddSeconds(1);
        Assert.Throws<InvalidOperationException>(() => reopened.Arm(fixture.Permit(3, "full"), fixture.Time));
    }

    [TestMethod]
    public async Task InitialSeedPinsExplicitlyMissingDescriptorAndPreflightedExpiredLockAcrossBothLists()
    {
        using var fixture = new RegionalFixture();
        fixture.Plan = fixture.Plan with { RootVersion = null, ExpiredLockVersion = "\"expired\"" };
        fixture.MutatePage = page =>
        {
            var blobs = page.Element("Blobs")!;
            blobs.Elements().First().Remove();
            blobs.Add(fixture.Item(".yabt-tmp/archive-mutation-lock.json", "expired"));
        };
        using var ledger = fixture.Open(true);
        var sample = fixture.Permit();
        ledger.Arm(sample, fixture.Time);
        await fixture.RunAsync(ledger, sample);
        Assert.AreEqual(1, fixture.Gets);
        Assert.AreEqual(2, fixture.Lists);
        var status = JsonSerializer.Deserialize<JsonElement>(ledger.Status());
        var total = status.GetProperty("Total");
        Assert.AreEqual(5, total.GetProperty("Lists").GetInt64());
        Assert.AreEqual(11, total.GetProperty("Reads").GetInt64());
        Assert.AreEqual(4, total.GetProperty("Bytes").GetInt64());
    }

    [TestMethod]
    public async Task ChangedOrMissingExpiredLockBlocksPublication()
    {
        using var fixture = new RegionalFixture();
        fixture.Plan = fixture.Plan with { ExpiredLockVersion = "\"expired\"" };
        fixture.MutatePage = page =>
        {
            var version = fixture.Lists == 1 ? "expired" : "renewed";
            page.Element("Blobs")!.Add(fixture.Item(".yabt-tmp/archive-mutation-lock.json", version));
        };
        using var ledger = fixture.Open(true);
        var sample = fixture.Permit();
        ledger.Arm(sample, fixture.Time);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.RunAsync(ledger, sample));
        Assert.IsFalse(File.Exists(fixture.Output(1)));
    }

    [TestMethod]
    public void PreflightCannotBeOmittedOrExceedSharedReservations()
    {
        using var fixture = new RegionalFixture();
        var plan = fixture.Plan;
        Assert.Throws<InvalidDataException>(() => (plan with { Preflight = new() }).Validate());
        fixture.Plan = plan with { Preflight = plan.Preflight with { Lists = 997 } };
        using var ledger = fixture.Open(true);
        Assert.Throws<InvalidOperationException>(() => ledger.Arm(fixture.Permit(), fixture.Time));
    }

    [TestMethod]
    public async Task RefusesIncompleteSampleGroupBeforePayloadRead()
    {
        using var fixture = new RegionalFixture();
        fixture.MutatePage = page =>
            page.Element("Blobs")!.Elements().Last().Element("Name")!.Value =
                "example/seed/a # %.txt.yabt-manifest.json";
        using var ledger = fixture.Open(true);
        var sample = fixture.Permit();
        ledger.Arm(sample, fixture.Time);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.RunAsync(ledger, sample));
        Assert.AreEqual(0, fixture.Gets);
    }

    [TestMethod]
    public async Task VerifiesContinuationAndChecksBothPagesTwice()
    {
        using var fixture = new RegionalFixture();
        fixture.MutatePage = page =>
        {
            var blobs = page.Element("Blobs")!;
            if (fixture.Lists % 2 == 1)
            {
                blobs.Elements().Last().Remove();
                page.Element("NextMarker")!.Value = "m+1";
            }
            else
            {
                blobs.ReplaceNodes(fixture.Item("b", "0xBB"));
                page.Add(new XElement("Marker", "m+1"));
            }
        };
        using var ledger = fixture.Open(true);
        var sample = fixture.Permit();
        ledger.Arm(sample, fixture.Time);
        await fixture.RunAsync(ledger, sample);
        Assert.AreEqual(4, fixture.Lists);
        Assert.AreEqual(1, fixture.Gets);
    }

    [TestMethod]
    public async Task ChangedVersionAfterSampleRequiresNewRead()
    {
        using var fixture = new RegionalFixture();
        using var ledger = fixture.Open(true);
        var sample = fixture.Permit();
        ledger.Arm(sample, fixture.Time);
        await fixture.RunAsync(ledger, sample);
        fixture.Version = "0xDD";
        fixture.Time.Now = sample.ReleaseByUtc.AddMinutes(1);
        var full = fixture.Permit(2, "full");
        ledger.Arm(full, fixture.Time);
        await fixture.RunAsync(ledger, full);
        Assert.AreEqual(3, fixture.Gets);
    }

    [TestMethod]
    public void MissingCorruptOrWronglyBoundLedgerCannotRefreshAllowance()
    {
        using var fixture = new RegionalFixture();
        Assert.Throws<SqliteException>(() => fixture.Open());
        using (var ledger = fixture.Open(true))
        {
            ledger.Arm(fixture.Permit(), fixture.Time);
        }

        Assert.Throws<IOException>(() => fixture.Open(enroll: true));
        var wrongKey = RandomNumberGenerator.GetBytes(32);
        Assert.Throws<InvalidDataException>(() => new RegionalLedger(fixture.Database, fixture.Plan, wrongKey));
        Assert.Throws<InvalidDataException>(() =>
            new RegionalLedger(fixture.Database, fixture.Plan with { ArchiveId = "other" }, fixture.Key));
        using var connection = new SqliteConnection($"Data Source={fixture.Database};Pooling=false");
        connection.Open();
        using var corrupt = connection.CreateCommand();
        corrupt.CommandText = "UPDATE ledger SET mac=zeroblob(32)";
        corrupt.ExecuteNonQuery();
        Assert.Throws<InvalidDataException>(() => fixture.Open());
    }

    [TestMethod]
    public void ReservesBeforeDispatchRejectsDuplicateClaimsAndChargesLostWorkers()
    {
        using var fixture = new RegionalFixture();
        using var ledger = fixture.Open(true);
        var now = fixture.Time.Now;
        var permit = fixture.Permit() with { Reserve = new(1501, 600, 4, 10, 4000, 1, 0.05m) };
        ledger.Arm(permit, fixture.Time);
        using var other = fixture.Open();
        Assert.Throws<InvalidOperationException>(() => other.Arm(permit, fixture.Time));
        ledger.Claim(1, permit.Nonce, fixture.Time);
        Assert.Throws<InvalidOperationException>(() => other.Claim(1, permit.Nonce, fixture.Time));
        fixture.Time.Now = now.AddHours(1);
        Assert.Throws<InvalidOperationException>(() => other.Arm(fixture.Permit(2), fixture.Time));
        Assert.Throws<InvalidOperationException>(() => other.Arm(fixture.Permit(2, "full"), fixture.Time));
    }

    [TestMethod]
    public void RejectsMissingSupervisionRateChangesAndOutOfBudgetOrPrematureLaunches()
    {
        using var fixture = new RegionalFixture();
        using var ledger = fixture.Open(true);
        var permit = fixture.Permit();
        var invalid = new[]
        {
            permit with { ShutdownProof = "" },
            permit with { UncommittedCreditEuro = 9 },
            permit with { ScopeAndRoutingVerified = false },
            permit with { Rates = permit.Rates with { WorkerHour = 0.2m } },
            permit with { Region = "other" },
            permit with { NoOutstandingWorkers = false },
            permit with { StartUtc = permit.StartUtc.AddMinutes(1), StopUtc = permit.StopUtc.AddMinutes(1) },
            permit with { Reserve = permit.Reserve with { Bytes = 1000000000000 } },
            permit with { Reserve = permit.Reserve with { Export = (256 << 20) + 1 } },
            permit with { Reserve = permit.Reserve with { Reads = 1001 } },
            permit with { Reserve = permit.Reserve with { Lists = 1001 } },
            permit with { ForecastSeconds = 600 },
            fixture.Permit(1, "full"),
        };
        foreach (var gate in invalid)
        {
            Assert.Throws<InvalidOperationException>(() => ledger.Arm(gate, fixture.Time));
        }

        fixture.Time.Now = fixture.Time.Now.AddMonths(-1);
        Assert.Throws<InvalidOperationException>(() => ledger.Arm(fixture.Permit(), fixture.Time));
        Assert.Throws<InvalidOperationException>(() =>
            new RegionalAllowance(Seconds: 48 * 3600, Launches: 1)
                .Validate(fixture.Plan with { Rates = permit.Rates with { WorkerHour = 0.63m } }, sample: false));
    }

    [TestMethod]
    [DataRow("truncated")]
    [DataRow("etag")]
    [DataRow("precondition")]
    [DataRow("timeout")]
    [DataRow("tier")]
    [DataRow("duplicate")]
    [DataRow("lost-marker")]
    [DataRow("changed")]
    [DataRow("missing")]
    [DataRow("scope")]
    [DataRow("lock")]
    [DataRow("empty-budget")]
    [DataRow("cancellation")]
    public async Task NeverPublishesIncompleteOrAmbiguousResultsAndNeverRetries(string scenario)
    {
        using var fixture = new RegionalFixture();
        using var ledger = fixture.Open(true);
        using var cancellation = new CancellationTokenSource();
        var permit = fixture.Permit();
        switch (scenario)
        {
            case "truncated":
                fixture.MutateGet = response =>
                {
                    response.Content = new ByteArrayContent("ab"u8.ToArray());
                    response.Content.Headers.ContentLength = 3;
                };
                break;
            case "etag": fixture.MutateGet = response => response.Headers.ETag = new("\"changed\""); break;
            case "precondition": fixture.MutateGet = response => response.StatusCode = HttpStatusCode.PreconditionFailed; break;
            case "timeout": fixture.MutateGet = _ => fixture.Time.Now = permit.StopUtc; break;
            case "tier": fixture.Tier = "Cool"; break;
            case "duplicate": fixture.MutatePage = page => page.Element("Blobs")!.Add(fixture.Item("b", "0xBB")); break;
            case "lost-marker": fixture.MutatePage = page => page.Element("NextMarker")!.Remove(); break;
            case "changed": fixture.MutateGet = _ => fixture.Version = "0xDD"; break;
            case "missing": fixture.MutatePage = page => page.Element("Blobs")!.Elements().Last().Remove(); break;
            case "scope": fixture.MutatePage = page => page.Element("Prefix")!.Value = "archive"; break;
            case "lock":
                fixture.MutatePage = page =>
                    page.Element("Blobs")!.Add(fixture.Item(".yabt-tmp/archive-mutation-lock.json", "lock"));
                break;
            case "empty-budget": permit = permit with { Reserve = permit.Reserve with { Bytes = 2 } }; break;
            case "cancellation": fixture.MutateGet = _ => cancellation.Cancel(); break;
        }

        ledger.Arm(permit, fixture.Time);
        var error = await Assert.ThrowsAsync<Exception>(() => fixture.RunAsync(ledger, permit, cancellation.Token));
        Assert.IsTrue(error is InvalidOperationException or InvalidDataException or HttpRequestException or
            OperationCanceledException or TimeoutException or EndOfStreamException, error.GetType().Name);
        Assert.IsFalse(File.Exists(fixture.Output(1)));
        Assert.IsTrue(fixture.Gets <= 1);
        Assert.Throws<InvalidOperationException>(() => ledger.Claim(1, permit.Nonce, fixture.Time));
    }
}
