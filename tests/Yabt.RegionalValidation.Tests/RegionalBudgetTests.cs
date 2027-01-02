using System.Text.Json;
using Microsoft.Data.Sqlite;
using Yabt.RegionalValidation.Implementation;

namespace Yabt.RegionalValidation.Tests;

[TestClass]
public sealed class RegionalBudgetTests
{
    private sealed class AdvancingClock(DateTimeOffset first, DateTimeOffset later, int initialReads = 1) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => initialReads-- > 0 ? first : later;
    }

    [TestMethod]
    public void DelayedCommitRefusesDispatchAndKeepsTheEntireReservation()
    {
        using var fixture = new RegionalFixture();
        var sample = fixture.Permit();
        using (var ledger = fixture.Open(true))
        {
            var clock = new AdvancingClock(sample.StartUtc, sample.StopUtc, initialReads: 2);
            Assert.Throws<InvalidOperationException>(() => ledger.Arm(sample, clock));
        }

        using var reopened = fixture.Open();
        using var status = JsonDocument.Parse(reopened.Status());
        var total = status.RootElement.GetProperty("Total");
        Assert.AreEqual(1, total.GetProperty("Launches").GetInt32());
        Assert.AreEqual(sample.Reserve.ShutdownEuro, total.GetProperty("ShutdownEuro").GetDecimal());
        Assert.AreEqual(sample.Reserve.Seconds, total.GetProperty("Seconds").GetInt64());
        Assert.Throws<InvalidOperationException>(() => reopened.Arm(sample, fixture.Time));
    }

    [TestMethod]
    public void CannotRefreshTheClockAfterPreflightOrCommitLateChanges()
    {
        using var fixture = new RegionalFixture();
        using var ledger = fixture.Open(true);
        var start = fixture.Time.Now;
        fixture.Time.Now = start.AddMinutes(25).AddTicks(1);
        Assert.Throws<InvalidOperationException>(() => ledger.Arm(fixture.Permit(), fixture.Time));
        fixture.Time.Now = start;
        var sample = fixture.Permit();
        var initial = ledger.Status();
        Assert.Throws<InvalidOperationException>(() => ledger.Arm(sample, new AdvancingClock(start, start.AddTicks(1))));
        Assert.AreEqual(initial, ledger.Status());
        ledger.Arm(sample, fixture.Time);
        var armed = ledger.Status();
        Assert.Throws<InvalidOperationException>(() =>
            ledger.Claim(1, sample.Nonce, new AdvancingClock(start, sample.StopUtc)));
        Assert.AreEqual(armed, ledger.Status());
        ledger.Claim(1, sample.Nonce, fixture.Time);
        ledger.PinInventory(sample, 2, 43, fixture.Time);
        var running = ledger.Status();
        Assert.Throws<InvalidOperationException>(() => ledger.Finish(sample, new AdvancingClock(start, sample.StopUtc)));
        Assert.AreEqual(running, ledger.Status());
    }

    [TestMethod]
    public void ExpiredOrSupersededWriterCannotReplaceEvidenceOrReuseAnOldNonce()
    {
        using var fixture = new RegionalFixture();
        using var original = fixture.Open(true);
        var first = fixture.Permit();
        original.Arm(first, fixture.Time);
        original.Claim(1, first.Nonce, fixture.Time);
        var blob = new RegionalBlob("a", "version", 10);
        var row = new RegionalDigest(blob.Key, blob.Version, blob.Length, "sha", "hash");
        var delayed = new AdvancingClock(first.StartUtc, first.StopUtc);
        Assert.Throws<InvalidOperationException>(() => original.Save(first, [row], delayed));
        Assert.IsNull(original.Find(blob));

        fixture.Time.Now = first.ReleaseByUtc;
        var second = fixture.Permit(2);
        using (var other = fixture.Open())
        {
            other.Arm(second, fixture.Time);
            other.Claim(2, second.Nonce, fixture.Time);
            other.Save(second, [row], fixture.Time);
        }
        var staleTime = new RegionalFixture.Clock { Now = first.StartUtc };
        Assert.Throws<InvalidOperationException>(() =>
            original.Save(first, [row with { Version = "old" }], staleTime));
        Assert.AreEqual(row, original.Find(blob));
        fixture.Time.Now = second.ReleaseByUtc;
        var third = fixture.Permit(3);
        Assert.Throws<InvalidOperationException>(() => original.Arm(third with { Nonce = first.Nonce }, fixture.Time));
        original.Arm(third, fixture.Time);
    }

    [TestMethod]
    public void OnlyTheApprovedPlanCanUseTheNewLimit()
    {
        using var fixture = new RegionalFixture();
        var plan = fixture.Plan;
        Assert.Throws<InvalidDataException>(() => (plan with { Variant = "B" }).Validate());
        Assert.Throws<InvalidDataException>(() => (plan with { LedgerStorageProof = " " }).Validate());
        using var ledger = fixture.Open(true);
        Assert.Throws<InvalidDataException>(() =>
            new RegionalLedger(fixture.Database, plan with { LedgerStorageProof = "another-volume" }, fixture.Key));
    }

    [TestMethod]
    public void RejectsUnfundedOrUnverifiedReleaseBeforeArming()
    {
        using var fixture = new RegionalFixture();
        using var ledger = fixture.Open(true);
        var before = ledger.Status();
        var permit = fixture.Permit();
        var invalid = new[]
        {
            permit with { Nonce = Guid.Empty },
            permit with { Nonce = permit.RunId },
            permit with { ReleasedNonce = Guid.NewGuid() },
            permit with { UncommittedCreditEuro = 29m },
            permit with { ShutdownSeconds = 0 },
            permit with { ShutdownSeconds = 61 },
            permit with { ReleaseByUtc = permit.StopUtc },
            permit with { ReleaseByUtc = permit.ReleaseByUtc.AddTicks(1) },
            permit with { CheckedUtc = permit.CheckedUtc.AddSeconds(-1) },
            permit with { Reserve = permit.Reserve with { Seconds = 299 } },
            permit with { Reserve = permit.Reserve with { ShutdownEuro = 0m } },
            permit with { Reserve = permit.Reserve with { ShutdownEuro = -1m } },
            permit with { Reserve = permit.Reserve with { ShutdownEuro = 1m } },
            permit with { ForecastSeconds = 240 },
        };
        foreach (var item in invalid)
        {
            Assert.Throws<InvalidOperationException>(() => ledger.Arm(item, fixture.Time));
            Assert.AreEqual(before, ledger.Status());
        }
    }

    [TestMethod]
    public async Task ReopenedJobChargesSampleAndShutdownExactlyOnceAndRejectsThirtyEuros()
    {
        using var fixture = new RegionalFixture();
        var plan = fixture.Plan;
        var sample = fixture.Permit();
        var sampleTotal = plan.Preflight.Plus(sample.Reserve);
        var topUp = 1m - plan.ReservedEuro(sampleTotal);
        sample = sample with { Reserve = sample.Reserve with { ShutdownEuro = sample.Reserve.ShutdownEuro + topUp } };
        using (var ledger = fixture.Open(true))
        {
            var over = sample.Reserve with { ShutdownEuro = sample.Reserve.ShutdownEuro + 0.000001m };
            Assert.Throws<InvalidOperationException>(() => ledger.Arm(sample with { Reserve = over }, fixture.Time));
            ledger.Arm(sample, fixture.Time);
            Assert.AreEqual(1m, Reserved(ledger));
            await fixture.RunAsync(ledger, sample);
        }

        using var reopened = fixture.Open();
        fixture.Time.Now = sample.ReleaseByUtc;
        var full = fixture.Permit(2, "full") with { UncommittedCreditEuro = 29m };
        var cumulative = plan.Preflight.Plus(sample.Reserve).Plus(full.Reserve);
        var boundary = full.Reserve.ShutdownEuro + 30m - plan.ReservedEuro(cumulative);
        var exact = full.Reserve with { ShutdownEuro = boundary };
        Assert.Throws<InvalidOperationException>(() => reopened.Arm(full with { Reserve = exact }, fixture.Time));
        Assert.AreEqual(1m, Reserved(reopened));
        var below = full with { Reserve = exact with { ShutdownEuro = boundary - 0.000001m } };
        reopened.Arm(below, fixture.Time);
        Assert.AreEqual(29.999999m, Reserved(reopened));
        await fixture.RunAsync(reopened, below);
        Assert.AreEqual(29.999999m, Reserved(reopened));
    }

    [TestMethod]
    public async Task TimeWindowCountsBothStagesAndIdleTimeThroughVerifiedRelease()
    {
        using var fixture = new RegionalFixture();
        fixture.Plan = fixture.Plan with { Rates = fixture.Plan.Rates with { WorkerHour = 0.288m } };
        var sample = fixture.Permit();
        sample = sample with
        {
            StopUtc = sample.StartUtc.AddMinutes(29),
            ReleaseByUtc = sample.StartUtc.AddMinutes(30),
            Reserve = sample.Reserve with { Seconds = 1800 },
        };
        using var ledger = fixture.Open(true);
        ledger.Arm(sample, fixture.Time);
        await fixture.RunAsync(ledger, sample);
        fixture.Time.Now = sample.ReleaseByUtc.AddMinutes(1);
        var full = fixture.Permit(2, "full");
        var end = sample.CheckedUtc.AddHours(48);
        full = full with
        {
            StopUtc = end.AddSeconds(-60),
            ReleaseByUtc = end,
            Reserve = full.Reserve with { Seconds = 171000 },
        };
        Assert.Throws<InvalidOperationException>(() =>
            ledger.Arm(full with { ReleaseByUtc = end.AddTicks(1) }, fixture.Time));
        Assert.Throws<InvalidOperationException>(() =>
            ledger.Arm(full with { Reserve = full.Reserve with { Seconds = 171001 } }, fixture.Time));
        ledger.Arm(full, fixture.Time);
        Assert.IsGreaterThan(13.824m, Reserved(ledger));
        Assert.IsLessThan(30m, Reserved(ledger));
    }

    [TestMethod]
    public void LostAttemptRemainsChargedUntilAndAfterIndependentRelease()
    {
        using var fixture = new RegionalFixture();
        var permit = fixture.Permit();
        decimal previous;
        using (var ledger = fixture.Open(true))
        {
            ledger.Arm(permit, fixture.Time);
            Assert.Throws<InvalidOperationException>(() => ledger.Claim(1, Guid.NewGuid(), fixture.Time));
            ledger.Claim(1, permit.Nonce, fixture.Time);
            previous = Reserved(ledger);
        }

        using var reopened = fixture.Open();
        fixture.Time.Now = permit.StopUtc.AddSeconds(1);
        Assert.Throws<InvalidOperationException>(() => reopened.Arm(fixture.Permit(2), fixture.Time));
        fixture.Time.Now = permit.ReleaseByUtc;
        var retry = fixture.Permit(2);
        Assert.Throws<InvalidOperationException>(() =>
            reopened.Arm(retry with { ReleasedNonce = null }, fixture.Time));
        Assert.Throws<InvalidOperationException>(() =>
            reopened.Arm(retry with { ReleasedNonce = Guid.NewGuid() }, fixture.Time));
        Assert.Throws<InvalidOperationException>(() =>
            reopened.Arm(retry with { Nonce = permit.Nonce }, fixture.Time));
        Assert.AreEqual(previous, Reserved(reopened));
        reopened.Arm(retry, fixture.Time);
        var expected = fixture.Plan.Preflight.Plus(permit.Reserve).Plus(retry.Reserve);
        Assert.AreEqual(fixture.Plan.ReservedEuro(expected), Reserved(reopened));
        Assert.Throws<InvalidOperationException>(() => reopened.Claim(2, permit.Nonce, fixture.Time));
        fixture.Time.Now = retry.StopUtc;
        Assert.Throws<InvalidOperationException>(() => reopened.Claim(2, retry.Nonce, fixture.Time));
    }

    [TestMethod]
    public void RefusesAnUnexpectedJournalModeWithoutConvertingIt()
    {
        using var fixture = new RegionalFixture();
        using (var ledger = fixture.Open(true)) { _ = ledger.Status(); }
        using var database = new SqliteConnection($"Data Source={fixture.Database};Pooling=false");
        database.Open();
        using var command = database.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL";
        Assert.AreEqual("wal", command.ExecuteScalar());
        Assert.Throws<InvalidDataException>(() => fixture.Open());
        command.CommandText = "PRAGMA journal_mode";
        Assert.AreEqual("wal", command.ExecuteScalar());
    }

    private static decimal Reserved(RegionalLedger ledger) =>
        JsonSerializer.Deserialize<JsonElement>(ledger.Status()).GetProperty("ReservedEuro").GetDecimal();
}
