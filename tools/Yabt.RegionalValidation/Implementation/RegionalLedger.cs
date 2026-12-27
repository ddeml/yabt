using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Yabt.RegionalValidation.Implementation;

// One protected, durable database for the entire job. A fresh worker cannot
// create or replenish the allowance. No SQLite WAL or pooled connections.
internal sealed class RegionalLedger : IDisposable
{
    private sealed record State
    (
        RegionalAllowance Total,
        RegionalAllowance Sample,
        RegionalPermit? Permit = null,
        string Phase = "initial",
        bool SamplePassed = false,
        int? ObservedInventoryCount = null,
        long? ObservedInventoryBytes = null
    );

    private readonly byte[] _key;
    private readonly string _scope;
    private readonly SqliteConnection _database;
    internal ValidationPlan Plan { get; }

    internal RegionalLedger(string path, ValidationPlan plan, byte[] key, bool enroll = false)
    {
        plan.Validate();
        if (key.Length != 32 || !key.AsSpan().ContainsAnyExcept((byte)0))
        {
            throw new InvalidDataException("A private random 32-byte key is required.");
        }

        Plan = plan;
        _key = key;
        _scope = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(plan)));
        if (enroll)
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }

        _database = new(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(path),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());

        try
        {
            _database.Open();
            using var setup = _database.CreateCommand();
            setup.CommandText = "PRAGMA synchronous=FULL; PRAGMA trusted_schema=OFF;";
            setup.ExecuteNonQuery();
            if (enroll)
            {
                setup.CommandText = """
                    CREATE TABLE ledger (id INTEGER PRIMARY KEY CHECK(id=1), data BLOB, mac BLOB);
                    CREATE TABLE evidence (path TEXT PRIMARY KEY, data BLOB, mac BLOB) WITHOUT ROWID;
                    """;
                setup.ExecuteNonQuery();
                Write(new(plan.Preflight, plan.Preflight), null);
            }

            _ = Read();
        }
        catch
        {
            _database.Dispose();
            throw;
        }
    }

    internal string Status()
    {
        var state = Read();
        return JsonSerializer.Serialize(new
        {
            Plan.RunId, state.Phase, state.SamplePassed, state.Total, state.Sample,
            state.ObservedInventoryCount, state.ObservedInventoryBytes,
            state.Permit?.Attempt, state.Permit?.Stage, state.Permit?.StopUtc,
            ReservedEuro = Plan.ReservedEuro(state.Total),
        });
    }

    internal void Arm(RegionalPermit permit, DateTimeOffset now)
    {
        permit.Validate(Plan, now);
        using var transaction = _database.BeginTransaction(deferred: false);
        var state = Read(transaction);
        if (permit.Attempt != state.Total.Launches + 1 ||
            (state.Permit is not null && state.Permit.StopUtc >= now) ||
            state.Phase == "complete" || state.SamplePassed != (permit.Stage == "full"))
        {
            throw new InvalidOperationException("Duplicate, premature or out-of-order dispatch.");
        }

        var sample = permit.Stage == "sample" ? state.Sample.Plus(permit.Reserve) : state.Sample;
        var total = state.Total.Plus(permit.Reserve);
        sample.Validate(Plan, sample: true);
        total.Validate(Plan, sample: false);
        Write(state with { Total = total, Sample = sample, Permit = permit, Phase = "armed" }, transaction);
        transaction.Commit();
    }

    internal RegionalPermit Claim(int attempt, DateTimeOffset now)
    {
        using var transaction = _database.BeginTransaction(deferred: false);
        var state = Read(transaction);
        var permit = state.Permit;
        if (permit is null || state.Phase != "armed" || permit.Attempt != attempt ||
            now < permit.StartUtc || now >= permit.StopUtc ||
            (permit.StopUtc - now).TotalSeconds <= permit.ForecastSeconds)
        {
            throw new InvalidOperationException("No valid unused authorization for this attempt.");
        }

        Write(state with { Phase = "running" }, transaction);
        transaction.Commit();
        return permit;
    }

    // Pin the first complete discovery before reading any payload. A failed
    // sample cannot reopen the discovery interval on another dispatch.
    internal void PinInventory(RegionalPermit permit, int count, long bytes, DateTimeOffset now)
    {
        using var transaction = _database.BeginTransaction(deferred: false);
        var state = Read(transaction);
        if (state.Permit != permit || state.Phase != "running" || now < permit.StartUtc || now >= permit.StopUtc)
        {
            throw new InvalidOperationException("Expired or superseded attempt.");
        }

        if (state.ObservedInventoryCount is null && state.ObservedInventoryBytes is null &&
            permit.Stage == "sample" && count >= Plan.InventoryCount && count <= Plan.MaximumInventoryCount &&
            bytes >= Plan.InventoryBytes && bytes <= Plan.MaximumInventoryBytes)
        {
            Write(state with { ObservedInventoryCount = count, ObservedInventoryBytes = bytes }, transaction);
        }
        else if (count != state.ObservedInventoryCount || bytes != state.ObservedInventoryBytes)
        {
            throw new InvalidDataException("Inventory count or size changed.");
        }

        transaction.Commit();
    }

    internal void Finish(RegionalPermit permit, DateTimeOffset now)
    {
        using var transaction = _database.BeginTransaction(deferred: false);
        var state = Read(transaction);
        if (state.Permit != permit || state.Phase != "running" || now < permit.StartUtc || now >= permit.StopUtc ||
            state.ObservedInventoryCount is null || state.ObservedInventoryBytes is null)
        {
            throw new InvalidOperationException("Expired or superseded attempt.");
        }

        Write(state with
        {
            Phase = permit.Stage == "sample" ? "sample-passed" : "complete",
            SamplePassed = true,
        }, transaction);
        transaction.Commit();
    }

    internal RegionalDigest? Find(RegionalBlob blob)
    {
        using var command = _database.CreateCommand();
        command.CommandText = "SELECT data, mac FROM evidence WHERE path=$path";
        command.Parameters.AddWithValue("$path", blob.Key);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) { return null; }

        var row = Decode<RegionalDigest>(reader, "row");
        if (row.Key != blob.Key) { throw new InvalidDataException("Evidence key mismatch."); }
        return row.Version == blob.Version && row.Length == blob.Length ? row : null;
    }

    internal void Save(IEnumerable<RegionalDigest> rows)
    {
        using var transaction = _database.BeginTransaction();
        using var command = _database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR REPLACE INTO evidence VALUES($path, $data, $mac)";
        foreach (var row in rows)
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$path", row.Key);
            Encode(command, row, "row");
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private State Read(SqliteTransaction? transaction = null)
    {
        using var command = _database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT data, mac FROM ledger WHERE id=1";
        using var reader = command.ExecuteReader();
        if (!reader.Read()) { throw new InvalidDataException("Missing authorization ledger."); }
        return Decode<State>(reader, "state");
    }

    private void Write(State state, SqliteTransaction? transaction)
    {
        using var command = _database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR REPLACE INTO ledger VALUES(1, $data, $mac)";
        Encode(command, state, "state");
        command.ExecuteNonQuery();
    }

    private byte[] Authenticate(byte[] bytes, string domain)
    {
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, _key);
        hash.AppendData(Encoding.ASCII.GetBytes("regional-ledger-v1\0" + domain + "\0" + _scope));
        hash.AppendData(bytes);
        return hash.GetHashAndReset();
    }

    private void Encode<T>(SqliteCommand command, T value, string domain)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        command.Parameters.AddWithValue("$data", bytes);
        command.Parameters.AddWithValue("$mac", Authenticate(bytes, domain));
    }

    private T Decode<T>(SqliteDataReader reader, string domain)
    {
        var bytes = (byte[])reader[0];
        if (!CryptographicOperations.FixedTimeEquals((byte[])reader[1], Authenticate(bytes, domain)))
        {
            throw new InvalidDataException("Ledger authentication or scope check failed.");
        }

        return JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException("Invalid ledger record.");
    }

    public void Dispose() => _database.Dispose();
}
