using Dapper;
using Npgsql;

namespace Inventory.Sync
{
    /// <summary>The state of the sync for the app's status line (Database/sync_outbox.sql, fn_sync_status).</summary>
    public sealed record SyncStatusInfo(long Pending, long Failing, DateTime? OldestPendingUtc,
                                        DateTime? LastSuccessUtc, string? LastError, DateTime? LastErrorUtc)
    {
        /// <summary>The last cycle ended with an error (newer than the last success).</summary>
        public bool HasError => LastError is not null && (LastSuccessUtc is null || LastErrorUtc >= LastSuccessUtc);

        /// <summary>"Last sync 2 min ago · 0 pending", or the error.</summary>
        public string Describe(DateTime nowUtc)
        {
            var last = LastSuccessUtc is { } s ? $"Last sync {Ago(nowUtc - s)}" : "Not synced yet";
            var pending = Failing > 0 ? $"{Pending} pending ({Failing} refused)" : $"{Pending} pending";
            return HasError ? $"{last} · {pending} · Error: {LastError}" : $"{last} · {pending}";
        }

        private static string Ago(TimeSpan t) =>
            t.TotalMinutes < 1 ? "just now"
            : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min ago"
            : t.TotalDays < 1 ? $"{(int)t.TotalHours} h ago"
            : $"{(int)t.TotalDays} days ago";
    }

    public static class SyncStatus
    {
        /// <summary>Null when this database has no sync yet (sync_outbox.sql not applied).</summary>
        public static async Task<SyncStatusInfo?> ReadAsync(string connectionString, CancellationToken ct = default)
        {
            await using var db = await SyncDb.OpenAsync(connectionString, ct);
            try
            {
                return await db.QuerySingleOrDefaultAsync<SyncStatusInfo>(
                    """
                    SELECT pending AS Pending, failing AS Failing, oldest_pending AS OldestPendingUtc,
                           last_success_at AS LastSuccessUtc, last_error AS LastError, last_error_at AS LastErrorUtc
                    FROM fn_sync_status()
                    """);
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedFunction)
            {
                return null;
            }
        }
    }

    internal static class SyncDb
    {
        // As the app (BaseRepository): Kerberos (GSS) encryption off, else each new connection waits for the
        // domain controller on a PC in a Windows domain. Kept when the connection string sets it itself.
        public static async Task<NpgsqlConnection> OpenAsync(string connectionString, CancellationToken ct)
        {
            if (!connectionString.Contains("GSS", StringComparison.OrdinalIgnoreCase))
                connectionString = new NpgsqlConnectionStringBuilder(connectionString) { GssEncryptionMode = GssEncryptionMode.Disable }.ConnectionString;
            var db = new NpgsqlConnection(connectionString);
            await db.OpenAsync(ct);
            return db;
        }
    }
}
