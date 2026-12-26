using System.Text;
using Azure.Storage.Blobs.Specialized;
using Yabt.AzureBlob.Implementation;
using Yabt.Tests;

namespace Yabt.AzureBlob.Tests;

[TestClass]
public sealed class AzureStagedUploadTests
{
    private const string Key = "stream.bin";
    private const string ContentType = "application/test-data";
    private static readonly Dictionary<string, string> Metadata = new() { ["origin"] = "test" };

    [TestMethod]
    public async Task StagesBoundedBlocksBeforeEofAndOnlyPublishesAfterValidation()
    {
        const string payload = "0123456789";
        await using var fixture = new AzureBlobProtocolFixture();
        var read = 0;
        var eof = false;
        using var source = new CountingNonSeekableReadStream(new MemoryStream(Encoding.ASCII.GetBytes(payload)), count =>
        {
            Interlocked.Add(ref read, count);
            if (count == 0) { eof = true; }
        });
        var readAtFirstStage = -1;
        fixture.Intercept = request =>
        {
            if (IsStage(request)) { Interlocked.CompareExchange(ref readAtFirstStage, Volatile.Read(ref read), -1); }
            return null;
        };
        var validated = false;

        await UploadSmallBlocksAsync(fixture, source, payload.Length, _ =>
        {
            Assert.IsTrue(eof);
            Assert.IsNull(fixture.GetContent(Key));
            Assert.IsFalse(fixture.Server.Requests.Any(IsCommit));
            validated = true;
            return Task.CompletedTask;
        });

        Assert.IsTrue(validated);
        Assert.IsTrue(readAtFirstStage > 0 && readAtFirstStage < payload.Length);
        var requests = fixture.Server.Requests;
        CollectionAssert.AreEqual(new[] { 4, 4, 2 }, requests.Where(IsStage).Select(r => r.Body.Length).ToArray());
        var commit = requests.Single(IsCommit);
        Assert.AreEqual("*", commit.Headers["If-None-Match"]);
        Assert.AreEqual(ContentType, commit.Headers["x-ms-blob-content-type"]);
        Assert.AreEqual("test", commit.Headers["x-ms-meta-origin"]);
        Assert.AreEqual(payload, fixture.GetContent(Key));
    }

    [TestMethod]
    public async Task SourceReadFailureAfterStagingDoesNotCommitAndRetryUsesFreshBlockIds()
    {
        await using var fixture = new AzureBlobProtocolFixture();
        var failure = new IOException("Terminal source read failed");
        using var failing = new CountingNonSeekableReadStream(new MemoryStream("abcdefgh"u8.ToArray()), count =>
        {
            if (count == 0) { throw failure; }
        });
        var caught = await Assert.ThrowsExactlyAsync<IOException>(
            () => UploadSmallBlocksAsync(fixture, failing, 8, UnexpectedCommit));

        Assert.AreSame(failure, caught);
        var abandoned = fixture.Server.Requests.Where(IsStage).Select(r => r.Target).ToArray();
        Assert.IsNotEmpty(abandoned);
        Assert.IsFalse(fixture.Server.Requests.Any(IsCommit));
        Assert.IsNull(fixture.GetContent(Key));

        using var retry = new MemoryStream("replaced"u8.ToArray());
        await UploadSmallBlocksAsync(fixture, retry, 8, _ => Task.CompletedTask);
        var retryBlocks = fixture.Server.Requests.Where(IsStage).Skip(abandoned.Length).Select(r => r.Target).ToArray();
        Assert.IsEmpty(abandoned.Intersect(retryBlocks, StringComparer.Ordinal));
        Assert.AreEqual("replaced", fixture.GetContent(Key));
    }

    [TestMethod]
    [DataRow(7L)]
    [DataRow(9L)]
    public async Task LengthMismatchNeverInvokesPublicationCallback(long expectedLength)
    {
        await using var fixture = new AzureBlobProtocolFixture();
        using var source = new CountingNonSeekableReadStream(new MemoryStream("abcdefgh"u8.ToArray()), _ => { });

        await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => UploadSmallBlocksAsync(fixture, source, expectedLength, UnexpectedCommit));

        Assert.IsTrue(fixture.Server.Requests.Any(IsStage));
        Assert.IsFalse(fixture.Server.Requests.Any(IsCommit));
        Assert.IsNull(fixture.GetContent(Key));
    }

    [TestMethod]
    public async Task CancellationAfterStagingPreservesCancellationAndLeavesTheBlobUnpublished()
    {
        await using var fixture = new AzureBlobProtocolFixture();
        using var cancellation = new CancellationTokenSource();
        using var source = new CountingNonSeekableReadStream(new MemoryStream("data"u8.ToArray()), count =>
        {
            if (count == 0) { cancellation.Cancel(); }
        });

        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => fixture.Store.UploadStagedAsync(
            Key, source, 4, ContentType, Metadata, UnexpectedCommit, cancellation.Token));

        Assert.AreEqual(cancellation.Token, error.CancellationToken);
        Assert.IsTrue(fixture.Server.Requests.Any(IsStage));
        Assert.IsFalse(fixture.Server.Requests.Any(IsCommit));
        Assert.IsNull(fixture.GetContent(Key));
    }

    [TestMethod]
    public async Task FailedValidationLeavesStagedBlocksUnpublished()
    {
        await using var fixture = new AzureBlobProtocolFixture();
        using var source = new MemoryStream("unvalidated"u8.ToArray());
        var failure = new InvalidDataException("Source hash changed");

        var error = await Assert.ThrowsExactlyAsync<YabtAzureBlobException>(
            () => fixture.Store.UploadStagedAsync(Key, source, source.Length, ContentType, Metadata, _ => throw failure));

        Assert.AreSame(failure, error.InnerException);
        Assert.IsTrue(fixture.Server.Requests.Any(IsStage));
        Assert.IsFalse(fixture.Server.Requests.Any(IsCommit));
        Assert.IsNull(fixture.GetContent(Key));
    }

    [TestMethod]
    public async Task RacingCreateBetweenStagingAndCommitPreservesWinner()
    {
        await using var fixture = new AzureBlobProtocolFixture();
        using var source = new MemoryStream("new bytes"u8.ToArray());

        var error = await Assert.ThrowsExactlyAsync<YabtAzureBlobException>(
            () => fixture.Store.UploadStagedAsync(Key, source, source.Length, ContentType, Metadata, _ =>
            {
                fixture.SetContent(Key, "concurrent creator");
                return Task.CompletedTask;
            }));

        Assert.AreEqual(412, Assert.IsInstanceOfType<Azure.RequestFailedException>(error.InnerException).Status);
        Assert.AreEqual("*", fixture.Server.Requests.Single(IsCommit).Headers["If-None-Match"]);
        Assert.AreEqual("concurrent creator", fixture.GetContent(Key));
    }

    private static Task UnexpectedCommit(CancellationToken _) =>
        throw new AssertFailedException("Validation cannot begin after a failed read or a length mismatch.");

    private static Task UploadSmallBlocksAsync
    (
        AzureBlobProtocolFixture fixture,
        Stream source,
        long length,
        Func<CancellationToken, Task> beforeCommit
    ) =>
        AzureStagedUpload.UploadAsync
        (
            fixture.Store.GetContext().ContainerClient.GetBlockBlobClient($"scope/{Key}"),
            source, length, ContentType, Metadata, beforeCommit, AzureTestServices.TemporaryContent, 4, default
        );

    private static bool IsStage(HttpTestRequest request) =>
        request.Method == "PUT" && request.Target.Contains("comp=block", StringComparison.Ordinal) && !IsCommit(request);

    private static bool IsCommit(HttpTestRequest request) =>
        request.Method == "PUT" && request.Target.Contains("comp=blocklist", StringComparison.Ordinal);
}
