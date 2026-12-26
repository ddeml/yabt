using Yabt.Tests;

namespace Yabt.AzureBlob.Tests;

[TestClass]
public sealed class AzureHistoryCopyTests
{
    private const string Source = "large.bin";
    private const string Destination = ".yabt-hist/20261226T144500Z/large.bin";
    private const string Marker = ".yabt-tmp/azure-pending-move.json";
    private const long Length = 500L * 1024 * 1024 * 1024 + 1;

    [TestMethod]
    public async Task LargeCopyPersistsOwnershipAndGuardsBothEndsBeforeDeletingTheSource()
    {
        await using var fixture = CreateFixture();
        var leasedDuringDelete = false;
        var polls = 0;
        fixture.OnCopyProperties = headers =>
        {
            if (++polls == 1) { headers["x-ms-copy-status"] = "pending"; }
        };
        fixture.Intercept = request =>
        {
            if (Is(request, "DELETE", Source)) { leasedDuringDelete = fixture.IsLeased(Destination); }
            return null;
        };

        await fixture.Store.MoveAsync(Source, Destination);

        Assert.IsTrue(polls >= 2);
        Assert.IsTrue(leasedDuringDelete);
        Assert.IsFalse(fixture.IsLeased(Destination));
        Assert.IsNull(fixture.GetContent(Source));
        Assert.AreEqual("original", fixture.GetContent(Destination));
        Assert.IsNull(fixture.GetContent(Marker));
        var requests = fixture.Server.Requests;
        var copy = requests.Single(IsCopy);
        Assert.AreEqual(new Uri(fixture.Server.Endpoint, $"testaccount/archive/scope/{Source}").AbsoluteUri,
            copy.Headers["x-ms-copy-source"]);
        Assert.IsFalse(copy.Headers.ContainsKey("x-ms-requires-sync"));
        Assert.AreEqual("*", copy.Headers["If-None-Match"]);
        Assert.AreEqual("\"version-1\"", copy.Headers["x-ms-source-if-match"]);
        Assert.AreEqual("backup", copy.Headers["x-ms-meta-origin"]);
        Assert.IsFalse(string.IsNullOrWhiteSpace(copy.Headers["x-ms-meta-yabt_move_id"]));
        var create = requests.TakeWhile(request => !IsCopy(request)).Single(request => Is(request, "PUT", Marker));
        Assert.AreEqual("*", create.Headers["If-None-Match"]);
        var update = requests.SkipWhile(request => !IsCopy(request)).First(request => Is(request, "PUT", Marker));
        Assert.IsTrue(update.Headers.ContainsKey("If-Match"));
        Assert.IsTrue(requests.Single(request => Is(request, "DELETE", Marker)).Headers.ContainsKey("If-Match"));
        var acquire = requests.Single(request => IsLease(request, "acquire"));
        Assert.IsTrue(acquire.Headers.ContainsKey("If-Match"));
        Assert.AreEqual("60", acquire.Headers["x-ms-lease-duration"]);
        Assert.IsTrue(requests.Single(request => IsLease(request, "release")).Headers.ContainsKey("x-ms-lease-id"));
        Assert.AreEqual(copy.Headers["x-ms-source-if-match"],
            requests.Single(request => Is(request, "DELETE", Source)).Headers["If-Match"]);
        AssertNoPayloadTransfer(fixture);
    }

    [TestMethod]
    public async Task CancellationWhilePollingResumesTheSameCopyWithoutRetransmission()
    {
        await using var fixture = CreateFixture();
        using var cancellation = new CancellationTokenSource();
        fixture.OnCopyProperties = headers =>
        {
            headers["x-ms-copy-status"] = "pending";
            cancellation.Cancel();
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            fixture.Store.MoveAsync(Source, Destination, cancellation.Token));

        Assert.AreEqual("original", fixture.GetContent(Source));
        Assert.IsNotNull(fixture.GetContent(Marker));
        Assert.IsFalse(fixture.Server.Requests.Any(request => Is(request, "DELETE", Source)));
        fixture.OnCopyProperties = null;
        await fixture.Store.CheckPendingMoveAsync(IsExpectedMove);
        Assert.AreEqual(1, fixture.Server.Requests.Count(IsCopy));
        Assert.IsNull(fixture.GetContent(Source));
        Assert.IsNull(fixture.GetContent(Marker));
        Assert.AreEqual("original", fixture.GetContent(Destination));
        AssertNoPayloadTransfer(fixture);
    }

    [TestMethod]
    public async Task LostCopyIdUpdateRequiresLockedStartupAndReusesTheExistingCopy()
    {
        await using var fixture = CreateFixture();
        fixture.Intercept = request => Is(request, "PUT", Marker) && request.Headers.ContainsKey("If-Match") ?
            AzureBlobProtocolFixture.Error(503, "ServerBusy") : null;

        await Assert.ThrowsExactlyAsync<YabtAzureBlobException>(() => fixture.Store.MoveAsync(Source, Destination));
        fixture.Intercept = null;
        var saved = fixture.GetContent(Marker);
        Assert.IsNotNull(saved);
        Assert.AreEqual("original", fixture.GetContent(Source));
        Assert.AreEqual("original", fixture.GetContent(Destination));

        var start = fixture.Server.Requests.Count;
        await Assert.ThrowsExactlyAsync<YabtAzureBlobException>(() =>
            fixture.Store.CheckPendingMoveAsync(canResume: null));
        Assert.IsFalse(fixture.Server.Requests.Skip(start).Any(request => request.Method is "PUT" or "DELETE"));
        Assert.AreEqual(saved, fixture.GetContent(Marker));

        await fixture.Store.CheckPendingMoveAsync(IsExpectedMove);
        Assert.AreEqual(1, fixture.Server.Requests.Count(IsCopy));
        Assert.AreEqual("original", fixture.GetContent(Destination));
        Assert.IsNull(fixture.GetContent(Source));
        Assert.IsNull(fixture.GetContent(Marker));
        AssertNoPayloadTransfer(fixture);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InterruptedMarkerCleanupRetiresTheRecordWithoutRemovingNewLiveContent(bool replaced)
    {
        await using var fixture = CreateFixture();
        fixture.Intercept = request => Is(request, "DELETE", Marker) ?
            AzureBlobProtocolFixture.Error(503, "ServerBusy") : null;

        await Assert.ThrowsExactlyAsync<YabtAzureBlobException>(() => fixture.Store.MoveAsync(Source, Destination));
        Assert.IsNull(fixture.GetContent(Source));
        Assert.IsNotNull(fixture.GetContent(Marker));
        Assert.AreEqual("original", fixture.GetContent(Destination));
        fixture.Intercept = null;
        if (replaced) { fixture.SetContent(Source, "new live data", Length); }

        await fixture.Store.CheckPendingMoveAsync(IsExpectedMove);

        Assert.AreEqual(replaced ? "new live data" : null, fixture.GetContent(Source));
        Assert.IsNull(fixture.GetContent(Marker));
        Assert.AreEqual("original", fixture.GetContent(Destination));
        Assert.AreEqual(1, fixture.Server.Requests.Count(IsCopy));
        Assert.IsTrue(fixture.Server.Requests.Where(request => Is(request, "DELETE", Source))
            .All(request => request.Headers["If-Match"] == "\"version-1\""));
        AssertNoPayloadTransfer(fixture);
    }

    [TestMethod]
    public async Task AmbiguousSourceDeletionLeavesTheFiniteHistoryLeaseInPlace()
    {
        await using var fixture = CreateFixture();
        fixture.Intercept = request => Is(request, "DELETE", Source) ?
            AzureBlobProtocolFixture.Error(503, "ServerBusy") : null;

        await Assert.ThrowsExactlyAsync<YabtAzureBlobException>(() => fixture.Store.MoveAsync(Source, Destination));

        Assert.IsTrue(fixture.Server.Requests.Any(request => Is(request, "DELETE", Source)));
        Assert.IsTrue(fixture.IsLeased(Destination));
        Assert.IsFalse(fixture.Server.Requests.Any(request => IsLease(request, "release")));
        Assert.IsNotNull(fixture.GetContent(Marker));
        Assert.AreEqual("original", fixture.GetContent(Source));
        Assert.AreEqual("original", fixture.GetContent(Destination));
        AssertNoPayloadTransfer(fixture);
    }

    [TestMethod]
    public async Task LargeReplacementAndDeletionPreserveDistinctVersionsWithoutClientTransfers()
    {
        const string second = ".yabt-hist/20261226T144600Z/large.bin";
        await using var fixture = CreateFixture();
        await fixture.Store.MoveAsync(Source, Destination);
        Assert.IsNull(fixture.GetContent(Source));
        Assert.IsNull(fixture.GetContent(Marker));
        fixture.SetContent(Source, "replacement", Length);

        await fixture.Store.MoveAsync(Source, second);

        Assert.IsNull(fixture.GetContent(Source));
        Assert.IsNull(fixture.GetContent(Marker));
        Assert.AreEqual("original", fixture.GetContent(Destination));
        Assert.AreEqual("replacement", fixture.GetContent(second));
        var copies = fixture.Server.Requests.Where(request => request.Headers.ContainsKey("x-ms-copy-source")).ToArray();
        Assert.HasCount(2, copies);
        Assert.AreNotEqual(copies[0].Headers["x-ms-source-if-match"], copies[1].Headers["x-ms-source-if-match"]);
        Assert.IsTrue(copies.All(request => request.Headers["If-None-Match"] == "*"));
        AssertNoPayloadTransfer(fixture);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LostDispatchOnlyRetriesTheOriginalSourceIntoTheSameReservedKey(bool changed)
    {
        await using var fixture = CreateFixture();
        fixture.Intercept = request => IsCopy(request) ? AzureBlobProtocolFixture.Error(503, "ServerBusy") : null;
        await Assert.ThrowsExactlyAsync<YabtAzureBlobException>(() => fixture.Store.MoveAsync(Source, Destination));
        fixture.Intercept = null;
        if (changed) { fixture.SetContent(Source, "other", Length); }

        await fixture.Store.CheckPendingMoveAsync(IsExpectedMove);

        var copies = fixture.Server.Requests.Where(IsCopy).ToArray();
        Assert.HasCount(changed ? 1 : 2, copies);
        Assert.IsTrue(copies.All(request => request.Headers["If-None-Match"] == "*" &&
            request.Headers["x-ms-source-if-match"] == "\"version-1\"" &&
            request.Headers["x-ms-meta-yabt_move_id"] == copies[0].Headers["x-ms-meta-yabt_move_id"]));
        Assert.AreEqual(changed ? "other" : null, fixture.GetContent(Source));
        Assert.AreEqual(changed ? null : "original", fixture.GetContent(Destination));
        Assert.IsNull(fixture.GetContent(Marker));
        AssertNoPayloadTransfer(fixture);
    }

    [TestMethod]
    [DataRow("failed")]
    [DataRow("aborted")]
    public async Task OnlyAnOwnedEmptyTerminalCopyWithIntactOriginalCanBeCleanedUp(string status)
    {
        await using var fixture = CreateFixture();
        var lengthKnown = false;
        fixture.OnCopyProperties = headers =>
        {
            headers["x-ms-copy-status"] = status;
            if (lengthKnown) { headers["Content-Length"] = "0"; }
            else { headers.Remove("Content-Length"); }
        };
        await Assert.ThrowsExactlyAsync<YabtAzureBlobException>(() => fixture.Store.MoveAsync(Source, Destination));
        await Assert.ThrowsExactlyAsync<YabtAzureBlobException>(() => fixture.Store.CheckPendingMoveAsync(IsExpectedMove));
        Assert.IsFalse(fixture.Server.Requests.Any(request => request.Method == "DELETE"));
        lengthKnown = true;
        fixture.Intercept = request => Is(request, "DELETE", Marker) ? AzureBlobProtocolFixture.Error(503, "ServerBusy") : null;
        await Assert.ThrowsExactlyAsync<YabtAzureBlobException>(() => fixture.Store.CheckPendingMoveAsync(IsExpectedMove));
        Assert.IsNull(fixture.GetContent(Destination));
        Assert.IsNotNull(fixture.GetContent(Marker));
        fixture.Intercept = null;
        await fixture.Store.CheckPendingMoveAsync(IsExpectedMove);

        Assert.IsTrue(fixture.Server.Requests.Single(request => Is(request, "DELETE", Destination))
            .Headers.ContainsKey("If-Match"));
        Assert.IsFalse(fixture.Server.Requests.Any(request => Is(request, "DELETE", Source)));
        Assert.AreEqual("original", fixture.GetContent(Source));
        Assert.IsNull(fixture.GetContent(Marker));
        AssertNoPayloadTransfer(fixture);
    }

    [TestMethod]
    public async Task UntrustedMoveAndWrongArchiveLayoutCannotAuthorizeChanges()
    {
        await using var fixture = CreateFixture();
        fixture.Intercept = request => IsCopy(request) ? AzureBlobProtocolFixture.Error(503, "ServerBusy") : null;
        await Assert.ThrowsExactlyAsync<YabtAzureBlobException>(() => fixture.Store.MoveAsync(Source, Destination));
        fixture.Intercept = null;
        var start = fixture.Server.Requests.Count;
        await Assert.ThrowsExactlyAsync<YabtAzureBlobException>(() =>
            fixture.Store.CheckPendingMoveAsync((_, _) => false));
        fixture.SetContent(Marker, fixture.GetContent(Marker)!.Replace(Source, "other.bin", StringComparison.Ordinal));
        await Assert.ThrowsExactlyAsync<YabtAzureBlobException>(() => fixture.Store.CheckPendingMoveAsync((_, _) => true));
        Assert.IsFalse(fixture.Server.Requests.Skip(start).Any(request => request.Method is "DELETE" or "PUT"));
        Assert.AreEqual("original", fixture.GetContent(Source));
    }

    [TestMethod]
    [DataRow("failed")]
    [DataRow("aborted")]
    [DataRow("missing-status")]
    [DataRow("wildcard-version")]
    [DataRow("foreign-id")]
    [DataRow("foreign-source")]
    [DataRow("foreign-owner")]
    [DataRow("truncated")]
    public async Task UnprovenCopyNeverPermitsSourceDeletion(string outcome)
    {
        await using var fixture = CreateFixture();
        fixture.OnCopyProperties = headers =>
        {
            switch (outcome)
            {
                case "wildcard-version":
                    headers["ETag"] = "*";
                    break;
                case "failed":
                case "aborted":
                    headers["x-ms-copy-status"] = outcome;
                    break;
                case "missing-status":
                    headers.Remove("x-ms-copy-status");
                    break;
                case "foreign-id":
                    headers["x-ms-copy-id"] = Guid.NewGuid().ToString();
                    break;
                case "foreign-source":
                    headers["x-ms-copy-source"] = new Uri(fixture.Server.Endpoint, "testaccount/archive/scope/other").AbsoluteUri;
                    break;
                case "foreign-owner":
                    headers["x-ms-meta-yabt_move_id"] = "other";
                    break;
                case "truncated":
                    headers["Content-Length"] = "1";
                    break;
            }
        };

        await Assert.ThrowsExactlyAsync<YabtAzureBlobException>(() => fixture.Store.MoveAsync(Source, Destination));

        Assert.AreEqual("original", fixture.GetContent(Source));
        Assert.IsFalse(fixture.Server.Requests.Any(request => Is(request, "DELETE", Source)));
        Assert.IsFalse(fixture.IsLeased(Destination));
        AssertNoPayloadTransfer(fixture);
    }

    [TestMethod]
    [DataRow("before-copy")]
    [DataRow("before-delete")]
    public async Task RacingSourceReplacementRemainsLive(string phase)
    {
        await using var fixture = CreateFixture();
        fixture.Intercept = request =>
        {
            if (phase == "before-copy" ? IsCopy(request) : Is(request, "DELETE", Source))
            {
                fixture.SetContent(Source, "new live data", Length);
            }
            return null;
        };

        await Assert.ThrowsExactlyAsync<YabtAzureBlobException>(() => fixture.Store.MoveAsync(Source, Destination));

        Assert.AreEqual("new live data", fixture.GetContent(Source));
        if (phase == "before-delete") { Assert.AreEqual("original", fixture.GetContent(Destination)); }
        Assert.IsFalse(fixture.IsLeased(Destination));
        AssertNoPayloadTransfer(fixture);
    }

    [TestMethod]
    [DataRow("marker")]
    [DataRow("destination")]
    [DataRow("lease")]
    public async Task CompetingWritePreservesBothTheWinnerAndTheSource(string phase)
    {
        await using var fixture = CreateFixture();
        var key = phase == "marker" ? Marker : Destination;
        var replaced = false;
        fixture.Intercept = request =>
        {
            var race = phase switch
            {
                "marker" => Is(request, "PUT", Marker),
                "destination" => IsCopy(request),
                _ => IsLease(request, "acquire"),
            };
            if (race && !replaced)
            {
                fixture.SetContent(key, "winner");
                replaced = true;
            }
            return null;
        };

        await Assert.ThrowsExactlyAsync<YabtAzureBlobException>(() => fixture.Store.MoveAsync(Source, Destination));

        Assert.AreEqual("winner", fixture.GetContent(key));
        Assert.AreEqual("original", fixture.GetContent(Source));
        Assert.IsFalse(fixture.Server.Requests.Any(request => Is(request, "DELETE", Source)));
        AssertNoPayloadTransfer(fixture);
    }

    private static bool IsExpectedMove(string source, string destination) => source == Source && destination == Destination;

    private static AzureBlobProtocolFixture CreateFixture()
    {
        var fixture = new AzureBlobProtocolFixture();
        fixture.SetContent(Source, "original", Length, origin: "backup");
        return fixture;
    }

    private static void AssertNoPayloadTransfer(AzureBlobProtocolFixture fixture)
    {
        Assert.IsFalse(fixture.Server.Requests.Any(request =>
            request.Method == "GET" && !Is(request, "GET", Marker) ||
            request.Method == "PUT" && !Is(request, "PUT", Marker) &&
            !request.Headers.ContainsKey("x-ms-copy-source") && !request.Headers.ContainsKey("x-ms-lease-action")));
    }

    private static bool IsCopy(HttpTestRequest request) =>
        Is(request, "PUT", Destination) && request.Headers.ContainsKey("x-ms-copy-source");

    private static bool IsLease(HttpTestRequest request, string action) =>
        Is(request, "PUT", Destination) && request.Headers.GetValueOrDefault("x-ms-lease-action") == action;

    private static bool Is(HttpTestRequest request, string method, string key) =>
        request.Method == method && request.Target.Split('?')[0] == $"/testaccount/archive/scope/{key}";
}
