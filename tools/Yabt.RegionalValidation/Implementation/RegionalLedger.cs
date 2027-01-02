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
        Guid[] UsedNonces,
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
            ConfigureStorage(_database);
            if (enroll)
            {
                using var setup = _database.CreateCommand();
                setup.CommandText = """
                    CREATE TABLE ledger (id INTEGER PRIMARY KEY CHECK(id=1), data BLOB, mac BLOB);
                    CREATE TABLE evidence (path TEXT PRIMARY KEY, data BLOB, mac BLOB) WITHOUT ROWID;
                    """;
                setup.ExecuteNonQuery();
                Write(new(plan.Preflight, plan.Preflight, []), null);
            }

            _ = Read();
        }
        catch
        {
            _database.Dispose();
            throw;
        }
    }

    internal static void ConfigureStorage(SqliteConnection database)
    {
        using var setup = database.CreateCommand();
        setup.CommandText = "PRAGMA synchronous=EXTRA; PRAGMA trusted_schema=OFF;";
        setup.ExecuteNonQuery();
        setup.CommandText = "PRAGMA synchronous";
        if (setup.ExecuteScalar() is not 3L)
        {
            throw new InvalidDataException("Regional ledger requires SQLite EXTRA synchronization.");
        }

        setup.CommandText = "PRAGMA journal_mode";
        if (setup.ExecuteScalar() is not "delete")
        {
            throw new InvalidDataException("Regional ledger requires SQLite DELETE rollback journaling.");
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
            state.Permit?.ReleaseByUtc, state.Permit?.Nonce, Plan.PreflightStartedUtc,
            ReservedEuro = Plan.ReservedEuro(state.Total),
        });
    }

    internal void Arm(RegionalPermit permit, TimeProvider clock)
    {
        using var transaction = _database.BeginTransaction(deferred: false);
        var state = Read(transaction);
        permit.Validate(Plan, clock.GetUtcNow());
        if (permit.Attempt != state.Total.Launches + 1 || state.UsedNonces.Contains(permit.Nonce) ||
            permit.ReleasedNonce != state.Permit?.Nonce ||
            (state.Permit is not null && permit.CheckedUtc < state.Permit.ReleaseByUtc) ||
            state.Phase == "complete" || state.SamplePassed != (permit.Stage == "full"))
        {
            throw new InvalidOperationException("Duplicate, premature or out-of-order dispatch.");
        }

        // Credit is net of earlier reservations and other subscription obligations.
        if (permit.UncommittedCreditEuro < RegionalAllowance.EmergencyLimitEuro - Plan.ReservedEuro(state.Total))
        {
            throw new InvalidOperationException("Insufficient uncommitted credit through release.");
        }

        var sample = permit.Stage == "sample" ? state.Sample.Plus(permit.Reserve) : state.Sample;
        var total = state.Total.Plus(permit.Reserve);
        sample.Validate(Plan, sample: true);
        total.Validate(Plan, sample: false);
        Write(state with
        {
            Total = total, Sample = sample, Permit = permit, Phase = "armed",
            UsedNonces = [.. state.UsedNonces, permit.Nonce],
        }, transaction);
        permit.Validate(Plan, clock.GetUtcNow());
        transaction.Commit();
        // A slow flush can consume the launch window. Keep the reservation.
        permit.Validate(Plan, clock.GetUtcNow());
    }

    internal RegionalPermit Claim(int attempt, Guid nonce, TimeProvider clock)
    {
        using var transaction = _database.BeginTransaction(deferred: false);
        var state = Read(transaction);
        var permit = state.Permit;
        if (permit is null || state.Phase != "armed" || permit.Attempt != attempt || permit.Nonce != nonce)
        {
            throw new InvalidOperationException("No valid unused authorization for this attempt.");
        }

        permit.CheckWindow(clock, starting: true);
        Write(state with { Phase = "running" }, transaction);
        permit.CheckWindow(clock, starting: true);
        transaction.Commit();
        permit.CheckWindow(clock, starting: true);
        return permit;
    }

    private State ReadRunning(RegionalPermit permit, SqliteTransaction transaction, TimeProvider clock)
    {
        var state = Read(transaction);
        if (state.Permit != permit || state.Phase != "running")
        {
            throw new InvalidOperationException("Superseded or inactive attempt.");
        }
        permit.CheckWindow(clock);
        return state;
    }

    // Pin the first complete discovery before reading any payload. A failed
    // sample cannot reopen the discovery interval on another dispatch.
    internal void PinInventory(RegionalPermit permit, int count, long bytes, TimeProvider clock)
    {
        using var transaction = _database.BeginTransaction(deferred: false);
        var state = ReadRunning(permit, transaction, clock);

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

        permit.CheckWindow(clock);
        transaction.Commit();
    }

    internal void Finish(RegionalPermit permit, TimeProvider clock)
    {
        using var transaction = _database.BeginTransaction(deferred: false);
        var state = ReadRunning(permit, transaction, clock);
        if (state.ObservedInventoryCount is null || state.ObservedInventoryBytes is null)
        {
            throw new InvalidOperationException("Expired or superseded attempt.");
        }

        Write(state with
        {
            Phase = permit.Stage == "sample" ? "sample-passed" : "complete",
            SamplePassed = true,
        }, transaction);
        permit.CheckWindow(clock);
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

    internal void Save(RegionalPermit permit, IEnumerable<RegionalDigest> rows, TimeProvider clock)
    {
        using var transaction = _database.BeginTransaction(deferred: false);
        _ = ReadRunning(permit, transaction, clock);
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

        permit.CheckWindow(clock);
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
