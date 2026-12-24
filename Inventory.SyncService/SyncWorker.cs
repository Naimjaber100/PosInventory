using Inventory.Sync;

namespace Inventory.SyncService
{
    /// <summary>Where the program's appsettings.json is (the service sits in a folder of its own).</summary>
    public sealed record SyncFolders(string Settings);

    /// <summary>The service runs the same loop as Inventory.exe (Inventory.Sync.SyncLoop); errors also go to the event log.</summary>
    public sealed class SyncWorker(ILogger<SyncWorker> logger, SyncFolders folders) : BackgroundService
    {
        public const string ServiceName = "InventorySync";

        protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
            new SyncLoop(folders.Settings, "service", (level, message) =>
                    logger.Log(level == SyncLogLevel.Warning ? LogLevel.Warning : LogLevel.Information, "{Message}", message))
                .RunAsync(stoppingToken);
    }
}
