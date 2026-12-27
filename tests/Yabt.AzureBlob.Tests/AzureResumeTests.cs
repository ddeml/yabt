using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yabt.AzureBlob.Implementation;
using Yabt.Core.Abstractions;
using Yabt.Core.Models;
using Yabt.Metadata;
using Yabt.Sync;
using Yabt.Tests;

namespace Yabt.AzureBlob.Tests;

[TestClass]
public sealed class AzureResumeTests
{
    private readonly DirectoryInfo _source = Directory.CreateTempSubdirectory();
    private const string ArchiveId = "recovery-test";

    [TestCleanup]
    public void CleanUp() => _source.Delete(recursive: true);

    [TestMethod]
    public async Task LostProgressAndInvalidManifestReuseCommittedVersionsButAlwaysReadTheCurrentSource()
    {
        await using var target = new AzureBlobProtocolFixture(0) { BareListVersions = true };
        var file = Path.Combine(_source.FullName, "first");
        await File.WriteAllTextAsync(file, "before");
        var timestamp = File.GetLastWriteTimeUtc(file);
        await File.WriteAllTextAsync(Path.Combine(_source.FullName, "second"), "second");
        target.Intercept = request => request.Method == "PUT" && IsKey(request, "second") ?
            AzureBlobProtocolFixture.Error(403, "Interrupted") : null;
        await Assert.ThrowsAsync<Exception>(() => RunAsync(target));
        Assert.AreEqual("before", target.GetContent("first"));
        Assert.IsNull(target.GetContent(ArchiveChangeManifest.BrotliFileName));
        Assert.IsTrue(target.Keys.Any(key => key.EndsWith("/root.json", StringComparison.Ordinal)));
        target.Intercept = null;

        var count = target.Server.Requests.Count;
        var resumed = await RunAsync(target);
        Assert.IsTrue(resumed.Completed, resumed.Message);
        Assert.AreEqual(1, resumed.UnchangedCount);
        Assert.AreEqual(1, resumed.NewCount);
        Assert.IsFalse(target.Server.Requests.Skip(count).Any(r => IsKey(r, "first")));
        Assert.AreEqual((0L, 0L), target.Ledger!.Read());

        File.SetLastWriteTimeUtc(file, timestamp.AddMinutes(2));
        var touched = await RunAsync(target);
        Assert.AreEqual(2, touched.UnchangedCount);
        await File.WriteAllTextAsync(file, "edited");
        File.SetLastWriteTimeUtc(file, timestamp.AddMinutes(2));
        var changed = await RunAsync(target);
        Assert.AreEqual(1, changed.ChangedCount);
        Assert.AreEqual("edited", target.GetContent("first"));
        Assert.AreEqual("before", target.GetContent(target.Keys.Single(
            k => k.StartsWith(".yabt-hist/", StringComparison.Ordinal) && k.EndsWith("/first", StringComparison.Ordinal))));
        Assert.AreEqual((0L, 0L), target.Ledger.Read());
    }

    [TestMethod]
    public async Task ChangedVersionUsesOneConditionalReadAndBudgetFailurePreservesUnrelatedWork()
    {
        await using var target = new AzureBlobProtocolFixture(4) { BareListVersions = true };
        await File.WriteAllTextAsync(Path.Combine(_source.FullName, "input"), "file");
        await File.WriteAllTextAsync(Path.Combine(_source.FullName, "other"), "data");
        Assert.IsTrue((await RunAsync(target)).Completed);
        target.SetContent("input", "same");
        var result = await RunAsync(target);
        Assert.AreEqual(1, result.ChangedCount);
        Assert.AreEqual("file", target.GetContent("input"));
        var get = target.Server.Requests.Single(r => r.Method == "GET" && IsKey(r, "input"));
        Assert.IsTrue(get.Headers["If-Match"].StartsWith("\"version-", StringComparison.Ordinal));
        Assert.AreEqual((4L, 1L), target.Ledger!.Read());

        target.SetContent("input", "edit");
        target.SetContent("unrelated", "retain");
        await File.WriteAllTextAsync(Path.Combine(_source.FullName, "zzz"), "pending");
        var failure = await Assert.ThrowsAsync<Exception>(() => RunAsync(target));
        StringAssert.Contains(failure.ToString(), "download limit");
        Assert.AreEqual("pending", target.GetContent("zzz"));
        Assert.AreEqual("retain", target.GetContent("unrelated"));
        Assert.AreEqual("edit", target.GetContent("input"));
        Assert.IsNull(target.GetContent(ArchiveChangeManifest.BrotliFileName));
        Assert.AreEqual((4L, 1L), target.Ledger.Read());
    }

    [TestMethod]
    public async Task HiddenEmptyMarkerIsReusedAndHistorizedWhenTheFolderGainsContent()
    {
        await using var target = new AzureBlobProtocolFixture(0);
        var empty = _source.CreateSubdirectory("empty");
        Assert.IsTrue((await RunAsync(target)).Completed);
        Assert.AreEqual(1, (await RunAsync(target)).UnchangedCount);
        await File.WriteAllTextAsync(Path.Combine(empty.FullName, "added"), "file");
        Assert.IsTrue((await RunAsync(target)).Completed);
        Assert.IsNull(target.GetContent("empty/.yabt-empty"));
        Assert.AreEqual("file", target.GetContent("empty/added"));
        Assert.AreEqual((0L, 0L), target.Ledger!.Read());
    }

    [TestMethod]
    public async Task StagedCommitIsReusableWithoutReadingTheArchiveOrProbingItsProperties()
    {
        await using var target = new AzureBlobProtocolFixture(0) { BareListVersions = true };
        var file = Path.Combine(_source.FullName, "large");
        using (var stream = File.Create(file)) { stream.SetLength(8 * 1024 * 1024 + 1); }
        Assert.IsTrue((await RunAsync(target)).Completed);
        Assert.IsTrue(target.Server.Requests.Any(r => r.Method == "PUT" && r.Target.Contains("comp=blocklist")));
        var count = target.Server.Requests.Count;
        Assert.AreEqual(1, (await RunAsync(target)).UnchangedCount);
        Assert.IsFalse(target.Server.Requests.Skip(count).Any(r => IsKey(r, "large")));
        Assert.AreEqual((0L, 0L), target.Ledger!.Read());
    }

    [TestMethod]
    public async Task PartialZipUsesOneFreshProjectionAndDetectsPreservedMetadataEdit()
    {
        await using var target = new AzureBlobProtocolFixture(0);
        var folder = _source.CreateSubdirectory("package");
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, ".yabt-policy.json"), "{\"format\":\"zip\"}");
        var file = Path.Combine(folder.FullName, "item");
        await File.WriteAllTextAsync(file, "same");
        var timestamp = File.GetLastWriteTimeUtc(file);
        var puts = 0;
        target.Intercept = request => request.Method == "PUT" && request.Target.Contains("/scope/package.") &&
            !request.Target.Contains("comp=block&", StringComparison.Ordinal) &&
            ++puts == 2 ? AzureBlobProtocolFixture.Error(403, "Interrupted") : null;
        await Assert.ThrowsAsync<Exception>(() => RunAsync(target));
        Assert.AreEqual(2, puts);
        Assert.HasCount(1, target.Keys.Where(k => k.StartsWith("package.", StringComparison.Ordinal)).ToArray(),
            string.Join(" ", target.Server.Requests.Where(r => r.Method == "PUT").Select(r => r.Target)));
        target.Intercept = null;
        var resumed = await RunAsync(target);
        Assert.AreEqual(1, resumed.UnchangedCount, resumed.Message + " " + string.Join(" ", target.Keys));
        Assert.AreEqual(1, resumed.NewCount);
        await File.WriteAllTextAsync(file, "edit");
        File.SetLastWriteTimeUtc(file, timestamp);
        var changed = await RunAsync(target);
        Assert.IsTrue(changed.ChangedCount + changed.NewCount > 0);
        Assert.IsTrue((await RunAsync(target, verify: true)).Completed);
        Assert.AreEqual((0L, 0L), target.Ledger!.Read());
    }

    [TestMethod]
    public async Task DryRunUsesReceiptsWithoutPublishingAndRequiredBudgetFailsClosed()
    {
        await using var target = new AzureBlobProtocolFixture(0);
        await File.WriteAllTextAsync(Path.Combine(_source.FullName, "input"), "file");
        Assert.IsTrue((await RunAsync(target)).Completed);
        var count = target.Server.Requests.Count;
        var dry = await RunAsync(target, dryRun: true);
        Assert.AreEqual(1, dry.UnchangedCount);
        Assert.IsFalse(target.Server.Requests.Skip(count).Any(r => r.Method is "PUT" or "DELETE" || IsKey(r, "input")));
        await using var unbounded = new AzureBlobProtocolFixture();
        await Assert.ThrowsAsync<YabtAzureBlobException>(() =>
            RunAsync(unbounded, new() { RequireComparisonDownloadBudget = true }));
        Assert.IsEmpty(unbounded.Server.Requests);
    }

    [TestMethod]
    public async Task FullVerifyBypassesRecoveryAndDoesNotMutateReceipts()
    {
        await using var target = new AzureBlobProtocolFixture(0);
        await File.WriteAllTextAsync(Path.Combine(_source.FullName, "input"), "file");
        Assert.IsTrue((await RunAsync(target)).Completed);
        var count = target.Server.Requests.Count;
        Assert.IsTrue((await RunAsync(target, verify: true)).Completed);
        var requests = target.Server.Requests.Skip(count).ToArray();
        Assert.IsTrue(requests.Any(r => r.Method == "GET" && IsKey(r, "input")));
        Assert.IsFalse(requests.Any(r => r.Method is "PUT" or "DELETE" || r.Target.Contains("recovery-v1")));
        Assert.AreEqual((0L, 0L), target.Ledger!.Read());
    }

    [TestMethod]
    public async Task VersionRaceDuringHistoryMoveRetainsTheConcurrentWriter()
    {
        await using var target = new AzureBlobProtocolFixture(0);
        await File.WriteAllTextAsync(Path.Combine(_source.FullName, "input"), "file");
        Assert.IsTrue((await RunAsync(target)).Completed);
        await File.WriteAllTextAsync(Path.Combine(_source.FullName, "input"), "edit");
        target.Intercept = request =>
        {
            if (request.Method == "HEAD" && IsKey(request, "input")) { target.SetContent("input", "race"); }
            return null;
        };
        var failure = await Assert.ThrowsAsync<Exception>(() => RunAsync(target));
        StringAssert.Contains(failure.ToString(), "changed since");
        Assert.AreEqual("race", target.GetContent("input"));
        Assert.IsNull(target.GetContent(ArchiveChangeManifest.BrotliFileName));
    }

    [TestMethod]
    public async Task SignedRegionalImportChecksScopeAndCurrentVersionBeforeReuse()
    {
        await using var target = new AzureBlobProtocolFixture(0);
        await File.WriteAllTextAsync(Path.Combine(_source.FullName, "input"), "file");
        target.SetContent("input", "file");
        var options = await WriteInventoryAsync(target);
        var result = await RunAsync(target, options);
        Assert.AreEqual(1, result.UnchangedCount);
        Assert.AreEqual(1, (await RunAsync(target)).UnchangedCount);
        Assert.AreEqual((0L, 0L), target.Ledger!.Read());
        target.SetContent("input", "edit");
        var failure = await Assert.ThrowsAsync<Exception>(() => RunAsync(target, options));
        StringAssert.Contains(failure.ToString(), "download limit");
        Assert.AreEqual("edit", target.GetContent("input"));
    }

    [TestMethod]
    [DataRow("wrong-key")]
    [DataRow("truncated")]
    [DataRow("duplicate")]
    [DataRow("scope")]
    [DataRow("sample")]
    [DataRow("extra")]
    public async Task BadInventoryCannotAuthorizeReadsOrWrites(string condition)
    {
        await using var target = new AzureBlobProtocolFixture(0);
        target.SetContent("input", "file");
        var options = await WriteInventoryAsync(target, condition);
        await Assert.ThrowsAsync<InvalidDataException>(() => RunAsync(target, options));
        Assert.IsEmpty(target.Server.Requests);
    }

    private static async Task<YabtSyncOptions> WriteInventoryAsync(AzureBlobProtocolFixture target, string? condition = null)
    {
        var path = Path.Combine(target.ProgressDirectory.FullName, "regional.ndjson");
        var key = RandomNumberGenerator.GetBytes(32);
        var run = Guid.NewGuid();
        var header = JsonSerializer.Serialize(new
        {
            Schema = "yabt.regional.v1", RunId = run.ToString("D"), StoreIdentity = target.Store.OperationIdentity,
            ArchiveId = condition == "scope" ? "different" : ArchiveId, LivePrefix = "",
            Stage = condition == "sample" ? "sample" : "full",
        });
        var row = JsonSerializer.Serialize(new
        {
            Key = "input", Version = "\"version-1\"", Length = 4,
            Sha256 = Convert.ToHexString(SHA256.HashData("file"u8)), ContentHash = ArchiveHash.Compute("file"u8),
        });
        var text = $"{header}\n{row}\n";
        if (condition == "duplicate") { text += row + "\n"; }
        var signature = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text + "1\n4\n"));
        text += JsonSerializer.Serialize(new { Count = 1, Bytes = 4, Mac = Convert.ToHexString(signature) }) + "\n";
        if (condition == "truncated") { text = text[..^1]; }
        if (condition == "extra") { text += row + "\n"; }
        if (condition == "wrong-key") { key[0] ^= 1; }
        await File.WriteAllTextAsync(path, text);
        await File.WriteAllBytesAsync(path + ".key", key);
        return new()
        {
            RegionalInventoryKeyPath = path + ".key", RegionalInventoryRunId = run, RegionalInventoryPath = path,
            ProgressEnabled = false,
        };
    }

    private async Task<SyncRunResult> RunAsync
    (
        AzureBlobProtocolFixture target, YabtSyncOptions? options = null, bool verify = false, bool dryRun = false
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddYabtFileSystemObjectStore();
        services.AddYabtMirrorFormatHandler();
        services.AddYabtZipFormatHandler();
        services.AddYabtMetadata();
        services.AddYabtSync();
        services.AddSingleton<IBackupRootStoreResolver>(new Resolver(target.Store));
        services.AddSingleton<IOptionsMonitor<YabtSyncOptions>>
        (
            new TestOptionsMonitor<YabtSyncOptions>(options ?? new() { ProgressEnabled = false })
        );
        await using var provider = services.BuildServiceProvider();
        var path = Path.Combine(_source.FullName, BackupRootFileNames.Primary);
        if (!File.Exists(path))
        {
            var descriptor = new BackupRootDescriptor
            (
                BackupRootDescriptor.ExpectedDocumentType, BackupRootDescriptor.ExpectedSchemaVersion,
                ArchiveId, DateTimeOffset.UtcNow, ArchiveLayout.Default, [new("archive", "azureBlob")]
            );
            await using var content = File.Create(path);
            await provider.GetRequiredService<IBackupRootSerializer>().WriteAsync(descriptor, content);
        }
        var sync = provider.GetRequiredService<IArchiveSynchronizer>();
        return verify ? await sync.VerifyAsync(new(_source.FullName, ByteForByte: true)) :
            await sync.BackupAsync(new(_source.FullName, DryRun: dryRun));
    }

    private static bool IsKey(HttpTestRequest request, string key) =>
        request.Target.Split('?')[0].EndsWith("/scope/" + key, StringComparison.Ordinal);

    private sealed class Resolver(IObjectStore _store) : IBackupRootStoreResolver
    {
        public string StoreKind => "azureBlob";
        public IObjectStore ResolveStore(BackupRootStore store, string descriptorRootPath) => _store;
    }
}
