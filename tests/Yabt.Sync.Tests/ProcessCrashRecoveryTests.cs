using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Yabt.Core.Models;
using Yabt.Metadata;
using Yabt.Sync.Tests.Implementation;

namespace Yabt.Sync.Tests;

[TestClass]
public sealed class ProcessCrashRecoveryTests
{
    [TestMethod]
    public async Task RecoveryPointSurvivesProcessTerminationBetweenHistoryMoveAndReplacement()
    {
        const string scenario = "backup-history";
        const string payload = "live/" + BackupCrashRecoveryScenario.PayloadPath;
        const string original = "first committed content";
        const string replacement = "updated again during downtime";
        using var fixture = await CrashRecoveryFixture.CreateAsync(recoveryPoints: true);
        var token = Guid.NewGuid().ToString("N");
        await File.WriteAllTextAsync(Path.Combine(fixture.RootPath, "worker-token"), token);
        await fixture.WriteSourceAsync(payload, original);
        await fixture.WriteSourceAsync("live/keep.txt", "shared");
        var baseline = await fixture.BackupAsync();
        Assert.IsTrue(baseline.Completed, baseline.Message);
        Assert.IsNotNull(baseline.PointId);

        await fixture.WriteSourceAsync(payload, "never committed");
        await CrashRecoveryProcess.KillAtGateAsync(fixture, scenario, token);

        var live = CrashRecoveryFixture.PathFor(fixture.ArchiveRoot, payload);
        var marker = Path.Combine(fixture.ArchiveRoot, ArchiveChangeManifest.InvalidationMarkerFileName);
        Assert.IsFalse(File.Exists(Path.Combine(fixture.RootPath, "crash-finally")));
        Assert.IsTrue(File.Exists(marker));
        Assert.IsFalse(File.Exists(live));
        var occurrence = Directory.EnumerateDirectories(Path.Combine(fixture.ArchiveRoot, "hist")).Single();
        CrashRecoveryFixture.AssertText(occurrence, BackupCrashRecoveryScenario.PayloadPath, original);
        await Assert.ThrowsExactlyAsync<YabtSyncException>(() => fixture.RestoreAsync());
        var interrupted = await ListAsync();
        CollectionAssert.AreEqual(new[] { baseline.PointId }, interrupted);
        await AssertRestoredAsync(baseline.PointId, "during-gap", original);
        Assert.IsTrue(File.Exists(marker));
        Assert.IsFalse(File.Exists(live));

        await fixture.WriteSourceAsync(payload, replacement);
        var resumed = await CrashRecoveryProcess.ResumeAsync(fixture, scenario, token);
        Assert.AreEqual(1, resumed.GetProperty("progressResumedCount").GetInt32());
        Assert.IsFalse(File.Exists(marker));
        CrashRecoveryFixture.AssertText(fixture.ArchiveRoot, payload, replacement);
        CrashRecoveryFixture.AssertText(occurrence, BackupCrashRecoveryScenario.PayloadPath, original);
        var completed = await ListAsync();
        Assert.HasCount(2, completed);
        var next = completed.Single(id => id != baseline.PointId);
        await AssertRestoredAsync(baseline.PointId, "old-after-resume", original);
        await AssertRestoredAsync(next, "new-after-resume", replacement);

        async Task<string[]> ListAsync()
        {
            await using var services = fixture.CreateServices();
            var catalog = services.GetRequiredService<IRecoveryPointCatalog>();
            return await catalog.ListAsync(fixture.SourceRoot).Select(info => info.Id).ToArrayAsync();
        }

        async Task AssertRestoredAsync(string id, string folder, string expected)
        {
            var destination = Path.Combine(fixture.RootPath, folder);
            await using var services = fixture.CreateServices();
            var restored = await services.GetRequiredService<IArchiveSynchronizer>().RestoreAsync
            (
                new(fixture.SourceRoot, DestinationRoot: destination, PointId: id)
            );
            Assert.IsTrue(restored.Completed, restored.Message);
            Assert.AreEqual(id, restored.PointId);
            CrashRecoveryFixture.AssertText(destination, payload, expected);
            CrashRecoveryFixture.AssertText(destination, "live/keep.txt", "shared");
        }
    }

    [TestMethod]
    public async Task CrashAfterHistoryMoveRejectsIncompleteArchiveAndPreservesAnInterveningWrite()
    {
        const string scenario = "backup-history";
        const string payload = BackupCrashRecoveryScenario.PayloadPath;
        const string otherWriter = "a different writer filled the live path during downtime";
        using var fixture = await CrashRecoveryFixture.CreateAsync();
        var token = Guid.NewGuid().ToString("N");
        await File.WriteAllTextAsync(Path.Combine(fixture.RootPath, "worker-token"), token);
        await BackupCrashRecoveryScenario.PrepareAsync(fixture, scenario);
        await CrashRecoveryProcess.KillAtGateAsync(fixture, scenario, token);

        BackupCrashRecoveryScenario.AssertInterrupted(fixture, scenario);
        var originalPath = HistoricalOccurrences().Single();
        var original = await File.ReadAllBytesAsync(originalPath);
        await using (var services = fixture.CreateServices())
        {
            var synchronizer = services.GetRequiredService<IArchiveSynchronizer>();
            await Assert.ThrowsExactlyAsync<YabtSyncException>(() => synchronizer.VerifyAsync(new(fixture.SourceRoot)));
            var full = await synchronizer.VerifyAsync(new(fixture.SourceRoot, ByteForByte: true));
            Assert.IsFalse(full.Completed, "The replacement is absent from the live tree.");
            Assert.AreEqual(1, full.NewCount);
            Assert.AreEqual(1, full.ExtraCount, "Unrelated cleanup must wait for successful replacement.");
            await Assert.ThrowsExactlyAsync<YabtSyncException>(() => fixture.RestoreAsync());
        }
        BackupCrashRecoveryScenario.AssertInterrupted(fixture, scenario);

        // The interrupted process is gone. Recovery must rediscover the current
        // destination and preserve the new occupant before writing the source.
        await File.WriteAllTextAsync(CrashRecoveryFixture.PathFor(fixture.ArchiveRoot, payload), otherWriter);
        await CrashRecoveryProcess.ResumeAsync(fixture, scenario, token);
        await BackupCrashRecoveryScenario.AssertRecoveredAsync(fixture, scenario);
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(originalPath));
        var laterPath = HistoricalOccurrences().Single(path => path != originalPath);
        Assert.AreEqual(otherWriter, await File.ReadAllTextAsync(laterPath));

        IEnumerable<string> HistoricalOccurrences() =>
            Directory.EnumerateDirectories(Path.Combine(fixture.ArchiveRoot, ArchiveLayout.Default.HistPrefix))
                .Select(root => CrashRecoveryFixture.PathFor(root, payload))
                .Where(File.Exists);
    }

    [TestMethod]
    [DataRow("backup-history")]
    [DataRow("backup-commit")]
    [DataRow("backup-package")]
    [DataRow("backup-finalization")]
    [DataRow("restore-history")]
    [DataRow("restore-commit")]
    [DataRow("restore-finalization")]
    public async Task FreshProcessRecoversAfterForcedTermination(string scenario)
    {
        var workerRoot = Environment.GetEnvironmentVariable(CrashRecoveryProcess.RootVariable);
        if (workerRoot is not null)
        {
            // vstest selects the method, including every data row. Only the
            // explicitly selected row runs in the child; none launch children.
            if (Environment.GetEnvironmentVariable(CrashRecoveryProcess.ScenarioVariable) != scenario) { return; }
            await RunWorkerAsync(workerRoot, scenario);
            return;
        }

        using var fixture = await CrashRecoveryFixture.CreateAsync();
        var operationToken = Guid.NewGuid().ToString("N");
        await File.WriteAllTextAsync(Path.Combine(fixture.RootPath, "worker-token"), operationToken);
        var backup = scenario.StartsWith("backup-", StringComparison.Ordinal);
        if (backup) { await BackupCrashRecoveryScenario.PrepareAsync(fixture, scenario); }
        else { await RestoreCrashRecoveryScenario.PrepareAsync(fixture, scenario); }

        var crashedProcess = await CrashRecoveryProcess.KillAtGateAsync(fixture, scenario, operationToken);

        Assert.IsFalse(File.Exists(Path.Combine(fixture.RootPath, "crash-finally")), "The killed worker must not unwind.");
        Assert.HasCount(1, Directory.GetFiles(fixture.ProgressDirectory, "*.sqlite"), "The interrupted journal must survive.");
        if (backup)
        {
            BackupCrashRecoveryScenario.AssertInterrupted(fixture, scenario);
            if (scenario == "backup-finalization")
            {
                await using var services = fixture.CreateServices();
                var synchronizer = services.GetRequiredService<IArchiveSynchronizer>();
                var check = await synchronizer.VerifyAsync(new(fixture.SourceRoot, ByteForByte: true));
                Assert.AreEqual(0, check.NewCount + check.ChangedCount + check.ExtraCount);
                Assert.IsTrue(check.UnchangedCount > 0);
                Assert.IsFalse(check.Completed, "Matching payloads cannot certify an interrupted manifest publication.");
                StringAssert.Contains(check.Message, "unfinished backup");
            }
            await BackupCrashRecoveryScenario.ChangeDuringDowntimeAsync(fixture, scenario);
        }
        else { RestoreCrashRecoveryScenario.AssertInterrupted(fixture, scenario); }

        var resumed = await CrashRecoveryProcess.ResumeAsync(fixture, scenario, operationToken);

        Assert.IsTrue
        (
            crashedProcess.ProcessId != resumed.GetProperty("processId").GetInt32() ||
            crashedProcess.StartTicks != resumed.GetProperty("processStartTicks").GetInt64(),
            "Recovery must run in a fresh process, allowing for OS process-ID reuse."
        );
        Assert.AreEqual(1, resumed.GetProperty("progressResumedCount").GetInt32());
        Assert.AreEqual(0, resumed.GetProperty("progressUnavailableCount").GetInt32());
        Assert.AreEqual(0, resumed.GetProperty("progressCleanupFailedCount").GetInt32());
        Assert.IsTrue(File.Exists(Path.Combine(fixture.RootPath, "resume-finally")));
        Assert.IsFalse(Directory.EnumerateFiles(fixture.ProgressDirectory, "*.sqlite").Any());
        if (backup) { await BackupCrashRecoveryScenario.AssertRecoveredAsync(fixture, scenario); }
        else { await RestoreCrashRecoveryScenario.AssertRecoveredAsync(fixture, scenario); }
    }

    private static async Task RunWorkerAsync(string rootPath, string scenario)
    {
        Assert.IsTrue(Path.IsPathFullyQualified(rootPath));
        var token = Environment.GetEnvironmentVariable(CrashRecoveryProcess.TokenVariable);
        Assert.IsNotNull(token);
        Assert.AreEqual(token, await File.ReadAllTextAsync(Path.Combine(rootPath, "worker-token")));
        var phase = Environment.GetEnvironmentVariable(CrashRecoveryProcess.PhaseVariable);
        Assert.IsTrue(phase is "crash" or "resume");
        var fixture = new CrashRecoveryFixture(rootPath);
        var observer = new CrashRecoveryGate(rootPath, scenario, armed: phase == "crash");
        using var currentProcess = Process.GetCurrentProcess();
        try
        {
            var result = scenario.StartsWith("backup-", StringComparison.Ordinal) ?
                await fixture.BackupAsync(observer) : await fixture.RestoreAsync(observer);
            Assert.AreEqual("resume", phase, "The armed worker returned without reaching its requested boundary.");
            Assert.IsTrue(result.Completed, result.Message);
            Assert.AreEqual(0, result.FailedCount);
            await File.WriteAllTextAsync
            (
                Path.Combine(rootPath, "resume-completed.json"),
                JsonSerializer.Serialize(new
                {
                    scenario,
                    token,
                    processId = Environment.ProcessId,
                    processStartTicks = currentProcess.StartTime.ToUniversalTime().Ticks,
                    progressResumedCount = observer.ProgressResumedCount,
                    progressUnavailableCount = observer.ProgressUnavailableCount,
                    progressCleanupFailedCount = observer.ProgressCleanupFailedCount,
                })
            );
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(rootPath, phase + "-finally"), "managed unwinding occurred");
        }
    }
}
