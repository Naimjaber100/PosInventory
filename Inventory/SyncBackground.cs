using Inventory.Sync;

namespace Inventory
{
    /// <summary>
    /// Sends this shop's data to the online database while the program is open (Inventory.Sync), in the background:
    /// the screens never wait for it. Started at launch when appsettings.json has "Sync": { "Enabled": true };
    /// with false (or no Sync section) nothing starts. Once started, the settings are read again at every cycle:
    /// Enabled = false pauses it, a flag or interval change works at the next cycle.
    /// Several stations with Enabled = true is safe: a database lock lets only one of them send at a time.
    /// Log: C:\ProgramData\Inventory\SyncLogs. State for the screens: SyncStatus.ReadAsync.
    /// </summary>
    internal static class SyncBackground
    {
        private static CancellationTokenSource? _stop;
        private static Task? _loop;

        public static void Start()
        {
            if (_loop is not null) return;
            try
            {
                if (!SyncSettings.Load(AppContext.BaseDirectory).Enabled) return;
            }
            catch
            {
                return;   // appsettings.json unreadable: the program itself reports it
            }

            _stop = new CancellationTokenSource();
            var loop = new SyncLoop(AppContext.BaseDirectory, "Inventory");
            var token = _stop.Token;
            _loop = Task.Run(() => loop.RunAsync(token));
        }

        /// <summary>When the program closes: the batch being sent is abandoned (it is sent again next time).</summary>
        public static void Stop()
        {
            if (_stop is null || _loop is null) return;
            _stop.Cancel();
            try { _loop.Wait(TimeSpan.FromSeconds(5)); }
            catch (AggregateException) { }
        }
    }
}
