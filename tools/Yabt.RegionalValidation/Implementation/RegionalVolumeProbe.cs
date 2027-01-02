using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Yabt.RegionalValidation.Implementation;

// Synthetic test on the current temporary volume. Never open a live ledger.
internal static class RegionalVolumeProbe
{
    private const string Prefix = "yabt-volume-";
    private const string WriterVariable = "YABT_VOLUME_PROBE_WRITER";

    internal static async Task<int> RunAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            if (Environment.GetEnvironmentVariable(WriterVariable) is { } folder)
            {
                await WriteAsync(folder, timeout.Token);
                return 1; // A normal writer exit is never a successful crash test.
            }

            var root = Directory.CreateTempSubdirectory(Prefix);
            long journalBytes;
            try { journalBytes = await CheckAsync(root, timeout.Token); }
            finally { root.Delete(recursive: true); }

            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Probe = "sqlite-process-crash",
                Journal = "delete",
                Synchronous = "extra",
                CrossProcessLocks = true,
                RollbackJournalBytes = journalBytes,
                RollbackAndReopen = true,
                IntegrityCheck = "ok",
                PowerLossVerified = false,
                CrossHostVerified = false,
                AntiRollbackVerified = false,
            }));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Volume probe failed ({error.GetType().Name}).");
            return 1;
        }
    }

    private static async Task<long> CheckAsync(DirectoryInfo root, CancellationToken token)
    {
        var host = Environment.ProcessPath ?? throw new InvalidOperationException();
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(host), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(typeof(RegionalVolumeProbe).Assembly.Location);
        }
        start.ArgumentList.Add("probe-volume");
        start.Environment[WriterVariable] = root.Name;

        using var writer = Process.Start(start) ?? throw new InvalidOperationException();
        string path;
        try
        {
            var name = await writer.StandardOutput.ReadLineAsync().WaitAsync(token);
            if (!Guid.TryParseExact(name, "N", out _)) { throw new InvalidDataException(); }
            path = Path.Combine(root.FullName, name + ".db");
            using var reader = Open(path);
            CheckMarker(reader, 1);
            RequireBusy(reader, "BEGIN IMMEDIATE");
            await writer.StandardInput.WriteLineAsync("spill");
            if (await writer.StandardOutput.ReadLineAsync().WaitAsync(token) != "dirty")
            {
                throw new InvalidDataException();
            }

            // Dirty pages have left the writer's cache. An exclusive lock
            // must now prevent even a separate reader seeing partial data.
            RequireBusy(reader, "SELECT value FROM marker");
            if (writer.HasExited) { throw new InvalidOperationException(); }
            writer.Kill();
            await writer.WaitForExitAsync(token);
            if (writer.ExitCode == 0) { throw new InvalidOperationException(); }
        }
        finally
        {
            if (!writer.HasExited)
            {
                writer.Kill();
                await writer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }

        // Check before reopening. SQLite recovers and removes the journal on access.
        var journalBytes = new FileInfo(path + "-journal").Length;
        if (journalBytes <= 512) { throw new InvalidDataException(); }
        using (var recovered = Open(path))
        {
            CheckMarker(recovered, 1);
            if (Execute(recovered, "PRAGMA integrity_check") is not "ok") { throw new InvalidDataException(); }
            Execute(recovered, "UPDATE marker SET value=3");
        }
        using var reopened = Open(path);
        CheckMarker(reopened, 3);
        return journalBytes;
    }

    private static async Task WriteAsync(string folder, CancellationToken token)
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected ||
            !folder.StartsWith(Prefix, StringComparison.Ordinal) || Path.GetFileName(folder) != folder)
        {
            throw new InvalidOperationException();
        }
        var name = Guid.NewGuid().ToString("N");
        var path = Path.Combine(Path.GetTempPath(), folder, name + ".db");
        using (File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        using var database = Open(path);
        Execute(database, """
            CREATE TABLE marker(value INTEGER);
            CREATE TABLE padding(data BLOB);
            INSERT INTO padding VALUES(zeroblob(262144));
            INSERT INTO marker VALUES(1);
            BEGIN IMMEDIATE;
            UPDATE marker SET value=2;
            """);
        Console.WriteLine(name);
        if (await Console.In.ReadLineAsync(token) != "spill") { throw new InvalidOperationException(); }
        Execute(database, """
            PRAGMA cache_size=5;
            PRAGMA cache_spill=ON;
            UPDATE padding SET data=randomblob(262144);
            """);
        Console.WriteLine("dirty");
        // The parent kills this process here. EOF releases it if the parent dies.
        await Console.In.ReadLineAsync(token);
    }

    private static SqliteConnection Open(string path)
    {
        var database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 1,
        }.ToString());
        try
        {
            database.Open();
            RegionalLedger.ConfigureStorage(database);
            return database;
        }
        catch
        {
            database.Dispose();
            throw;
        }
    }

    private static object? Execute(SqliteConnection database, string sql)
    {
        using var command = database.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static void CheckMarker(SqliteConnection database, long expected)
    {
        if (Execute(database, "SELECT value FROM marker") is not long value || value != expected ||
            Execute(database, "SELECT data=zeroblob(262144) FROM padding") is not 1L)
        {
            throw new InvalidDataException();
        }
    }

    private static void RequireBusy(SqliteConnection database, string sql)
    {
        try { Execute(database, sql); }
        catch (Exception error)
        {
            if (error is SqliteException { SqliteErrorCode: 5 }) { return; }
            throw;
        }
        throw new InvalidOperationException("Conflicting SQLite access succeeded.");
    }
}
