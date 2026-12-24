using System.Text.Json;

namespace Inventory.Sync
{
    /// <summary>
    /// "Sync" in appsettings.json, the branch key in appsettings.local.json (git ignores it):
    /// <code>
    /// appsettings.json        "Sync": { "Enabled": true, "ApiUrl": "https://...", "IntervalSeconds": 60, "BatchSize": 200,
    ///                                   "DryRunFolder": "", "Entities": { "Sales": true, "Purchases": false, ... } }
    /// appsettings.local.json  "Sync": { "ApiKey": "..." }
    /// </code>
    /// A value in appsettings.local.json wins over the same value in appsettings.json.
    /// Read again at every cycle: a change works without restarting. An entity missing from "Entities" is on.
    /// </summary>
    public sealed class SyncSettings
    {
        public string? ConnectionString { get; init; }
        public bool Enabled { get; init; }
        public string? ApiUrl { get; init; }
        public string? ApiKey { get; init; }
        public int IntervalSeconds { get; init; } = 60;
        public int BatchSize { get; init; } = 200;

        /// <summary>Set: batches are written as JSON files in this folder instead of being sent (testing without the API).</summary>
        public string? DryRunFolder { get; init; }

        public IReadOnlyDictionary<string, bool> Entities { get; init; } = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The flags of "Sync:Entities" and the outbox entities each one sends.</summary>
        public static readonly IReadOnlyDictionary<string, string[]> Flags = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Company"]          = ["company"],
            ["Currencies"]       = ["currency", "exchange_rate"],
            ["Users"]            = ["user"],
            ["Registers"]        = ["register"],
            ["Categories"]       = ["category"],
            ["Customers"]        = ["customer"],
            ["Suppliers"]        = ["supplier"],
            ["Products"]         = ["product"],
            ["Stock"]            = ["stock"],
            ["Shifts"]           = ["shift"],
            ["Sales"]            = ["sale"],
            ["Refunds"]          = ["refund"],
            ["Purchases"]        = ["purchase"],
            ["StockAdjustments"] = ["stock_adjustment"],
            ["CustomerPayments"] = ["customer_payment"],
            ["SupplierPayments"] = ["supplier_payment"],
        };

        public bool IsDryRun => !string.IsNullOrWhiteSpace(DryRunFolder);

        public TimeSpan Interval => TimeSpan.FromSeconds(Math.Clamp(IntervalSeconds, 10, 3600));

        /// <summary>The outbox entities to send: those whose flag is not set to false.</summary>
        public string[] EnabledEntities() =>
            Flags.Where(f => !Entities.TryGetValue(f.Key, out var on) || on).SelectMany(f => f.Value).ToArray();

        /// <summary>What prevents sending, in words for the status line; null when the settings are complete.</summary>
        public string? Problem()
        {
            if (string.IsNullOrWhiteSpace(ConnectionString)) return "ConnectionStrings:DefaultConnection is missing in appsettings.json.";
            if (IsDryRun) return null;
            if (string.IsNullOrWhiteSpace(ApiUrl)) return "Sync:ApiUrl is missing in appsettings.json.";
            if (!Uri.TryCreate(ApiUrl, UriKind.Absolute, out var url)) return $"Sync:ApiUrl \"{ApiUrl}\" is not a web address.";
            if (url.Scheme != Uri.UriSchemeHttps && !url.IsLoopback) return "Sync:ApiUrl must start with https:// (the branch key would travel unencrypted).";
            if (string.IsNullOrWhiteSpace(ApiKey)) return "Sync:ApiKey (the branch key) is missing in appsettings.local.json.";
            return null;
        }

        // appsettings.json may have // comments and trailing commas (as the app reads it)
        private static readonly JsonDocumentOptions JsonOptions =
            new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

        /// <summary>Reads appsettings.json and appsettings.local.json of this folder (the program's folder).</summary>
        public static SyncSettings Load(string folder)
        {
            string? connectionString = null, apiUrl = null, apiKey = null, dryRun = null;
            bool enabled = false;
            int interval = 60, batchSize = 200;
            var entities = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

            foreach (var name in new[] { "appsettings.json", "appsettings.local.json" })
            {
                var path = Path.Combine(folder, name);
                if (!File.Exists(path)) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(path), JsonOptions);
                var root = doc.RootElement;

                if (root.TryGetProperty("ConnectionStrings", out var cs) && cs.TryGetProperty("DefaultConnection", out var dc)
                    && dc.ValueKind == JsonValueKind.String)
                    connectionString = dc.GetString();

                if (!root.TryGetProperty("Sync", out var sync) || sync.ValueKind != JsonValueKind.Object) continue;
                enabled   = Bool(sync, "Enabled") ?? enabled;
                apiUrl    = Text(sync, "ApiUrl") ?? apiUrl;
                apiKey    = Text(sync, "ApiKey") ?? apiKey;
                dryRun    = Text(sync, "DryRunFolder") ?? dryRun;
                interval  = Int(sync, "IntervalSeconds") ?? interval;
                batchSize = Int(sync, "BatchSize") ?? batchSize;

                if (sync.TryGetProperty("Entities", out var ent) && ent.ValueKind == JsonValueKind.Object)
                    foreach (var flag in ent.EnumerateObject())
                        if (flag.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            entities[flag.Name] = flag.Value.GetBoolean();
            }

            return new SyncSettings
            {
                ConnectionString = connectionString,
                Enabled = enabled,
                ApiUrl = apiUrl,
                ApiKey = apiKey,
                DryRunFolder = dryRun,
                IntervalSeconds = interval,
                BatchSize = Math.Clamp(batchSize, 1, 1000),
                Entities = entities,
            };
        }

        private static string? Text(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static bool? Bool(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

        private static int? Int(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
    }
}
