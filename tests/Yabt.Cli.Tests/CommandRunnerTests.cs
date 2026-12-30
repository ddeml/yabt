using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Yabt.Cli.Implementation;
using Yabt.Metadata;
using Yabt.Sync;

namespace Yabt.Cli.Tests;

[TestClass]
[DoNotParallelize]
public sealed class CommandRunnerTests
{
    [TestMethod]
    public async Task PointsListsCompletedIdsWithUtcTimesAndLargeObjectCounts()
    {
        var catalog = new CapturingRecoveryPointCatalog();
        var (exitCode, output) = await RunAsync
        (
            ["points", "descriptor", "--target-store-id", "nas"],
            catalog: catalog
        );

        Assert.AreEqual(0, exitCode);
        Assert.AreEqual("descriptor", catalog.SourceRoot);
        Assert.AreEqual("nas", catalog.TargetStoreId);
        StringAssert.Contains(output, "previous\t1970-01-01T00:00:00.0000000Z\t0");
        StringAssert.Contains(output, "latest\t1970-01-01T01:00:00.0000000Z\t3000000000");
    }

    [TestMethod]
    public async Task RestoreDispatchesSelectedPointAlongsideExistingOptions()
    {
        var synchronizer = new CapturingArchiveSynchronizer();
        var (exitCode, output) = await RunAsync
        (
            [
                "restore", "descriptor", "--point", "previous", "--target-store-id", "nas",
                "--destination-root", "destination", "--replace-root-descriptor", "--dry-run",
            ],
            synchronizer
        );

        Assert.AreEqual(0, exitCode);
        Assert.AreEqual
        (
            new SyncRunRequest
            (
                "descriptor",
                DryRun: true,
                TargetStoreId: "nas",
                DestinationRoot: "destination",
                ReplaceRootDescriptor: true,
                PointId: "previous"
            ),
            synchronizer.RestoreRequest
        );
        StringAssert.Contains(output, "Selected recovery point previous");
    }

    [TestMethod]
    public async Task RestoreWithoutPointKeepsLiveSelection()
    {
        var synchronizer = new CapturingArchiveSynchronizer();
        var (exitCode, output) = await RunAsync
        (
            ["restore", "descriptor", "--destination-root", "destination"],
            synchronizer
        );

        Assert.AreEqual(0, exitCode);
        Assert.IsNotNull(synchronizer.RestoreRequest);
        Assert.IsNull(synchronizer.RestoreRequest.PointId);
        Assert.IsFalse(output.Contains("recovery point", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(new string[] { "--point" })]
    [DataRow(new string[] { "--point", " " })]
    [DataRow(new string[] { "--point", "first", "--point", "second" })]
    public async Task AmbiguousPointNeverFallsBackToLiveRestore(string[] arguments)
    {
        var synchronizer = new CapturingArchiveSynchronizer();
        var (exitCode, _) = await RunAsync
        (
            ["restore", "descriptor", "--destination-root", "destination", .. arguments],
            synchronizer
        );

        Assert.AreNotEqual(0, exitCode);
        Assert.IsNull(synchronizer.RestoreRequest);
    }

    [TestMethod]
    public async Task BackupReportsPublishedIdAndRejectsPointSelection()
    {
        var synchronizer = new CapturingArchiveSynchronizer();
        var (exitCode, output) = await RunAsync(["backup", "descriptor"], synchronizer);
        Assert.AreEqual(0, exitCode);
        StringAssert.Contains(output, "Published recovery point latest");

        var (invalidExitCode, _) = await RunAsync
        (
            ["backup", "descriptor", "--point", "previous"],
            synchronizer
        );
        Assert.AreNotEqual(0, invalidExitCode);
    }

    private static async Task<(int ExitCode, string Output)> RunAsync
    (
        string[] args,
        IArchiveSynchronizer? synchronizer = null,
        IRecoveryPointCatalog? catalog = null,
        IRestorePathVerifier? verifier = null
    )
    {
        using var logFileStartup = LogFileStartup.Prepare(new(false, null));
        var runner = new CommandRunner
        (
            synchronizer ?? new CapturingArchiveSynchronizer(),
            verifier ?? new CapturingRestorePathVerifier(new(false, "unexpected verification")),
            new ThrowingHistoryDeduplicator(),
            catalog ?? new CapturingRecoveryPointCatalog(),
            NullLogger<CommandRunner>.Instance,
            logFileStartup,
            new LogFilePathGuard(new ThrowingBackupRootLocator())
        );
        using var output = new StringWriter();
        var originalOutput = Console.Out;
        try
        {
            Console.SetOut(output);
            return (await runner.RunAsync(args), output.ToString());
        }
        finally
        {
            Console.SetOut(originalOutput);
        }
    }

    [TestMethod]
    [DataRow(true, 0)]
    [DataRow(false, 1)]
    public async Task VerifyRestoreDispatchesPathsAndMapsResultToExitCode
    (
        bool identical,
        int expectedExitCode
    )
    {
        const string resultMessage = "verification result";
        var verifier = new CapturingRestorePathVerifier(new(
            identical,
            resultMessage));
        var (exitCode, output) = await RunAsync
        (
            [YabtCliCommandNames.VerifyRestore, "original", "--destination-root", "restored"],
            verifier: verifier
        );

        Assert.AreEqual(expectedExitCode, exitCode);
        Assert.IsNotNull(verifier.Request);
        Assert.AreEqual("original", verifier.Request.SourceRoot);
        Assert.AreEqual("restored", verifier.Request.RestoreRoot);
        StringAssert.Contains(output, resultMessage);
    }

    [TestMethod]
    public async Task VerifyRestoreRequiresDestinationRoot()
    {
        var verifier = new CapturingRestorePathVerifier(new(
            Identical: true,
            Message: "must not be returned"));
        var (exitCode, _) = await RunAsync
        (
            [YabtCliCommandNames.VerifyRestore, "original"],
            verifier: verifier
        );

        Assert.AreNotEqual(0, exitCode);
        Assert.IsNull(verifier.Request);
    }

    private sealed class CapturingRestorePathVerifier
    (
        RestorePathVerificationResult _result
    ) : IRestorePathVerifier
    {
        public RestorePathVerificationRequest? Request { get; private set; }

        public Task<RestorePathVerificationResult> VerifyAsync
        (
            RestorePathVerificationRequest request,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            Request = request;
            return Task.FromResult(_result);
        }
    }

    private sealed class CapturingRecoveryPointCatalog : IRecoveryPointCatalog
    {
        public string? SourceRoot { get; private set; }
        public string? TargetStoreId { get; private set; }

        public async IAsyncEnumerable<RecoveryPointInfo> ListAsync
        (
            string sourceRoot,
            string? targetStoreId = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default
        )
        {
            SourceRoot = sourceRoot;
            TargetStoreId = targetStoreId;
            yield return new("previous", DateTimeOffset.UnixEpoch, 0);
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return new("latest", DateTimeOffset.UnixEpoch.AddHours(1), 3_000_000_000);
        }
    }

    private sealed class CapturingArchiveSynchronizer : IArchiveSynchronizer
    {
        public SyncRunRequest? RestoreRequest { get; private set; }

        public Task<SyncRunResult> BackupAsync
        (
            SyncRunRequest request,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(new SyncRunResult(true, "backup", PointId: "latest"));

        public Task<SyncRunResult> SyncAsync
        (
            SyncRunRequest request,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException();

        public Task<SyncRunResult> RestoreAsync
        (
            SyncRunRequest request,
            CancellationToken cancellationToken = default
        )
        {
            RestoreRequest = request;
            return Task.FromResult(new SyncRunResult(true, "restore", PointId: request.PointId));
        }

        public Task<SyncRunResult> ScanAsync
        (
            SyncRunRequest request,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException();

        public Task<SyncRunResult> VerifyAsync
        (
            SyncRunRequest request,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException();

        public Task<SyncRunResult> PackAsync
        (
            SyncRunRequest request,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException();

        public Task<SyncRunResult> ReconcileAsync
        (
            SyncRunRequest request,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException();
    }

    private sealed class ThrowingHistoryDeduplicator : IHistoryDeduplicator
    {
        public Task<HistoryDeduplicationResult> DeduplicateAsync
        (
            HistoryDeduplicationRequest request,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException();
    }

    private sealed class ThrowingBackupRootLocator : IBackupRootLocator
    {
        public Task<BackupRootLocation> LocateRootAsync
        (
            string startPath,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException();
    }
}
