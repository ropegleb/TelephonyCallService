using Microsoft.Data.Sqlite;

namespace TelephonyCallService;

public class SessionRepository
{
    public static readonly TimeSpan Retention = TimeSpan.FromHours(1);
    private readonly string _connectionString;

    public SessionRepository(IConfiguration config)
    {
        var dbPath = config["Database:Path"] ?? "data/sessions.db";
        _connectionString = $"Data Source={dbPath}";
        EnsureTable();
    }

    private void EnsureTable()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        using var transaction = conn.BeginTransaction();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS from_store (
                xi         TEXT PRIMARY KEY,
                from_      TEXT NOT NULL,
                updated_at INTEGER NOT NULL DEFAULT 0,
                is_cdr     INTEGER NOT NULL DEFAULT 0
            )
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('from_store') WHERE name = 'is_cdr'";
        if ((long)cmd.ExecuteScalar()! == 0)
        {
            cmd.CommandText = "ALTER TABLE from_store ADD COLUMN is_cdr INTEGER NOT NULL DEFAULT 0";
            cmd.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public bool Save(string xi, string? from)
    {
        // Acknowledge legacy requests with missing From, but never erase a known number.
        return !string.IsNullOrWhiteSpace(from) && Upsert([(xi, from)], false) > 0;
    }

    public int SaveCdr(IReadOnlyList<(string Xi, string From)> records) => Upsert(records, true);

    private int Upsert(IReadOnlyList<(string Xi, string From)> records, bool isCdr)
    {
        if (records.Count == 0) return 0;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var transaction = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        // Old Call Setup Rules can post stale global variables after a valid CDR.
        cmd.CommandText = """
            INSERT INTO from_store (xi, from_, updated_at, is_cdr) VALUES ($xi, $from, $now, $cdr)
            ON CONFLICT(xi) DO UPDATE SET
                from_ = excluded.from_, updated_at = excluded.updated_at, is_cdr = excluded.is_cdr
            WHERE excluded.is_cdr = 1 OR from_store.is_cdr = 0 OR from_store.updated_at < $cutoff
            """;
        var xiParam = cmd.Parameters.Add("$xi", SqliteType.Text);
        var fromParam = cmd.Parameters.Add("$from", SqliteType.Text);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$cdr", isCdr);
        cmd.Parameters.AddWithValue("$cutoff", now - (long)Retention.TotalSeconds);
        var saved = 0;
        foreach (var (xi, from) in records)
        {
            xiParam.Value = xi;
            fromParam.Value = from;
            saved += cmd.ExecuteNonQuery();
        }
        transaction.Commit();
        return saved;
    }

    public string? GetFrom(string xi)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT from_ FROM from_store WHERE xi = $xi";
        cmd.Parameters.AddWithValue("$xi", xi);
        var result = cmd.ExecuteScalar();
        return result as string;
    }

    public int DeleteOlderThan(TimeSpan age)
    {
        var cutoff = DateTimeOffset.UtcNow.Subtract(age).ToUnixTimeSeconds();
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM from_store WHERE updated_at < $cutoff";
        cmd.Parameters.AddWithValue("$cutoff", cutoff);
        return cmd.ExecuteNonQuery();
    }
}
