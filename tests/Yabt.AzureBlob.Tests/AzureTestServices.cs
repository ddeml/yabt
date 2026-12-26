using Microsoft.Extensions.DependencyInjection;
using Yabt.Common;

namespace Yabt.AzureBlob.Tests;

[TestClass]
public sealed class AzureTestServices
{
    private static readonly ServiceProvider Services =
        new ServiceCollection().AddYabtTemporaryContent().BuildServiceProvider();

    internal static ITemporaryContentFactory TemporaryContent =>
        Services.GetRequiredService<ITemporaryContentFactory>();

    [AssemblyCleanup]
    public static void DisposeServices() => Services.Dispose();
}
