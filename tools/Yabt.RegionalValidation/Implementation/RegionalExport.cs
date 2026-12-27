using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Yabt.RegionalValidation.Implementation;

internal sealed class RegionalExport : IDisposable
{
    private readonly Stream _destination;
    private readonly IncrementalHash _hash;
    private readonly long _limit;
    internal int Count { get; private set; }
    internal long Bytes { get; private set; }
    internal long Written { get; private set; }

    internal RegionalExport(Stream destination, byte[] key, ValidationPlan plan, RegionalPermit permit)
    {
        _destination = destination;
        _limit = permit.Reserve.Export;
        _hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        WriteLine(new
        {
            Schema = "yabt.regional.v1",
            plan.RunId,
            plan.StoreIdentity,
            plan.ArchiveId,
            plan.LivePrefix,
            permit.Stage,
        });
    }

    internal void Append(RegionalDigest digest)
    {
        WriteLine(digest);
        Count++;
        Bytes = checked(Bytes + digest.Length);
    }

    internal void Finish()
    {
        var totals = FormattableString.Invariant($"{Count}\n{Bytes}\n");
        _hash.AppendData(Encoding.ASCII.GetBytes(totals));
        WriteLine(new { Count, Bytes, Mac = Convert.ToHexString(_hash.GetHashAndReset()) }, authenticate: false);
    }

    private void WriteLine<T>(T row, bool authenticate = true)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(row);
        if (data.Length >= 65536 || data.Length + 1 > _limit - Written)
        {
            throw new InvalidOperationException("Regional export size limit reached.");
        }

        if (authenticate)
        {
            _hash.AppendData(data);
            _hash.AppendData("\n"u8);
        }

        _destination.Write(data);
        _destination.WriteByte((byte)'\n');
        Written += data.Length + 1;
    }

    public void Dispose() => _hash.Dispose();
}
