using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Yabt.Core.Models;
using Yabt.FileSystem;
using Yabt.Metadata;
using Yabt.Sync.Implementation;

namespace Yabt.Sync.Tests;

[TestClass]
public sealed class RecoveryPointCatalogTests
{
    [TestMethod]
    public async Task InitialDirectoryCreationAndLostCandidateAreSafeToRetry()
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.ArchivePath(PointFiles.BindingKey))!);
        fixture.Write("file", "before");
        var first = await fixture.BackupAsync();
        var file = fixture.ArchivePath("live/file");
        File.WriteAllText(file, "damage");
        File.SetLastWriteTimeUtc(file, DateTime.UnixEpoch.AddDays(10));
        var repaired = await fixture.BackupAsync();
        Assert.AreEqual("before", File.ReadAllText(file));
        Assert.AreEqual("before", File.ReadAllText(Path.Combine(await fixture.RestoreAsync(repaired, "ok"), "file")));
        File.WriteAllText(fixture.ArchivePath(PointFiles.Prefix + "/candidate.json"),
            JsonSerializer.Serialize(new string('F', 64)));
        var time = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, "broken");
        File.SetLastWriteTimeUtc(file, time);
        var retried = await fixture.BackupAsync();
        Assert.AreEqual("before", File.ReadAllText(file));
        CollectionAssert.AreEquivalent(new[] { first, repaired, retried }, await fixture.ListAsync());

        File.Delete(fixture.ArchivePath(PointFiles.BindingKey));
        File.Delete(fixture.ArchivePath(PointFiles.Prefix + "/candidate.json"));
        fixture.Configure(false);
        var dedup = fixture.Services.GetRequiredService<IHistoryDeduplicator>();
        await Assert.ThrowsAsync<YabtSyncException>(() => dedup.DeduplicateAsync(new(fixture.Source)));
        await Assert.ThrowsAsync<YabtSyncException>(() => fixture.Sync.BackupAsync(new(fixture.Source)));
    }

    [TestMethod]
    public async Task MultipleMetadataPagesSurviveAnInsertionAndAReadOnlyReplay()
    {
        using var fixture = new Fixture();
        for (var i = 0; i < 260; ++i) { fixture.Write($"data/f{i:000}", "same"); }
        var first = await fixture.BackupAsync();
        var pages = fixture.CountPages();
        Assert.IsGreaterThanOrEqualTo(4, pages);
        fixture.Write("data/another", "inserted");
        await fixture.BackupAsync();
        Assert.IsLessThan(pages * 2, fixture.CountPages());
        var restored = await fixture.RestoreAsync(first, "early");
        Assert.AreEqual(260, Directory.GetFiles(Path.Combine(restored, "data")).Length);
    }

    [TestMethod]
    public async Task GuardUnboundCatalogAndRejectWritingAnotherRestoreIntoAnEnrolledTarget()
    {
        using var fixture = new Fixture();
        fixture.Write("original", "retained");
        var protectedFolder = Directory.CreateDirectory(fixture.ArchivePath(".yabt-points/v1"));
        var unknown = Path.Combine(protectedFolder.FullName, "unknown");
        File.WriteAllText(unknown, "unexplained");
        await Assert.ThrowsAsync<YabtSyncException>(() => fixture.BackupAsync());
        Assert.AreEqual("unexplained", File.ReadAllText(unknown));
        protectedFolder.MoveTo(fixture.PathOf("aside"));
        var id = await fixture.BackupAsync();
        var copy = fixture.PathOf("other");
        Directory.CreateDirectory(copy);
        File.Copy(fixture.RootFile, Path.Combine(copy, BackupRootFileNames.Primary));
        var nestedArchive = fixture.PathOf("second");
        var config = File.ReadAllText(fixture.RootFile).Replace(
            JsonSerializer.Serialize(fixture.ArchivePath("")), JsonSerializer.Serialize(nestedArchive),
            StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(copy, BackupRootFileNames.Primary), config);
        Directory.CreateDirectory(Path.Combine(copy, "live"));
        File.WriteAllText(Path.Combine(copy, "live/replacement"), "other");
        File.Copy(fixture.PathOf("source/.yabt-policy.json"), Path.Combine(copy, ".yabt-policy.json"));
        var second = await fixture.Sync.BackupAsync(new(copy));
        Assert.IsTrue(second.Completed, second.Message);
        await Assert.ThrowsAsync<YabtSyncException>(() => fixture.Sync.RestoreAsync(new(copy,
            DestinationRoot: fixture.ArchivePath(""), ReplaceRootDescriptor: true, PointId: second.PointId)));
        CollectionAssert.AreEqual(new[] { id }, await fixture.ListAsync());
        Assert.IsTrue(File.Exists(fixture.ArchivePath("live/original")));
    }

    [TestMethod]
    public async Task EachPointRestoresItsCompleteTreeWithoutDependingOnTheCurrentSourceOrLiveManifest()
    {
        using var fixture = new Fixture();
        var original = File.ReadAllBytes(fixture.RootFile);
        fixture.Write("unchanged", "forever");
        fixture.Write("drop", "old");
        fixture.Write("before/name", "renamed");
        fixture.Write("item", "was a file");
        fixture.Write("tree/sub/doc", "folder content");
        Directory.CreateDirectory(fixture.SourcePath("tree/empty"));
        var first = await fixture.BackupAsync();

        File.Move(fixture.SourcePath("before/name"), fixture.SourcePath("after"));
        File.Delete(fixture.SourcePath("drop"));
        File.Delete(fixture.SourcePath("item"));
        fixture.Write("item/child", "now a folder");
        Directory.Move(fixture.SourcePath("tree"), fixture.SourcePath("relocated"));
        fixture.Write("tree", "now a file");
        File.AppendAllText(fixture.RootFile, "  ");
        var second = await fixture.BackupAsync();
        Assert.AreNotEqual(first, second);

        var pageCount = fixture.CountPages();
        var third = await fixture.BackupAsync();
        Assert.AreNotEqual(second, third);
        Assert.AreEqual(pageCount, fixture.CountPages(), "Unchanged pages should be shared.");
        CollectionAssert.AreEquivalent(new[] { first, second, third }, await fixture.ListAsync());

        Directory.Move(fixture.SourcePath(""), fixture.PathOf("offline"));
        File.WriteAllText(fixture.ArchivePath(ArchiveChangeManifest.InvalidationMarkerFileName), "{}");
        var before = fixture.ArchiveSnapshot();
        var a = await fixture.RestoreAsync(first, "one");
        Assert.AreEqual("forever", File.ReadAllText(Path.Combine(a, "unchanged")));
        Assert.AreEqual("old", File.ReadAllText(Path.Combine(a, "drop")));
        Assert.AreEqual("renamed", File.ReadAllText(Path.Combine(a, "before/name")));
        Assert.AreEqual("was a file", File.ReadAllText(Path.Combine(a, "item")));
        Assert.AreEqual("folder content", File.ReadAllText(Path.Combine(a, "tree/sub/doc")));
        Assert.IsTrue(Directory.Exists(Path.Combine(a, "tree/empty")));
        Assert.IsFalse(File.Exists(Path.Combine(a, "after")));
        CollectionAssert.AreEqual(original, File.ReadAllBytes(fixture.PathOf("one/.yabt-root.json")));

        var b = await fixture.RestoreAsync(second, "two");
        Assert.AreEqual("forever", File.ReadAllText(Path.Combine(b, "unchanged")));
        Assert.AreEqual("renamed", File.ReadAllText(Path.Combine(b, "after")));
        Assert.AreEqual("now a folder", File.ReadAllText(Path.Combine(b, "item/child")));
        Assert.AreEqual("now a file", File.ReadAllText(Path.Combine(b, "tree")));
        Assert.IsTrue(Directory.Exists(Path.Combine(b, "before")));
        Assert.IsFalse(File.Exists(Path.Combine(b, "drop")));
        Assert.IsFalse(File.Exists(Path.Combine(b, "before/name")));
        CollectionAssert.AreEqual(File.ReadAllBytes(fixture.RootFile), File.ReadAllBytes(fixture.PathOf("two/.yabt-root.json")));
        CollectionAssert.AreEqual(before, fixture.ArchiveSnapshot());
        await Assert.ThrowsAsync<YabtSyncException>(() => fixture.Sync.RestoreAsync(
            new(fixture.Source, DestinationRoot: fixture.PathOf("ordinary"))));
    }

    [TestMethod]
    [DataRow("zip")]
    [DataRow("mirror")]
    public async Task PointRetainsAllPackageRolesAndEmptyFoldersAfterAFormatChange(string initial)
    {
        using var fixture = new Fixture();
        fixture.Write("group/.yabt-policy.json", JsonSerializer.Serialize(new { format = initial }));
        fixture.Write("group/sub/file", "before");
        Directory.CreateDirectory(fixture.SourcePath("group/empty"));
        var first = await fixture.BackupAsync();
        fixture.Write("group/.yabt-policy.json", JsonSerializer.Serialize(new { format = initial == "zip" ? "mirror" : "zip" }));
        fixture.Write("group/sub/file", "after!");
        var second = await fixture.BackupAsync();
        foreach (var (id, name, content) in new[] { (first, "first", "before"), (second, "second", "after!") })
        {
            var restored = await fixture.RestoreAsync(id, name);
            Assert.AreEqual(content, File.ReadAllText(Path.Combine(restored, "group/sub/file")));
            Assert.IsTrue(Directory.Exists(Path.Combine(restored, "group/empty")));
        }
    }

    [TestMethod]
    public async Task OnlyVerifiedBaselineIsEnrolledAndMaintenanceCannotReclaimDependencies()
    {
        using var fixture = new Fixture();
        fixture.Configure(false);
        fixture.Write("file", "before");
        var previous = await fixture.Sync.BackupAsync(new(fixture.Source));
        Assert.IsTrue(previous.Completed);
        Assert.IsNull(previous.PointId);
        Assert.IsFalse(Directory.Exists(fixture.ArchivePath(".yabt-points")));
        var legacy = fixture.ArchivePath("hist/20210101T000000Z/file");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllText(legacy, "unowned");
        File.WriteAllText(fixture.ArchivePath("live/file"), "damage");
        fixture.Configure(true);
        var dryRun = await fixture.Sync.BackupAsync(new(fixture.Source, DryRun: true));
        Assert.IsNull(dryRun.PointId);
        Assert.IsFalse(Directory.Exists(fixture.ArchivePath(".yabt-points")));
        var baseline = await fixture.BackupAsync();
        CollectionAssert.AreEqual(new[] { baseline }, await fixture.ListAsync());
        var path = await fixture.RestoreAsync(baseline, "baseline");
        Assert.AreEqual("before", File.ReadAllText(Path.Combine(path, "file")));
        var dedup = fixture.Services.GetRequiredService<IHistoryDeduplicator>();
        await Assert.ThrowsAsync<YabtSyncException>(() => dedup.DeduplicateAsync(new(fixture.Source)));
        fixture.Configure(false);
        await Assert.ThrowsAsync<YabtSyncException>(() => fixture.Sync.BackupAsync(new(fixture.Source)));
        await Assert.ThrowsAsync<YabtSyncException>(() => dedup.DeduplicateAsync(new(fixture.Source)));
        Assert.AreEqual("unowned", File.ReadAllText(legacy));
    }

    [TestMethod]
    public async Task DamagedMetadataOrHistoricalPayloadCannotSilentlyUseTheNewLiveVersion()
    {
        using var fixture = new Fixture();
        fixture.Write("file", "original");
        var id = await fixture.BackupAsync();
        fixture.Write("file", "replacement");
        await fixture.BackupAsync();
        var old = Directory.EnumerateFiles(fixture.ArchivePath("hist"), "file", SearchOption.AllDirectories).Single();
        File.WriteAllText(old, "bad-data");
        var broken = await fixture.Sync.RestoreAsync(new(fixture.Source, DestinationRoot: fixture.PathOf("bad"), PointId: id));
        Assert.IsFalse(broken.Completed);
        Assert.IsFalse(File.Exists(fixture.PathOf("bad/live/file")));
        File.AppendAllText(fixture.ArchivePath($"{PointFiles.Commits}/{id}.json"), " ");
        await Assert.ThrowsAsync<YabtSyncException>(() => fixture.RestoreAsync(id, "bad-commit"));
        await Assert.ThrowsAsync<YabtSyncException>(() => fixture.RestoreAsync("../live", "bad-path"));
        Assert.IsFalse(Directory.Exists(fixture.PathOf("bad-commit")));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("yabt-points-");
        public string PathOf(string path) => Path.Combine(_root.FullName, path);
        public string ArchivePath(string path) => PathOf($"archive/{path}");
        public string SourcePath(string path) => PathOf($"source/live/{path}");
        public string Source => PathOf("source");
        public string RootFile => PathOf("source/.yabt-root.json");
        public ServiceProvider Services { get; }
        public IArchiveSynchronizer Sync => Services.GetRequiredService<IArchiveSynchronizer>();

        public Fixture()
        {
            Directory.CreateDirectory(SourcePath(""));
            Directory.CreateDirectory(ArchivePath(""));
            Services = new ServiceCollection()
                .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
                .AddYabtFileSystemObjectStore().AddYabtMirrorFormatHandler().AddYabtZipFormatHandler()
                .AddYabtMetadata().AddYabtSync().BuildServiceProvider();
            Configure(true);
            File.WriteAllText(PathOf("source/.yabt-policy.json"), """{"format":"mirror"}""");
        }

        public void Configure(bool enabled)
        {
            var descriptor = new
            {
                documentType = BackupRootDescriptor.ExpectedDocumentType,
                schemaVersion = enabled ? 2 : 1,
                recoveryPoints = enabled,
                archiveId = _root.Name,
                createdAtUtc = DateTimeOffset.UnixEpoch,
                layout = new { livePrefix = "live", histPrefix = "hist" },
                stores = new[] { new { id = "target", kind = FileSystemObjectStoreKind.Value, rootPath = ArchivePath("") } },
            };
            File.WriteAllText(RootFile, JsonSerializer.Serialize(descriptor));
        }

        public void Write(string relative, string data)
        {
            var path = SourcePath(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, data);
        }

        public async Task<string> BackupAsync()
        {
            var result = await Sync.BackupAsync(new(Source));
            Assert.IsTrue(result.Completed, result.Message);
            Assert.IsNotNull(result.PointId);
            return result.PointId;
        }

        public async Task<string[]> ListAsync()
        {
            var result = new List<string>();
            await foreach (var item in Services.GetRequiredService<IRecoveryPointCatalog>().ListAsync(Source))
            {
                result.Add(item.Id);
            }
            return [.. result];
        }

        public async Task<string> RestoreAsync(string id, string name)
        {
            var result = await Sync.RestoreAsync(new(Source, DestinationRoot: PathOf(name), PointId: id));
            Assert.IsTrue(result.Completed, result.Message);
            Assert.AreEqual(id, result.PointId);
            return PathOf($"{name}/live");
        }

        public int CountPages() => Directory.GetFiles(
            ArchivePath(PointFiles.Prefix + "/pages"), "*.json", SearchOption.AllDirectories).Length;

        public string[] ArchiveSnapshot() => Directory.EnumerateFiles(ArchivePath(""), "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(path => $"{path}/{File.GetLastWriteTimeUtc(path).Ticks}/{ArchiveHash.Compute(File.ReadAllBytes(path))}")
            .ToArray();

        public void Dispose()
        {
            Services.Dispose();
            _root.Delete(true);
        }
    }
}
