using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Yabt.Common;
using Yabt.Core.Abstractions;
using Yabt.Core.Models;
using Yabt.Sync.Implementation;
using Yabt.Tests;

namespace Yabt.Sync.Tests;

[TestClass]
public sealed class PointLocationsTests
{
    private const string Live = "tree/live/a.bin";
    private const string First = "tree/hist/20270101T120000Z/a.bin";
    private const string Second = "tree/hist/20270101T120000Z-1/a.bin";
    private const string Locations = ".yabt-points/v1/locations/";
    private static readonly ArchiveLayout Layout = new("tree/live", "tree/hist");

    [TestMethod]
    public async Task FreshRunCanReadBothSidesOfMoveAndRetargetAnUnfinishedIntent()
    {
        using var fixture = new Fixture();
        var original = Entry("a.bin", "old");
        await fixture.PutAsync(Live, "old");
        await fixture.PutAsync("tree/hist/20120101T000000Z/a.bin", "old");

        await fixture.Open().BeforeMoveAsync(Live, First, false, default);
        await fixture.AssertBytesAsync(original, "old");
        Assert.IsFalse(await fixture.Store.ExistsAsync(First));

        // A new command has allocated a different timestamp root.
        await fixture.Open().BeforeMoveAsync(Live, Second, false, default);
        await fixture.Store.MoveAsync(Live, Second);
        await fixture.AssertBytesAsync(original, "old");
        await fixture.PutAsync(Live, "new");
        await fixture.AssertBytesAsync(original, "old");
        await fixture.AssertBytesAsync(Entry("a.bin", "new"), "new");

        var location = fixture.Locations().Single();
        StringAssert.Contains(Encoding.UTF8.GetString(location.Content.Span), Second);
        Assert.IsTrue(await fixture.Store.ExistsAsync("tree/hist/20120101T000000Z/a.bin"));
        Assert.IsFalse(await fixture.Store.ExistsAsync(First));
    }

    [TestMethod]
    public async Task FolderMovesRecordOnlyExactDescendantsAndRecoverHiddenEmptyMarkers()
    {
        using var fixture = new Fixture();
        const string folder = "tree/live/α";
        const string destination = "tree/hist/20270203T1200001234567Z/α";
        await fixture.PutAsync($"{folder}/first", "one");
        await fixture.PutAsync($"{folder}/child/second", "two");
        await fixture.PutAsync($"{folder}/child/empty/.yabt-empty", "");
        await fixture.PutAsync($"{folder}-other/third", "other");

        await fixture.Open().BeforeMoveAsync(folder, destination, true, default);
        Assert.HasCount(2, fixture.Locations());
        await fixture.Store.MoveFolderAsync(folder, destination);
        await fixture.PutAsync(folder, "replacement file");
        await fixture.AssertBytesAsync(Entry("α/first", "one"), "one");
        await fixture.AssertBytesAsync(Entry("α/child/second", "two"), "two");
        await fixture.AssertBytesAsync(Entry("α/child/empty/.yabt-empty", ""), "");
        await fixture.AssertBytesAsync(Entry("α-other/third", "other"), "other");
        await Assert.ThrowsExactlyAsync<YabtSyncException>
        (
            () => fixture.Open().OpenAsync(Entry("α/child/empty/.yabt-empty", "x"), default)
        );
    }

    [TestMethod]
    public async Task RepeatedVersionReusesOnlyVerifiedBackingAndRejectsSameLengthCorruption()
    {
        using var fixture = new Fixture();
        await fixture.PutAsync(Live, "one");
        await fixture.Open().BeforeMoveAsync(Live, First, false, default);
        await fixture.Store.MoveAsync(Live, First);
        var original = fixture.Locations().Single();

        await fixture.PutAsync(Live, "one");
        await fixture.Open().BeforeMoveAsync(Live, Second, false, default);
        Assert.IsTrue(original.Content.Span.SequenceEqual(fixture.Locations().Single().Content.Span));
        await fixture.ReplaceAsync(First, "bad");
        await Assert.ThrowsExactlyAsync<YabtSyncException>
        (
            () => fixture.Open().OpenAsync(Entry("a.bin", "one"), default)
        );
        await Assert.ThrowsExactlyAsync<YabtSyncException>
        (
            () => fixture.Open().BeforeMoveAsync(Live, Second, false, default)
        );
        Assert.IsTrue(await fixture.Store.ExistsAsync(Live));
        Assert.IsFalse(await fixture.Store.ExistsAsync(Second));
        Assert.AreEqual(0, fixture.Temporary.ReservedMemoryBytes);
    }

    [TestMethod]
    public async Task ForeignAndTamperedLocationsNeverSelectUntrackedHistoryOrFallBackSilently()
    {
        using var fixture = new Fixture();
        await fixture.PutAsync(Live, "old");
        await fixture.Open().BeforeMoveAsync(Live, First, false, default);
        var entry = Entry("a.bin", "old");

        await Assert.ThrowsExactlyAsync<YabtSyncException>
        (
            () => fixture.Open("other-archive").OpenAsync(entry, default)
        );
        await Assert.ThrowsExactlyAsync<YabtSyncException>
        (
            () => fixture.Open(layout: Layout with { HistPrefix = "other" }).OpenAsync(entry, default)
        );

        var locator = fixture.Locations().Single();
        var json = Encoding.UTF8.GetString(locator.Content.Span);
        await fixture.ReplaceAsync(locator.Key, json.Replace(First, Second, StringComparison.Ordinal));
        await fixture.PutAsync(Second, "old");
        await Assert.ThrowsExactlyAsync<YabtSyncException>(() => fixture.Open().OpenAsync(entry, default));
        await Assert.ThrowsExactlyAsync<YabtSyncException>
        (
            () => fixture.Open().BeforeMoveAsync(Live, First, false, default)
        );
        Assert.IsTrue(await fixture.Store.ExistsAsync(Live));
    }

    [TestMethod]
    public async Task MissingLocationDoesNotGuessFromHistoricalNamesOrTrustLiveMetadata()
    {
        using var fixture = new Fixture();
        await fixture.PutAsync(Live, "new");
        await fixture.PutAsync(First, "old");

        var current = Entry("a.bin", "new");
        var old = Entry("a.bin", "old");
        await Assert.ThrowsExactlyAsync<YabtSyncException>(() => fixture.Open().OpenAsync(old, default));
        await Assert.ThrowsExactlyAsync<YabtSyncException>
        (
            () => fixture.Open().OpenAsync(current with { Sha256 = old.Sha256 }, default)
        );
        await Assert.ThrowsExactlyAsync<YabtSyncException>
        (
            () => fixture.Open().OpenAsync(current with { Entry = old.Entry }, default)
        );
        await Assert.ThrowsExactlyAsync<YabtSyncException>
        (
            () => fixture.Open().OpenAsync(current with { Length = current.Length + 1 }, default)
        );
        Assert.IsEmpty(fixture.Locations());
        Assert.AreEqual(0, fixture.Temporary.ReservedMemoryBytes);
    }

    [TestMethod]
    public async Task ChangedIntentIsNeverOverwrittenByRetry()
    {
        using var fixture = new Fixture();
        await fixture.PutAsync(Live, "old");
        await fixture.Open().BeforeMoveAsync(Live, First, false, default);
        var metadata = fixture.Locations().Single();
        var store = new GuardedStore(fixture.Store)
        {
            BeforeReplace = () => fixture.ReplaceAsync(metadata.Key, "intervening writer"),
        };
        var retry = new PointLocations(store, Layout, "archive", fixture.Temporary);

        await Assert.ThrowsExactlyAsync<YabtSyncException>(() => retry.BeforeMoveAsync(Live, Second, false, default));
        Assert.AreEqual("intervening writer", Encoding.UTF8.GetString(fixture.Store.GetObject(metadata.Key).Content.Span));
        Assert.IsTrue(await fixture.Store.ExistsAsync(Live));
        Assert.IsFalse(await fixture.Store.ExistsAsync(Second));
    }

    [TestMethod]
    public async Task SharedPayloadOrMetadataCannotBackARecoveryPoint()
    {
        using var fixture = new Fixture();
        await fixture.PutAsync(Live, "old");
        var store = new GuardedStore(fixture.Store) { Shared = Live };
        var guarded = new PointLocations(store, Layout, "archive", fixture.Temporary);
        var entry = Entry("a.bin", "old");
        await Assert.ThrowsExactlyAsync<YabtSyncException>(() => guarded.OpenAsync(entry, default));
        await Assert.ThrowsExactlyAsync<YabtSyncException>(() => guarded.BeforeMoveAsync(Live, First, false, default));
        Assert.IsEmpty(fixture.Locations());

        await fixture.Open().BeforeMoveAsync(Live, First, false, default);
        await fixture.Store.MoveAsync(Live, First);
        store.Shared = fixture.Locations().Single().Key;
        await Assert.ThrowsExactlyAsync<YabtSyncException>(() => guarded.OpenAsync(entry, default));
        store.Shared = First;
        await Assert.ThrowsExactlyAsync<YabtSyncException>(() => guarded.OpenAsync(entry, default));
        await fixture.PutAsync(Live, "old");
        await Assert.ThrowsExactlyAsync<YabtSyncException>(() => guarded.BeforeMoveAsync(Live, Second, false, default));
    }

    [TestMethod]
    [DataRow("tree/hist/20270101T120000Z/different.bin")]
    [DataRow("tree/hist/other/a.bin")]
    [DataRow("tree/hist/20270101T120000Z-01/a.bin")]
    [DataRow("tree/live/20270101T120000Z/a.bin")]
    [DataRow(First)]
    public async Task InvalidOrOccupiedDestinationDoesNotPublishALocation(string destination)
    {
        using var fixture = new Fixture();
        await fixture.PutAsync(Live, "one");
        await fixture.PutAsync(First, "two");
        await Assert.ThrowsExactlyAsync<YabtSyncException>
        (
            () => fixture.Open().BeforeMoveAsync(Live, destination, false, default)
        );
        Assert.IsEmpty(fixture.Locations());
        Assert.HasCount(2, fixture.Store.Snapshot());
    }

    private static PointEntry Entry(string relativePath, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var hash = ArchiveHash.Compute(bytes);
        return new
        (
            new(relativePath, hash, ContentHash: hash),
            Convert.ToHexString(SHA256.HashData(bytes)),
            bytes.LongLength
        );
    }

    private sealed class Fixture : IDisposable
    {
        private readonly ServiceProvider _services = new ServiceCollection().
            AddYabtTemporaryContent().
            BuildServiceProvider();

        internal MemoryObjectStore Store { get; } = new();
        internal ITemporaryContentFactory Temporary => _services.GetRequiredService<ITemporaryContentFactory>();

        internal PointLocations Open(string archiveId = "archive", ArchiveLayout? layout = null) =>
            new(Store, layout ?? Layout, archiveId, Temporary);

        internal InMemoryArchiveObject[] Locations() => Store.Snapshot().
            Where(item => item.Key.StartsWith(PointLocationsTests.Locations, StringComparison.Ordinal)).
            ToArray();

        internal async Task PutAsync(string key, string value)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(value), writable: false);
            await Store.UploadAsync(key, stream, "application/octet-stream", ArchiveManifestStore.EmptyMetadata);
        }

        internal async Task ReplaceAsync(string key, string value)
        {
            var current = Store.GetObject(key);
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(value), writable: false);
            Assert.IsTrue(await Store.TryReplaceIfContentHashMatchesAsync
            (
                key, ArchiveHash.Compute(current.Content.Span), stream, current.ContentType, current.Metadata
            ));
        }

        internal async Task AssertBytesAsync(PointEntry entry, string expected)
        {
            await using var opened = await Open().OpenAsync(entry, default);
            Assert.IsFalse(opened.Content.CanWrite);
            using var reader = new StreamReader(opened.Content);
            Assert.AreEqual(expected, await reader.ReadToEndAsync());
        }

        public void Dispose() => _services.Dispose();
    }

    private sealed class GuardedStore(MemoryObjectStore _inner) : IArchiveMutableObjectStore
    {
        internal string? Shared { get; set; }
        internal Func<Task>? BeforeReplace { get; init; }

        public Task<bool> IsIndependentMaterializationAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(key != Shared);

        public async Task<bool> TryReplaceIfContentHashMatchesAsync
        (
            string key,
            string expectedContentHash,
            Stream replacementContent,
            string contentType,
            IReadOnlyDictionary<string, string> metadata,
            CancellationToken cancellationToken = default
        )
        {
            if (BeforeReplace is not null) { await BeforeReplace(); }
            return await _inner.TryReplaceIfContentHashMatchesAsync
            (
                key, expectedContentHash, replacementContent, contentType, metadata, cancellationToken
            );
        }

        public Task<ArchiveObjectContent> OpenReadAsync(string key, CancellationToken cancellationToken = default) =>
            _inner.OpenReadAsync(key, cancellationToken);

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) =>
            _inner.ExistsAsync(key, cancellationToken);

        public Task InitializeAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task EnsureReadyAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task MoveAsync(string source, string destination, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task MoveFolderAsync(string source, string destination, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<bool> TryDeleteIfContentHashMatchesAsync
        (
            string key, string expectedContentHash, CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();
        public Task UploadAsync
        (
            string key,
            Stream content,
            string contentType,
            IReadOnlyDictionary<string, string> metadata,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();
        public IAsyncEnumerable<ArchiveFolderItem> GetFolderItemsAsync
        (
            string? prefix, bool recursive = false, CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();
    }
}
