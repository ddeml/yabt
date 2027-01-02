using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yabt.Common;
using Yabt.RegionalValidation.Implementation;

if (args is ["probe-volume"]) { return await RegionalVolumeProbe.RunAsync(); }

if (args is not (["init" or "status", _, _, _] or ["arm", _, _, _, _] or ["run", _, _, _, _, _, _, _]))
{
    Console.Error.WriteLine("probe-volume | init|status|arm|run PLAN LEDGER KEY [PERMIT | ATTEMPT NONCE SAS_FILE OUTPUT]");
    return 2;
}

var json = new JsonSerializerOptions
{
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    AllowDuplicateProperties = false,
};
byte[]? key = null;
try
{
    var plan = JsonSerializer.Deserialize<ValidationPlan>(await ReadAsync(args[1], 8 << 20), json)!;
    key = await ReadAsync(args[3], 32);
    using var ledger = new RegionalLedger(args[2], plan, key, enroll: args[0] == "init");
    if (args[0] == "arm")
    {
        var permit = JsonSerializer.Deserialize<RegionalPermit>(await ReadAsync(args[4], 64 << 10), json)!;
        ledger.Arm(permit, TimeProvider.System);
    }
    else if (args[0] == "run")
    {
        var attempt = int.Parse(args[4], CultureInfo.InvariantCulture);
        var nonce = Guid.ParseExact(args[5], "D");
        var sas = Encoding.UTF8.GetString(await ReadAsync(args[6], 8192));
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        using var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            MaxConnectionsPerServer = 1,
            ConnectTimeout = TimeSpan.FromSeconds(30),
        });
        var result = await RegionalWorker.RunAsync
        (
            ledger, attempt, nonce, key, sas, args[7], client, TimeProvider.System, cancellation.Token
        );
        Console.WriteLine(result);
    }

    Console.WriteLine(ledger.Status());
    return 0;
}
catch (Exception error)
{
    // Never log a SAS, path, returned XML, configuration or request URI.
    Console.Error.WriteLine($"Regional validation stopped ({error.GetType().Name}). Reconcile the ledger.");
    return 1;
}
finally
{
    if (key != null) { CryptographicOperations.ZeroMemory(key); }
}

static async Task<byte[]> ReadAsync(string path, int maximum)
{
    await using var stream = File.OpenRead(path);
    return await SmallDocument.ReadAllBytesAsync(stream, maximum, "regional input");
}
