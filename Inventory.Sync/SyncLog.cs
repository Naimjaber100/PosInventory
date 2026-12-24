namespace Inventory.Sync
{
    public enum SyncLogLevel { Info, Warning }

    /// <summary>
    /// One text file per day: C:\ProgramData\Inventory\SyncLogs\sync-2026-12-22.log, kept 14 days.
    /// A log that cannot be written (folder rights, another program writing at the same moment) never stops the sync.
    /// </summary>
    public sealed class SyncLog
    {
        public static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Inventory", "SyncLogs");

        private const int KeepDays = 14;
        private readonly Lock _lock = new();
        private DateTime _cleanedOn;

        public void Write(SyncLogLevel level, string message)
        {
            var now = DateTime.Now;
            var tag = level == SyncLogLevel.Warning ? "WARN" : "INFO";
            lock (_lock)
            {
                try
                {
                    Directory.CreateDirectory(Folder);
                    File.AppendAllText(Path.Combine(Folder, $"sync-{now:yyyy-MM-dd}.log"),
                        $"{now:yyyy-MM-dd HH:mm:ss} {tag} {message.ReplaceLineEndings(" ")}{Environment.NewLine}");
                    if (_cleanedOn != now.Date) Clean(now.Date);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private void Clean(DateTime today)
        {
            _cleanedOn = today;
            foreach (var path in Directory.GetFiles(Folder, "sync-*.log"))
                if (File.GetLastWriteTime(path) < today.AddDays(-KeepDays))
                    File.Delete(path);
        }
    }
}
