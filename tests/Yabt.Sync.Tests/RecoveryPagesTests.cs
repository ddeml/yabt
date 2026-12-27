using System.Security.Cryptography;
using System.Text;
using Yabt.Core.Abstractions;
using Yabt.Core.Models;
using Yabt.Sync.Implementation;
using Yabt.Tests;

namespace Yabt.Sync.Tests;

[TestClass]
public sealed class RecoveryPagesTests
{
    private static readonly string Binding = new('A', 64);
    private static readonly string OtherBinding = new('B', 64);
    private static readonly RecoveryDigest Original = new
    (
        "version", 1, Convert.ToHexString(SHA256.HashData([42])), ArchiveHash.Compute([42])
    );

    [TestMethod]
    public async Task WarmRangeAndOtherFolderDoNotScanTreeOrRereadPages()
    {
        var store = new ProbeStore();
        using (var pages = new RecoveryPages(store, Binding, TimeProvider.System))
        {
            for (var i = 0; i < 4096; i++)
            {
                await pages.RecordAsync($"live/{i:D5}", Original, default);
            }
            Assert.AreEqual(16, store.RootWrites);
            Assert.IsLessThanOrEqualTo(32, store.PageWrites);
            await pages.PruneAsync(default);
        }

        using (var pages = new RecoveryPages(store, Binding, TimeProvider.System))
        {
            for (var i = 0; i < 256; i++)
            {
                Assert.AreEqual(Original, await pages.FindAsync($"live/{i:D5}", default));
                Assert.AreEqual(Original, await pages.FindAsync($"live/{4095 - i:D5}", default));
            }
            Assert.IsNull(await pages.FindAsync("Live/00000", default));
            Assert.AreEqual(3, store.PageReads, "Only the directory and two leaves.");
            var before = store.PageWrites;
            await pages.RecordAsync("live/00100", Original with { Version = "replaced" }, default);
            await pages.FlushAsync(default);
            Assert.AreEqual(2, store.PageWrites - before, "Rewrite only the leaf and its parent.");
            await pages.PruneAsync(default);
        }
        Assert.AreEqual(18, store.Inner.Snapshot().Count, "16 leaves, one directory and its root.");
        using var reopened = new RecoveryPages(store, Binding, TimeProvider.System);
        Assert.AreEqual("replaced", (await reopened.FindAsync("live/00100", default))?.Version);
        Assert.AreEqual(Original, await reopened.FindAsync("live/00101", default));
        Assert.AreEqual(Original, await reopened.FindAsync("live/04095", default));
        using var other = new RecoveryPages(store, OtherBinding, TimeProvider.System);
        Assert.IsNull(await other.FindAsync("live/00100", default));
    }

    [TestMethod]
    public async Task RandomInsertionAndReplacementRemainExactAfterSplits()
    {
        var store = new ProbeStore();
        var random = new Random(6691);
        var keys = Enumerable.Range(0, 1700).Select(i => $"live/ä/{i:D5} ").ToArray();
        random.Shuffle(keys);
        using (var pages = new RecoveryPages(store, Binding, TimeProvider.System))
        {
            foreach (var key in keys) { await pages.RecordAsync(key, Original, default); }
            await pages.FlushAsync(default);
            foreach (var key in keys.Take(350))
            {
                await pages.RecordAsync(key, Original with { Version = "new" }, default);
            }
            await pages.FlushAsync(default);
            await pages.PruneAsync(default);
        }
        using var reader = new RecoveryPages(store, Binding, TimeProvider.System);
        for (var i = 0; i < keys.Length; i++)
        {
            var found = await reader.FindAsync(keys[i], default);
            Assert.AreEqual(i < 350 ? "new" : Original.Version, found?.Version);
        }
        Assert.IsNull(await reader.FindAsync(keys[0].TrimEnd(), default));
    }

    [TestMethod]
    public async Task AtObjectBoundariesTimeAndSizeTriggerPublicationWithoutDisposalWrites()
    {
        var store = new ProbeStore();
        var clock = new Clock();
        using (var pages = new RecoveryPages(store, Binding, clock))
        {
            await pages.RecordAsync("a", Original, default);
            Assert.AreEqual(0, store.RootWrites);
            clock.Advance();
            await pages.RecordAsync("b", Original, default);
            Assert.AreEqual(1, store.RootWrites);
            await pages.RecordAsync("c", Original with { Length = 256 << 20 }, default);
            Assert.AreEqual(2, store.RootWrites);
            await pages.RecordAsync("d", Original, default);
        }
        using var reader = new RecoveryPages(store, Binding, clock);
        Assert.AreEqual(Original, await reader.FindAsync("b", default));
        Assert.IsNotNull(await reader.FindAsync("c", default));
        Assert.IsNull(await reader.FindAsync("d", default));
    }

    [TestMethod]
    public async Task LongNamesBoundPagesByActualJsonBytes()
    {
        var store = new ProbeStore();
        var prefix = new string('ä', 1000);
        using (var pages = new RecoveryPages(store, Binding, TimeProvider.System))
        {
            for (var i = 0; i < 256; i++) { await pages.RecordAsync($"{prefix}/{i}", Original, default); }
            await pages.FlushAsync(default);
        }
        Assert.IsGreaterThan(1, store.RootWrites);
        Assert.IsTrue(store.Inner.Snapshot().All(item => item.Content.Length <= (1 << 20)));
        using var reader = new RecoveryPages(store, Binding, TimeProvider.System);
        Assert.AreEqual(Original, await reader.FindAsync($"{prefix}/250", default));
    }

    [TestMethod]
    public async Task LockLossAfterPageUploadDoesNotPublishOrReclaim()
    {
        var store = new ProbeStore();
        using var lost = new CancellationTokenSource();
        using (var pages = new RecoveryPages(store, Binding, TimeProvider.System))
        {
            await pages.RecordAsync("old", Original, default);
            await pages.FlushAsync(default);
            store.AfterPageUpload = lost.Cancel;
            await pages.RecordAsync("new", Original, default);
            await Assert.ThrowsAsync<OperationCanceledException>(() => pages.FlushAsync(lost.Token));
            await pages.FlushAsync(default);
            await pages.PruneAsync(default);
        }
        Assert.AreEqual(1, store.RootWrites);
        Assert.AreEqual(3, store.Inner.Snapshot().Count);
        using var reader = new RecoveryPages(store, Binding, TimeProvider.System);
        Assert.AreEqual(Original, await reader.FindAsync("old", default));
        Assert.IsNull(await reader.FindAsync("new", default));
    }

    [TestMethod]
    public async Task CleanupPreservesUnexpectedChangesAndUnknownPages()
    {
        var store = new ProbeStore();
        using var pages = new RecoveryPages(store, Binding, TimeProvider.System);
        await pages.RecordAsync("a", Original, default);
        await pages.FlushAsync(default);
        var old = store.Inner.Snapshot().Single(item => !ProbeStore.IsRoot(item.Key));
        await pages.RecordAsync("b", Original, default);
        await pages.FlushAsync(default);
        using var content = new MemoryStream([1, 2, 3]);
        Assert.IsTrue(await store.Inner.TryReplaceIfContentHashMatchesAsync
        (
            old.Key, ArchiveHash.Compute(old.Content.Span), content, old.ContentType, old.Metadata
        ));
        var other = $".yabt-tmp/recovery-v1/{Binding}/{Guid.NewGuid():N}.json";
        content.Position = 0;
        await store.Inner.UploadAsync(other, content, old.ContentType, old.Metadata);
        await pages.PruneAsync(default);
        Assert.AreEqual(3, store.Inner.GetObject(old.Key).Content.Length);
        Assert.IsTrue(await store.Inner.ExistsAsync(other));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task MissingOrCorruptLeafIsOnlyAMissForItsRange(bool missing)
    {
        var store = new ProbeStore();
        using (var pages = new RecoveryPages(store, Binding, TimeProvider.System))
        {
            for (var i = 0; i < 512; i++) { await pages.RecordAsync($"{i:D5}", Original, default); }
        }
        var first = store.Inner.Snapshot().Single(item => Encoding.UTF8.GetString(item.Content.Span)
            .Contains("\"Key\":\"00001\"", StringComparison.Ordinal));
        var hash = ArchiveHash.Compute(first.Content.Span);
        if (missing)
        {
            Assert.IsTrue(await store.Inner.TryDeleteIfContentHashMatchesAsync(first.Key, hash));
        }
        else
        {
            var modified = Encoding.UTF8.GetString(first.Content.Span).Replace("version", "another");
            using var content = new MemoryStream(Encoding.UTF8.GetBytes(modified));
            Assert.IsTrue(await store.Inner.TryReplaceIfContentHashMatchesAsync
            (
                first.Key, hash, content, first.ContentType, first.Metadata
            ));
        }
        using (var pages = new RecoveryPages(store, Binding, TimeProvider.System))
        {
            Assert.IsNull(await pages.FindAsync("00001", default));
            Assert.IsNull(await pages.FindAsync("00002", default));
            Assert.AreEqual(Original, await pages.FindAsync("00300", default));
            Assert.AreEqual(3, store.PageReads);
            await pages.RecordAsync("00001", Original, default);
            await pages.FlushAsync(default);
            await pages.PruneAsync(default);
        }
        using var reader = new RecoveryPages(store, Binding, TimeProvider.System);
        Assert.AreEqual(Original, await reader.FindAsync("00001", default));
        Assert.IsNull(await reader.FindAsync("00002", default));
        Assert.AreEqual(Original, await reader.FindAsync("00300", default));
    }

    [TestMethod]
    public async Task ForeignRootIsNeverTrustedReplacedOrPruned()
    {
        var store = new ProbeStore();
        using (var pages = new RecoveryPages(store, Binding, TimeProvider.System))
        {
            await pages.RecordAsync("a", Original, default);
            await pages.FlushAsync(default);
        }
        var root = store.Inner.Snapshot().Single(item => ProbeStore.IsRoot(item.Key));
        var wrongKey = root.Key.Replace(Binding, OtherBinding);
        using var content = new MemoryStream(root.Content.ToArray());
        await store.Inner.UploadAsync(wrongKey, content, root.ContentType, root.Metadata);
        using var reader = new RecoveryPages(store, OtherBinding, TimeProvider.System);
        Assert.IsNull(await reader.FindAsync("a", default));
        await reader.RecordAsync("b", Original, default);
        await reader.FlushAsync(default);
        await reader.PruneAsync(default);
        Assert.AreEqual(1, store.RootWrites);
        Assert.AreEqual(3, store.Inner.Snapshot().Count);
    }

    [TestMethod]
    public async Task ConcurrentPublicationConflictNeverPrunesTheWinningVersion()
    {
        var store = new ProbeStore();
        using var first = new RecoveryPages(store, Binding, TimeProvider.System);
        await first.RecordAsync("a", Original, default);
        await first.FlushAsync(default);
        using var other = new RecoveryPages(store, Binding, TimeProvider.System);
        await other.RecordAsync("b", Original, default);
        await other.FlushAsync(default);
        await first.RecordAsync("c", Original, default);
        await Assert.ThrowsExactlyAsync<YabtSyncException>(() => first.FlushAsync(default));
        await first.PruneAsync(default);
        using var reader = new RecoveryPages(store, Binding, TimeProvider.System);
        Assert.IsNull(await reader.FindAsync("c", default));
        Assert.AreEqual(Original, await reader.FindAsync("b", default));
        Assert.AreEqual(Original, await reader.FindAsync("a", default));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AmbiguousPublicationRequiresExactReadback(bool installed)
    {
        var store = new ProbeStore();
        using (var pages = new RecoveryPages(store, Binding, TimeProvider.System))
        {
            await pages.RecordAsync("a", Original, default);
            await pages.FlushAsync(default);
            store.FailAfterInstall = installed;
            await pages.RecordAsync("b", Original, default);
            if (installed) { await pages.FlushAsync(default); }
            else { await Assert.ThrowsExactlyAsync<IOException>(() => pages.FlushAsync(default)); }
            await pages.PruneAsync(default);
        }
        using var reopened = new RecoveryPages(store, Binding, TimeProvider.System);
        Assert.AreEqual(Original, await reopened.FindAsync("a", default));
        Assert.AreEqual(installed ? Original : null, await reopened.FindAsync("b", default));
    }

    private sealed class Clock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        internal void Advance() => _timestamp += TimeSpan.FromSeconds(30).Ticks;
    }

    private sealed class ProbeStore : IArchiveMutableObjectStore
    {
        internal MemoryObjectStore Inner { get; } = new();
        internal int RootWrites { get; private set; }
        internal int PageWrites { get; private set; }
        internal int PageReads { get; private set; }
        internal bool? FailAfterInstall { get; set; }
        internal Action? AfterPageUpload { get; set; }
        internal static bool IsRoot(string key) => key.EndsWith("/root.json", StringComparison.Ordinal);

        public async Task UploadAsync
        (
            string key,
            Stream content,
            string contentType,
            IReadOnlyDictionary<string, string> metadata,
            CancellationToken cancellationToken = default
        )
        {
            if (IsRoot(key)) { RootWrites++; }
            else { PageWrites++; }
            await Inner.UploadAsync(key, content, contentType, metadata, cancellationToken);
            if (!IsRoot(key)) { AfterPageUpload?.Invoke(); }
        }

        public async Task<bool> TryReplaceIfContentHashMatchesAsync
        (
            string key,
            string expectedContentHash,
            Stream content,
            string contentType,
            IReadOnlyDictionary<string, string> metadata,
            CancellationToken cancellationToken = default
        )
        {
            Assert.IsTrue(IsRoot(key));
            RootWrites++;
            if (FailAfterInstall == false) { throw new IOException("Interrupted before publication."); }
            var replaced = await Inner.TryReplaceIfContentHashMatchesAsync
            (
                key, expectedContentHash, content, contentType, metadata, cancellationToken
            );
            if (FailAfterInstall == true) { throw new IOException("Lost acknowledgement."); }
            return replaced;
        }

        public Task<ArchiveObjectContent> OpenReadAsync(string key, CancellationToken cancellationToken = default)
        {
            if (!IsRoot(key)) { PageReads++; }
            return Inner.OpenReadAsync(key, cancellationToken);
        }

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) =>
            Inner.ExistsAsync(key, cancellationToken);

        public Task<bool> TryDeleteIfContentHashMatchesAsync
        (
            string key, string expectedContentHash, CancellationToken cancellationToken = default
        ) => Inner.TryDeleteIfContentHashMatchesAsync(key, expectedContentHash, cancellationToken);

        public Task InitializeAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task EnsureReadyAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> IsIndependentMaterializationAsync
        (
            string key, CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();
        public Task MoveAsync(string source, string destination, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task MoveFolderAsync(string source, string destination, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<ArchiveFolderItem> GetFolderItemsAsync
        (
            string? prefix, bool recursive = false, CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();
    }
}
