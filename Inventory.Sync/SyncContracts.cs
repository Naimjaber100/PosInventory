using System.Text.Json;
using System.Text.Json.Serialization;

namespace Inventory.Sync
{
    // What travels between the shop and the online API.
    // TWO COPIES of this file must stay identical: the shop's  C:\Projects\Inventory\Inventory.Sync\SyncContracts.cs
    // and the online API's  C:\Projects\InventoryOnline\Inventory.Api\Sync\SyncContracts.cs. Change both together.
    //
    // POST {ApiUrl}/api/sync/batch     header X-Branch-Key: <the branch key>
    //   request:  { instanceId, batchNo, items: [{ outboxId, version, entity, key, operation, data }] }
    //             data = the record as JSON (Database/sync_payload.sql), absent for a 'delete'
    //   answer:   200 { accepted: [outboxId...], rejected: [{ outboxId, error }] }
    //             401 / 403  the branch key is refused
    //             409        this database is not the branch's database (other instanceId), or batchNo is not higher
    //                        than the last one received (an old backup was restored): sync stops until someone checks
    //   Records neither accepted nor rejected stay waiting and are sent again.
    public static class SyncProtocol
    {
        public const string KeyHeader = "X-Branch-Key";
        public const string BatchPath = "api/sync/batch";

        public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
    }

    public sealed record SyncBatchRequest(Guid InstanceId, long BatchNo, IReadOnlyList<SyncItem> Items);

    /// <param name="Operation">"upsert" or "delete".</param>
    /// <param name="Data">The record with its rows (snake_case, as the local database names them); null for a delete.</param>
    public sealed record SyncItem(long OutboxId, int Version, string Entity, string Key, string Operation, JsonElement? Data);

    public sealed record SyncBatchResponse(IReadOnlyList<long>? Accepted, IReadOnlyList<SyncRejectedItem>? Rejected);

    public sealed record SyncRejectedItem(long OutboxId, string Error);
}
