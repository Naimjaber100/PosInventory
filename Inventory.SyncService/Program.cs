using Inventory.SyncService;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging.EventLog;

// Inventory.SyncService [--settings <folder>]
//   As a Windows service (Deploy\Install-SyncService.ps1): runs with Windows, logs in
//   C:\ProgramData\Inventory\SyncLogs and errors in the Windows event log (source InventorySync).
//   Run by hand: a console program that prints each cycle; close the window (or Ctrl+C) to stop it.
//   --settings: the folder of the program's appsettings.json / appsettings.local.json. Without it: this
//   program's folder when it has an appsettings.json, else the folder above (installed in <program>\Sync).

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = SyncWorker.ServiceName);

builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });
if (WindowsServiceHelpers.IsWindowsService())
{
    builder.Logging.AddEventLog(new EventLogSettings { SourceName = SyncWorker.ServiceName, LogName = "Application" });
    builder.Logging.AddFilter<EventLogLoggerProvider>(level => level >= LogLevel.Warning);
}
builder.Logging.AddFilter("Microsoft", LogLevel.Warning);

builder.Services.AddSingleton(new SyncFolders(ResolveSettingsFolder(builder.Configuration["settings"])));
builder.Services.AddHostedService<SyncWorker>();

builder.Build().Run();

static string ResolveSettingsFolder(string? given)
{
    if (!string.IsNullOrWhiteSpace(given)) return Path.GetFullPath(given);

    var own = AppContext.BaseDirectory;
    if (File.Exists(Path.Combine(own, "appsettings.json"))) return own;

    // Installed: <program>\Sync, the settings are the program's
    var parent = Path.GetFullPath(Path.Combine(own, ".."));
    if (File.Exists(Path.Combine(parent, "appsettings.json"))) return parent;

    // Development, started from its bin folder: the app's output of the same configuration
    //   ...\Inventory.SyncService\bin\Debug\net10.0-windows  ->  ...\Inventory\bin\Debug\net10.0-windows
    var outputDir = new DirectoryInfo(own.TrimEnd(Path.DirectorySeparatorChar));
    var framework = outputDir.Name;
    var configuration = outputDir.Parent?.Name;
    for (var d = outputDir; d is not null && configuration is not null; d = d.Parent)
    {
        if (!File.Exists(Path.Combine(d.FullName, "Inventory.slnx"))) continue;
        var dev = Path.Combine(d.FullName, "Inventory", "bin", configuration, framework);
        if (File.Exists(Path.Combine(dev, "appsettings.json"))) return dev;
        break;
    }
    return parent;
}
