using System.Diagnostics;
using System.Text.Json;
using Yabt.RegionalValidation.Implementation;

namespace Yabt.RegionalValidation.Tests;

[TestClass]
public sealed class RegionalVolumeTests
{
    [TestMethod]
    public async Task ProbeKillsWriterAndRecoversCommittedMarkerWithoutClaimingDeploymentProof()
    {
        var (exit, output) = await InvokeProbeAsync();
        Assert.AreEqual(0, exit, output);
        var result = JsonSerializer.Deserialize<JsonElement>(output);
        Assert.AreEqual("sqlite-process-crash", result.GetProperty("Probe").GetString());
        Assert.AreEqual("delete", result.GetProperty("Journal").GetString());
        Assert.AreEqual("extra", result.GetProperty("Synchronous").GetString());
        Assert.IsTrue(result.GetProperty("CrossProcessLocks").GetBoolean());
        Assert.IsGreaterThan(512L, result.GetProperty("RollbackJournalBytes").GetInt64());
        Assert.IsTrue(result.GetProperty("RollbackAndReopen").GetBoolean());
        Assert.AreEqual("ok", result.GetProperty("IntegrityCheck").GetString());
        Assert.IsFalse(result.GetProperty("PowerLossVerified").GetBoolean());
        Assert.IsFalse(result.GetProperty("CrossHostVerified").GetBoolean());
        Assert.IsFalse(result.GetProperty("AntiRollbackVerified").GetBoolean());
    }

    [TestMethod]
    public async Task ProbeRefusesACallerSuppliedDatabasePath()
    {
        var (exit, output) = await InvokeProbeAsync(passExistingLedger: true);
        Assert.AreEqual(2, exit);
        Assert.DoesNotContain("sqlite-process-crash", output);
        Assert.DoesNotContain("ledger.db", output);
    }

    [TestMethod]
    public async Task ProbeFailsClosedWhenTheTemporaryVolumeCannotBeOpened()
    {
        var (exit, output) = await InvokeProbeAsync(unavailableVolume: true);
        Assert.AreEqual(1, exit);
        Assert.Contains("Volume probe failed", output);
        Assert.DoesNotContain("sqlite-process-crash", output);
        Assert.DoesNotContain("ledger.db", output);
    }

    private static async Task<(int Exit, string Output)> InvokeProbeAsync
    (
        bool passExistingLedger = false,
        bool unavailableVolume = false
    )
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var ledger = Path.Combine(folder.FullName, "ledger.db");
            await File.WriteAllTextAsync(ledger, "unrelated");
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { typeof(RegionalVolumeProbe).Assembly.Location, "probe-volume" },
            };
            if (passExistingLedger) { start.ArgumentList.Add(ledger); }
            var temp = unavailableVolume ? ledger : folder.FullName;
            start.Environment["TMPDIR"] = start.Environment["TEMP"] = start.Environment["TMP"] = temp;
            using var process = Process.Start(start) ?? throw new InvalidOperationException();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                Assert.AreEqual("unrelated", await File.ReadAllTextAsync(ledger, timeout.Token));
                Assert.IsEmpty(folder.EnumerateDirectories("yabt-volume-*"));
                return (process.ExitCode, await output + await error);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
        }
        finally { folder.Delete(recursive: true); }
    }
}
