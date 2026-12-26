using System.Security.Cryptography;
using Azure.Storage.Blobs.Specialized;
using Yabt.AzureBlob.Implementation;
using Yabt.Common;

namespace Yabt.AzureBlob.Tests;

[TestClass]
public sealed class AzureBlockIdentityTests
{
    [TestMethod]
    public async Task ReopeningPrivateStateReusesTheIdentityOnlyWithinTheOriginalScope()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var keys = await Task.WhenAll
            (
                Enumerable.Range(0, 8).Select(_ => AzureBlockIdentity.LoadOwnerKeyAsync(directory.FullName, default))
            );
            var reopened = await AzureBlockIdentity.LoadOwnerKeyAsync(directory.FullName, default);
            Assert.HasCount(1, directory.GetFiles());
            var client = new BlockBlobClient(new Uri("https://example.invalid/container/file"));
            var other = new BlockBlobClient(new Uri("https://example.invalid/container/other"));
            var hash = SHA256.HashData("abcd"u8);
            var identity = new AzureBlockIdentity(client, reopened);
            var id = identity.Create(0, hash);
            Assert.AreEqual(48, Convert.FromBase64String(id).Length);
            foreach (var key in keys)
            {
                Assert.AreEqual(id, new AzureBlockIdentity(client, key).Create(0, hash));
            }
            Assert.AreNotEqual(id, identity.Create(1, hash));
            Assert.AreNotEqual(id, new AzureBlockIdentity(other, reopened).Create(0, hash));
            Assert.AreNotEqual(id, new AzureBlockIdentity(client, RandomNumberGenerator.GetBytes(32)).Create(0, hash));
            Assert.AreNotEqual(id, identity.Create(0, SHA256.HashData("abce"u8)));

            var file = directory.GetFiles().Single().FullName;
            await File.WriteAllBytesAsync(file, [1]);
            await Assert.ThrowsExactlyAsync<InvalidDataException>
            (
                () => AzureBlockIdentity.LoadOwnerKeyAsync(directory.FullName, default)
            );
            Assert.AreEqual(1L, new FileInfo(file).Length);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task RejectsOverlapBeforeCreatingPrivateState()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var operation = TemporaryStorageValidation.BeginOperation(_ => throw new IOException("overlap"));
        await Assert.ThrowsExactlyAsync<IOException>(() => AzureBlockIdentity.LoadOwnerKeyAsync(path, default));
        Assert.IsFalse(Directory.Exists(path));
    }
}
