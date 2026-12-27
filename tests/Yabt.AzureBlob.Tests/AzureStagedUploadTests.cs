using System.Text;
using Azure;
using Azure.Storage.Blobs.Models;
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
    public async Task FiveHundredGiBUsesAtMostOneServiceBlockList()
    {
        await using var fixture = new AzureBlobProtocolFixture();
        var blob = fixture.Store.GetContext().ContainerClient.GetBlockBlobClient($"scope/{Key}");
        const long length = 500L * 1024 * 1024 * 1024;
        const long originalSize = AzureStagedUpload.DefaultBlockSize;
        Assert.IsTrue(length / originalSize > blob.BlockBlobMaxBlocks);
        var size = AzureStagedUpload.GetBlockSize(blob, length, originalSize);
        Assert.IsTrue(1 + (length - 1) / size <= blob.BlockBlobMaxBlocks);
        Assert.IsTrue(1 + (length - 1) / (size - 1) > blob.BlockBlobMaxBlocks);
        Assert.AreEqual(0, fixture.Server.Requests.Count);
    }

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
    public async Task TwoTerminalReadFailuresLeaveIdenticalBlocksReusableOnTheThirdAttempt()
    {
        await using var fixture = new AzureBlobProtocolFixture { UncommittedBlockLimit = 4 };
        await FailAtEofAsync(fixture);
        await FailAtEofAsync(fixture);

        using var retry = new MemoryStream("abcdefgh"u8.ToArray());
        var validations = 0;
        await UploadSmallBlocksAsync(fixture, retry, 8, _ =>
        {
            validations++;
            Assert.AreEqual(8L, retry.Position);
            return Task.CompletedTask;
        });

        Assert.AreEqual(1, validations);
        Assert.AreEqual(2, fixture.Server.Requests.Count(IsStage));
        Assert.AreEqual(1, fixture.Server.Requests.Count(IsCommit));
        Assert.AreEqual("abcdefgh", fixture.GetContent(Key));
        Assert.AreEqual(0, fixture.UncommittedBlockCount(Key));
    }

    private static async Task FailAtEofAsync(AzureBlobProtocolFixture fixture)
    {
        var failure = new IOException("Terminal source read failed");
        using var failing = new CountingNonSeekableReadStream(new MemoryStream("abcdefgh"u8.ToArray()), count =>
        {
            if (count == 0) { throw failure; }
        });
        var caught = await Assert.ThrowsExactlyAsync<IOException>(
            () => UploadSmallBlocksAsync(fixture, failing, 8, UnexpectedCommit));

        Assert.AreSame(failure, caught);
        Assert.IsTrue(fixture.Server.Requests.Any(IsStage));
        Assert.IsFalse(fixture.Server.Requests.Any(IsCommit));
        Assert.IsNull(fixture.GetContent(Key));
    }

    [TestMethod]
    public async Task RetryStagesOnlyTheChangedBlockEvenWhenTheLengthMatches()
    {
        await using var fixture = new AzureBlobProtocolFixture();
        await FailAtEofAsync(fixture);
        using var retry = new MemoryStream("abcdWXYZ"u8.ToArray());
        await UploadSmallBlocksAsync(fixture, retry, 8, _ => Task.CompletedTask);
        var blocks = fixture.Server.Requests.Where(IsStage).ToArray();
        Assert.HasCount(3, blocks);
        CollectionAssert.AreEqual("WXYZ"u8.ToArray(), blocks[^1].Body);
        Assert.AreNotEqual(blocks[1].Target, blocks[2].Target);
        Assert.AreEqual("abcdWXYZ", fixture.GetContent(Key));
        Assert.AreEqual(0, fixture.UncommittedBlockCount(Key));
    }

    [TestMethod]
    public async Task FullBlockQuotaRefusesNewContentWithoutDiscardingTheOriginal()
    {
        await using var fixture = new AzureBlobProtocolFixture { UncommittedBlockLimit = 2 };
        await FailAtEofAsync(fixture);
        using var changed = new MemoryStream("abcdWXYZ"u8.ToArray());
        var failure = await Assert.ThrowsExactlyAsync<Azure.RequestFailedException>(
            () => UploadSmallBlocksAsync(fixture, changed, 8, UnexpectedCommit));
        Assert.AreEqual(409, failure.Status);
        Assert.AreEqual(2, fixture.UncommittedBlockCount(Key));
        Assert.IsFalse(fixture.Server.Requests.Any(IsCommit));
        Assert.IsFalse(fixture.Server.Requests.Any(request => request.Method == "DELETE"));
        Assert.IsNull(fixture.GetContent(Key));

        using var retry = new MemoryStream("abcdefgh"u8.ToArray());
        await UploadSmallBlocksAsync(fixture, retry, 8, _ => Task.CompletedTask);
        Assert.AreEqual("abcdefgh", fixture.GetContent(Key));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ForeignBlocksPreventPublicationAndAreNeverRemoved(bool duringCommit)
    {
        await using var fixture = new AzureBlobProtocolFixture();
        var blob = fixture.Store.GetContext().ContainerClient.GetBlockBlobClient($"scope/{Key}");
        var foreignId = Convert.ToBase64String(new byte[48]);

        async Task StageForeignBlockAsync(CancellationToken cancellationToken)
        {
            using var foreign = new MemoryStream("abcd"u8.ToArray());
            await blob.StageBlockAsync(foreignId, foreign, cancellationToken: cancellationToken);
        }

        if (!duringCommit) { await StageForeignBlockAsync(default); }
        using var source = new MemoryStream("abcdefgh"u8.ToArray());
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            UploadSmallBlocksAsync(fixture, source, source.Length, duringCommit ? StageForeignBlockAsync : UnexpectedCommit));

        Assert.AreEqual(duringCommit ? 3 : 1, fixture.UncommittedBlockCount(Key));
        Assert.AreEqual(duringCommit ? 3 : 1, fixture.Server.Requests.Count(IsStage));
        Assert.IsFalse(fixture.Server.Requests.Any(IsCommit));
        Assert.IsFalse(fixture.Server.Requests.Any(request => request.Method == "DELETE"));
        Assert.IsNull(fixture.GetContent(Key));
    }

    [TestMethod]
    public async Task AnotherWriterSharingTheOwnerKeyCannotLoseNewlyStagedContent()
    {
        await using var fixture = new AzureBlobProtocolFixture();
        using var first = new MemoryStream("abcdefgh"u8.ToArray());
        using var other = new MemoryStream("abcdWXYZ"u8.ToArray());
        var interruption = new IOException("Second writer stopped before publication.");

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            UploadSmallBlocksAsync(fixture, first, first.Length, async _ =>
            {
                var failure = await Assert.ThrowsExactlyAsync<IOException>(() =>
                    UploadSmallBlocksAsync(fixture, other, other.Length, _ => throw interruption));
                Assert.AreSame(interruption, failure);
            }));

        Assert.AreEqual(3, fixture.UncommittedBlockCount(Key));
        Assert.IsFalse(fixture.Server.Requests.Any(IsCommit));
        Assert.IsFalse(fixture.Server.Requests.Any(request => request.Method == "DELETE"));
        Assert.IsNull(fixture.GetContent(Key));
    }

    [TestMethod]
    public async Task ConcurrentUploadCanWinWithoutMixingBytesOrBeingReplaced()
    {
        await using var fixture = new AzureBlobProtocolFixture();
        using var first = new MemoryStream("abcdefgh"u8.ToArray());
        using var winner = new MemoryStream("abcdWXYZ"u8.ToArray());
        var failure = await Assert.ThrowsExactlyAsync<Azure.RequestFailedException>(() =>
            UploadSmallBlocksAsync(fixture, first, first.Length, _ =>
                UploadSmallBlocksAsync(fixture, winner, winner.Length, _ => Task.CompletedTask)));

        Assert.AreEqual(412, failure.Status);
        Assert.AreEqual("abcdWXYZ", fixture.GetContent(Key));
        Assert.AreEqual(0, fixture.UncommittedBlockCount(Key));
        Assert.IsFalse(fixture.Server.Requests.Any(request => request.Method == "DELETE"));
    }

    [TestMethod]
    public async Task ReuseRejectsAValidBlockIdWhoseStagedLengthHasChanged()
    {
        await using var fixture = new AzureBlobProtocolFixture();
        await FailAtEofAsync(fixture);
        var blob = fixture.Store.GetContext().ContainerClient.GetBlockBlobClient($"scope/{Key}");
        var list = await blob.GetBlockListAsync(BlockListTypes.Uncommitted);
        var existingId = list.Value.UncommittedBlocks.First().Name;
        using var truncated = new MemoryStream("x"u8.ToArray());
        await blob.StageBlockAsync(existingId, truncated);

        using var retry = new MemoryStream("abcdefgh"u8.ToArray());
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            UploadSmallBlocksAsync(fixture, retry, retry.Length, UnexpectedCommit));

        Assert.AreEqual(2, fixture.UncommittedBlockCount(Key));
        Assert.AreEqual(3, fixture.Server.Requests.Count(IsStage));
        Assert.IsFalse(fixture.Server.Requests.Any(IsCommit));
        Assert.IsNull(fixture.GetContent(Key));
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
    public async Task CancellationAtEofDuringReuseLeavesAllBlocksPendingWithoutRetransmission()
    {
        await using var fixture = new AzureBlobProtocolFixture();
        await FailAtEofAsync(fixture);
        using var cancellation = new CancellationTokenSource();
        using var source = new CountingNonSeekableReadStream(new MemoryStream("abcdefgh"u8.ToArray()), count =>
        {
            if (count == 0) { cancellation.Cancel(); }
        });

        var failure = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            UploadSmallBlocksAsync(fixture, source, 8, UnexpectedCommit, cancellation.Token));

        Assert.AreEqual(cancellation.Token, failure.CancellationToken);
        Assert.AreEqual(2, fixture.UncommittedBlockCount(Key));
        Assert.AreEqual(2, fixture.Server.Requests.Count(IsStage));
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

    private static Task<ETag> UploadSmallBlocksAsync
    (
        AzureBlobProtocolFixture fixture,
        Stream source,
        long length,
        Func<CancellationToken, Task> beforeCommit,
        CancellationToken cancellationToken = default
    ) =>
        AzureStagedUpload.UploadAsync
        (
            fixture.Store.GetContext().ContainerClient.GetBlockBlobClient($"scope/{Key}"),
            source, length, ContentType, Metadata, beforeCommit, AzureTestServices.TemporaryContent, 4, cancellationToken,
            fixture.ProgressDirectory.FullName
        );

    private static bool IsStage(HttpTestRequest request) =>
        request.Method == "PUT" && request.Target.Contains("comp=block", StringComparison.Ordinal) && !IsCommit(request);

    private static bool IsCommit(HttpTestRequest request) =>
        request.Method == "PUT" && request.Target.Contains("comp=blocklist", StringComparison.Ordinal);
}
