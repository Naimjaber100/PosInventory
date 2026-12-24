namespace Inventory.Sync
{
    /// <summary>
    /// Runs a sync cycle every Sync:IntervalSeconds until it is stopped: used by Inventory.exe while it is open
    /// (SyncBackground) and by the sync service. The settings are read again at every cycle: Enabled = false pauses it,
    /// a changed interval or flag works at the next cycle. Never stops because of the database or the internet:
    /// it tries again at the next cycle.
    /// Log file (SyncLog): only cycles that sent something and changes of state (an error starts / ends, sync
    /// switched off / on), so a day without internet is two lines, not 1,440. <paramref name="echo"/> gets every message.
    /// </summary>
    /// <param name="settingsFolder">The folder of appsettings.json / appsettings.local.json.</param>
    /// <param name="host">Who runs it, for the log ("Inventory", "service").</param>
    public sealed class SyncLoop(string settingsFolder, string host, Action<SyncLogLevel, string>? echo = null)
    {
        private readonly SyncRunner _runner = new();
        private readonly SyncLog _log = new();
        private string? _lastState;

        public async Task RunAsync(CancellationToken stop)
        {
            var version = typeof(SyncLoop).Assembly.GetName().Version;
            Report(SyncLogLevel.Info, $"Started by {host} (version {version}), settings from {settingsFolder}");
            if (!File.Exists(Path.Combine(settingsFolder, "appsettings.json")))
                Report(SyncLogLevel.Warning, $"There is no appsettings.json in {settingsFolder}: nothing can be sent.");

            while (!stop.IsCancellationRequested)
            {
                var wait = TimeSpan.FromSeconds(60);
                try
                {
                    var settings = SyncSettings.Load(settingsFolder);
                    wait = settings.Interval;
                    var result = await _runner.RunOnceAsync(settings, stop);
                    OnResult(result, settings);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception e)
                {
                    // Database not started / down, appsettings.json being saved, ...
                    ChangeState($"error: {e.Message}", SyncLogLevel.Warning, $"Sync cannot run: {e.Message}");
                }

                try { await Task.Delay(wait, stop); }
                catch (OperationCanceledException) { break; }
            }

            Report(SyncLogLevel.Info, $"Stopped ({host}).");
        }

        private void OnResult(SyncRunResult result, SyncSettings settings)
        {
            var mode = settings.IsDryRun ? $" [dry run: {settings.DryRunFolder}]" : "";

            if (result.SkippedBecause is { } why)
            {
                // "Another sync is running" is normal (another station, Sync now): not a state change
                if (why.StartsWith("Another", StringComparison.Ordinal)) { echo?.Invoke(SyncLogLevel.Info, why); return; }
                ChangeState("skipped: " + why, SyncLogLevel.Info, why);
                return;
            }

            if (result.Error is { } error)
            {
                if (result.Sent > 0) Report(SyncLogLevel.Info, $"{result.Sent} sent, {result.Refused} refused{mode}");
                ChangeState("error: " + error, SyncLogLevel.Warning, $"Sync error: {error}");
                return;
            }

            if (_lastState is not null && _lastState != "ok")
                Report(SyncLogLevel.Info, "Sync works again.");
            _lastState = "ok";

            if (result.Batches > 0) Report(SyncLogLevel.Info, $"{result}{mode}");
            else echo?.Invoke(SyncLogLevel.Info, "Nothing to send." + mode);
        }

        // Written to the log file only when the state is new; always echoed
        private void ChangeState(string state, SyncLogLevel level, string message)
        {
            if (state == _lastState) { echo?.Invoke(level, message); return; }
            _lastState = state;
            Report(level, message);
        }

        private void Report(SyncLogLevel level, string message)
        {
            echo?.Invoke(level, message);
            _log.Write(level, message);
        }
    }
}
