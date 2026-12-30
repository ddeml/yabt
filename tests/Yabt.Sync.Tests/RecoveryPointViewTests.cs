using System.Security.Cryptography;
using System.Text;
using Yabt.Common;
using Yabt.Core.Abstractions;
using Yabt.Core.Models;
using Yabt.Metadata;
using Yabt.Sync.Implementation;

namespace Yabt.Sync.Tests;

[TestClass]
public sealed class RecoveryPointViewTests
{
    private static readonly ArchiveLayout Layout = new("data/live", "data/hist");

    [TestMethod]
    public async Task ListingsOnlyExposePointObjectsAndHideEmptyMarkersWithoutOpeningPayloads()
    {
        var item = Entry("folder/ name ");
        var nested = Entry("folder/child/a");
        var marker = Entry("folder/empty/.yabt-empty", "");
        var opened = new List<PointEntry>();
        using var view = new RecoveryPointView
        (
            Layout,
            [nested, Entry("folder-neighbor/other"), marker, item, Entry("folder/child/A")],
            (point, _) =>
            {
                opened.Add(point);
                return Open(point == marker ? "" : "old");
            },
            _ => Open("descriptor"),
            default,
            "test-point"
        );
        await view.EnsureReadyAsync();
        Assert.AreEqual("test-point", view.OperationIdentity);
        var root = await view.GetFolderItemsAsync(null).ToArrayAsync();
        CollectionAssert.AreEquivalent
        (
            new[] { BackupRootFileNames.Primary, "data" },
            root.Select(entry => entry.Key).ToArray()
        );
        var local = await view.GetFolderItemsAsync("data/live/folder").ToArrayAsync();
        Assert.HasCount(3, local);
        Assert.IsTrue(local.Single(entry => entry.Name == "empty").IsFolder);
        Assert.IsTrue(local.Single(entry => entry.Name == "child").IsFolder);
        var file = local.Single(entry => entry.Name == " name ").Object;
        Assert.IsNotNull(file);
        Assert.AreEqual("data/live/folder/ name ", file.Key);
        Assert.AreEqual(item.Entry.ContentHash, file.ContentHash);
        Assert.AreEqual(item.Length, file.ContentLength);
        Assert.AreEqual(DateTimeOffset.UnixEpoch, file.LastModifiedUtc);
        Assert.IsFalse(await view.GetFolderItemsAsync("data/live/folder/empty").AnyAsync());
        var recursive = await view.GetFolderItemsAsync("data/live/folder", recursive: true).ToArrayAsync();
        Assert.IsTrue(recursive.All(entry => entry.IsObject));
        CollectionAssert.AreEquivalent
        (
            new[] { file.Key, "data/live/folder/child/a", "data/live/folder/child/A" },
            recursive.Select(entry => entry.Key).ToArray()
        );

        Assert.IsTrue(await view.ExistsAsync(BackupRootFileNames.Primary));
        Assert.IsTrue(await view.ExistsAsync("data/live/folder/empty/.yabt-empty"));
        Assert.IsFalse(await view.ExistsAsync("data/live/folder/child"));
        Assert.IsFalse(await view.ExistsAsync("data/live/folder/ Name "));
        Assert.IsFalse(await view.ExistsAsync(ArchiveChangeManifest.InvalidationMarkerFileName));
        Assert.IsFalse(await view.GetFolderItemsAsync("data/hist", recursive: true).AnyAsync());
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => view.OpenReadAsync("data/live/newer"));
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => view.OpenReadAsync("data/hist/folder/child/a"));
        await using var descriptor = await view.OpenReadAsync(BackupRootFileNames.Primary);
        using var reader = new StreamReader(descriptor.Content);
        Assert.AreEqual("descriptor", await reader.ReadToEndAsync());
        Assert.IsEmpty(opened);

        await using var first = await view.OpenReadAsync("data/live/folder/child/a");
        await using var second = await view.OpenReadAsync("data/live/folder/empty/.yabt-empty");
        CollectionAssert.AreEqual(new[] { nested, marker }, opened);
        Assert.AreEqual(0L, second.Content.Length);
    }

    [TestMethod]
    public async Task ViewRejectsEveryStoreMutation()
    {
        using var store = Create([]);
        Assert.IsFalse((IObjectStore)store is IArchiveMutableObjectStore);
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => store.InitializeAsync());
        await Assert.ThrowsExactlyAsync<NotSupportedException>
        (
            () => store.UploadAsync("key", Stream.Null, "text/plain", new Dictionary<string, string>())
        );
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => store.MoveAsync("old", "new"));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => store.MoveFolderAsync("old", "new"));
    }

    [TestMethod]
    [DataRow("file", "file")]
    [DataRow("folder", "folder/nested/file")]
    [DataRow("folder/nested/file", "folder")]
    [DataRow("empty/.yabt-empty", "empty/other")]
    [DataRow("empty/other/child", "empty/.yabt-empty")]
    public void ConflictsAreRejectedBeforeOpeningAnyContent(string first, string second)
    {
        Assert.ThrowsExactly<YabtSyncException>(() =>
        {
            using var invalid = Create([Entry(first, ""), Entry(second, "")]);
        });
    }

    [TestMethod]
    public void InconsistentContentEvidenceIsRejected()
    {
        var entry = Entry("file");
        var invalid = new[]
        {
            entry with { Length = -1 },
            entry with { Sha256 = new string('G', 64) },
            entry with { Entry = entry.Entry with { ContentHash = null } },
            entry with { Entry = entry.Entry with { ArtifactLength = entry.Length + 1 } },
            Entry("empty/.yabt-empty")
        };
        foreach (var bad in invalid)
        {
            Assert.ThrowsExactly<YabtSyncException>(() =>
            {
                using var view = Create([bad]);
            });
        }
    }

    [TestMethod]
    public async Task ManyFolderLookupsConsumeThePointInventoryOnceAndReleaseTheDiskIndex()
    {
        var scratch = Directory.CreateTempSubdirectory("yabt-point-view-");
        try
        {
            var enumerations = 0;
            const int count = 256;
            IEnumerable<PointEntry> Inventory()
            {
                enumerations++;
                for (var index = 0; index < count; index++) { yield return Entry($"tree/{index}/file"); }
            }

            using (TemporaryIndex.BeginOperation(new() { TemporaryDirectory = scratch.FullName }))
            using (var view = Create(Inventory()))
            {
                for (var index = 0; index < count; index++)
                {
                    var item = await view.GetFolderItemsAsync($"data/live/tree/{index}").SingleAsync();
                    Assert.AreEqual($"data/live/tree/{index}/file", item.Key);
                }
                Assert.AreEqual(1, enumerations);
                Assert.HasCount(1, scratch.GetFiles("*.sqlite"));
                using var cancellation = new CancellationTokenSource();
                cancellation.Cancel();
                await Assert.ThrowsExactlyAsync<OperationCanceledException>
                (
                    () => view.OpenReadAsync("data/live/tree/0/file", cancellation.Token)
                );
            }
            Assert.IsEmpty(scratch.GetFiles());
        }
        finally
        {
            scratch.Delete();
        }
    }

    private static PointEntry Entry(string path, string value = "old")
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        return new
        (
            new
            (
                path, ArchiveChangeFingerprint.Create(bytes.Length, DateTimeOffset.UnixEpoch),
                ContentHash: ArchiveHash.Compute(bytes)
            ),
            Convert.ToHexString(SHA256.HashData(bytes)),
            bytes.Length
        );
    }

    private static RecoveryPointView Create(IEnumerable<PointEntry> entries) => new
    (
        Layout, entries,
        (_, _) => throw new AssertFailedException("Unexpected payload read."),
        _ => throw new AssertFailedException("Unexpected descriptor read."),
        default
    );

    private static Task<ArchiveObjectContent> Open(string value) =>
        Task.FromResult(new ArchiveObjectContent(new MemoryStream(Encoding.UTF8.GetBytes(value), writable: false)));
}
