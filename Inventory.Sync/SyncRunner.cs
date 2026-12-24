using System.Text.Json;
using Dapper;
using Npgsql;

namespace Inventory.Sync
{
    /// <summary>What one cycle did, for the service's log and the app's "Sync now".</summary>
    public sealed record SyncRunResult(int Sent, int Refused, int Batches, string? Error, string? SkippedBecause = null)
    {
        public bool Ok => Error is null;

        public override string ToString() =>
            SkippedBecause ?? (Error is null
                ? (Batches == 0 ? "Nothing to send." : $"{Sent} sent, {Refused} refused, in {Batches} batch(es).")
                : $"{Sent} sent, {Refused} refused, then: {Error}");
    }

    /// <summary>
    /// One sync cycle: the waiting records of the switched-on entities (Database/sync_outbox.sql) go to the online API
    /// in batches of Sync:BatchSize, with their JSON (Database/sync_payload.sql). Full batches follow each other at once
    /// (first load), up to <see cref="MaxBatchesPerRun"/>; the rest waits for the next cycle.
    /// Only one cycle at a time for a database (service, "Sync now", several stations): a database lock decides.
    /// </summary>
    public sealed class SyncRunner
    {
        public const int MaxBatchesPerRun = 50;

        private const long LockKey = 0x53594E43;   // "SYNC": pg_try_advisory_lock
        private static readonly TimeSpan CleanupEvery = TimeSpan.FromDays(1);
        private static DateTime _lastCleanupUtc = DateTime.MinValue;

        private readonly SyncApiClient _api = new();

        public async Task<SyncRunResult> RunOnceAsync(SyncSettings settings, CancellationToken ct = default)
        {
            if (!settings.Enabled) return Skipped("Sync is off (Sync:Enabled in appsettings.json).");
            if (string.IsNullOrWhiteSpace(settings.ConnectionString)) return new(0, 0, 0, settings.Problem());

            var entities = settings.EnabledEntities();
            if (entities.Length == 0) return Skipped("Every Sync:Entities flag is off.");

            int sent = 0, refused = 0, batches = 0;
            await using var db = await SyncDb.OpenAsync(settings.ConnectionString, ct);
            if (!await db.ExecuteScalarAsync<bool>("SELECT pg_try_advisory_lock(@LockKey)", new { LockKey }))
                return Skipped("Another sync is running.");
            try
            {
                if (settings.Problem() is { } problem)
                {
                    await SetErrorAsync(db, problem);
                    return new(0, 0, 0, problem);
                }

                while (batches < MaxBatchesPerRun)
                {
                    ct.ThrowIfCancellationRequested();
                    var rows = (await db.QueryAsync<OutboxRow>(
                        """
                        SELECT outbox_id AS OutboxId, entity AS Entity, record_key AS RecordKey,
                               operation AS Operation, version AS Version, data::text AS Data
                        FROM fn_sync_read_batch(@Limit, @Entities)
                        """,
                        new { Limit = settings.BatchSize, Entities = entities })).ToList();
                    if (rows.Count == 0) break;

                    // An upsert whose record is gone (and no delete queued): nothing to send, try again later
                    var gone = rows.Where(r => r.Operation == "upsert" && r.Data is null).ToList();
                    if (gone.Count > 0)
                    {
                        await MarkFailedAsync(db, gone.Select(r => r.OutboxId), "The record is not in the database.");
                        refused += gone.Count;
                    }

                    var items = rows.Except(gone).Select(r => new SyncItem(
                        r.OutboxId, r.Version, r.Entity, r.RecordKey, r.Operation,
                        r.Data is null ? null : JsonDocument.Parse(r.Data).RootElement.Clone())).ToList();
                    if (items.Count == 0) continue;

                    var number = await db.QuerySingleAsync<BatchNumber>(
                        "SELECT instance_id AS InstanceId, batch_no AS BatchNo FROM fn_sync_next_batch_no()");
                    var batch = new SyncBatchRequest(number.InstanceId, number.BatchNo, items);
                    batches++;

                    SyncBatchResponse answer;
                    try
                    {
                        answer = settings.IsDryRun
                            ? await WriteDryRunAsync(settings.DryRunFolder!, batch, ct)
                            : await _api.SendAsync(settings.ApiUrl!, settings.ApiKey!, batch, ct);
                    }
                    catch (SyncApiException e)
                    {
                        // The records are not at fault: they stay waiting, without penalty
                        await SetErrorAsync(db, e.Message);
                        return new(sent, refused, batches, e.Message);
                    }

                    // Accepted: sent, unless the record changed since it was read (other version: it goes again)
                    var versions = items.ToDictionary(i => i.OutboxId, i => i.Version);
                    var accepted = (answer.Accepted ?? []).Where(versions.ContainsKey).Distinct().ToArray();
                    await db.ExecuteAsync("SELECT fn_sync_mark_sent(@Ids, @Versions)",
                        new { Ids = accepted, Versions = accepted.Select(id => versions[id]).ToArray() });
                    sent += accepted.Length;

                    // Refused one by one (bad data): each waits longer before it is tried again
                    foreach (var group in (answer.Rejected ?? []).Where(r => versions.ContainsKey(r.OutboxId)).GroupBy(r => r.Error))
                    {
                        await MarkFailedAsync(db, group.Select(r => r.OutboxId), group.Key);
                        refused += group.Count();
                    }

                    if (rows.Count < settings.BatchSize) break;   // that was the last of them
                }

                if (DateTime.UtcNow - _lastCleanupUtc > CleanupEvery)
                {
                    await db.ExecuteAsync("SELECT fn_sync_cleanup()");
                    _lastCleanupUtc = DateTime.UtcNow;
                }
                return new(sent, refused, batches, null);
            }
            finally
            {
                if (db.State == System.Data.ConnectionState.Open)
                    await db.ExecuteAsync("SELECT pg_advisory_unlock(@LockKey)", new { LockKey });
            }
        }

        private static SyncRunResult Skipped(string why) => new(0, 0, 0, null, why);

        private static Task SetErrorAsync(NpgsqlConnection db, string error) =>
            db.ExecuteAsync("SELECT fn_sync_set_error(@error)", new { error });

        private static Task MarkFailedAsync(NpgsqlConnection db, IEnumerable<long> ids, string error) =>
            db.ExecuteAsync("SELECT fn_sync_mark_failed(@Ids, @error)", new { Ids = ids.ToArray(), error });

        // Testing without the API: the batch is written as batch-00000042.json and counts as accepted
        private static async Task<SyncBatchResponse> WriteDryRunAsync(string folder, SyncBatchRequest batch, CancellationToken ct)
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"batch-{batch.BatchNo:D8}.json");
            await using (var file = File.Create(path))
                await JsonSerializer.SerializeAsync(file, batch, new JsonSerializerOptions(SyncProtocol.Json) { WriteIndented = true }, ct);
            return new SyncBatchResponse(batch.Items.Select(i => i.OutboxId).ToList(), []);
        }

        private sealed class OutboxRow
        {
            public long OutboxId { get; init; }
            public string Entity { get; init; } = "";
            public string RecordKey { get; init; } = "";
            public string Operation { get; init; } = "";
            public int Version { get; init; }
            public string? Data { get; init; }
        }

        private sealed class BatchNumber
        {
            public Guid InstanceId { get; init; }
            public long BatchNo { get; init; }
        }
    }
}
