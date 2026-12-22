using Google.Protobuf;
using TryxControl.Core.Device;
using TryxControl.Core.Wire;
using TryxControl.Probe.Logging;

// tryxctl - hardware validation commands for TRYX Control (stages 3+). One command per run.
string command = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
if (command is "help" or "-h" or "--help")
{
    Console.WriteLine("""
        tryxctl info                     bootstrap only (3 read-only queries)
        tryxctl read                     + media catalog (103) and user configuration (104); saves a backup
        tryxctl test-brightness          backup, set brightness to another value for 5 s, restore, verify
        tryxctl test-overlay [seconds]   show clock + a counter over the media (default 40 s), then remove it
        tryxctl brightness <0-100>       set brightness (read-modify-write, verified)
        tryxctl play <device-file> [single|all|random]
        tryxctl restore <backup.json>    write back work + display sections of a backup
        """);
    return 0;
}

string root = FindRepoRoot();
string logDir = Path.Combine(root, "logs");
Directory.CreateDirectory(logDir);
string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
using var log = new ProbeLog(Path.Combine(logDir, $"tryxctl-{command}-{stamp}.log"), verboseConsole: false);
log.Info($"tryxctl {string.Join(' ', args)}");

var conflicts = DeviceGuard.ConflictingProcesses();
if (conflicts.Count > 0)
{
    log.Error($"Refusing to run: {string.Join(", ", conflicts.Select(p => $"{p.Name} ({p.Pid})"))} running.");
    return 2;
}
using var guard = new DeviceGuard();
if (!guard.TryAcquire())
{
    log.Error("Another TRYX Control process owns the device (close the app first).");
    return 2;
}

TryxDevice? device = null;
try
{
    device = TryxDevice.Connect(log);
    var i = device.Information;
    log.Info($"Product {i.ProductName}, firmware {i.FirmwareVersion}, app {i.AppVersion}, serial {i.SerialNumber}, decoder {device.System.VideoDecoder?.Width}x{device.System.VideoDecoder?.Height}");
    if (command == "info") return 0;

    var catalog = device.QueryMediaCatalog();
    var config = device.QueryUserConfiguration();
    log.Info($"Media catalog: {JsonFormatter.Default.Format(catalog)}");
    log.Info($"User configuration: {JsonFormatter.Default.Format(config)}");
    string backup = Path.Combine(logDir, $"backup-userconfig-{stamp}.json");
    File.WriteAllText(backup, JsonFormatter.Default.Format(config));
    log.Info($"Backup written: {backup}");

    switch (command)
    {
        case "read":
            foreach (var m in catalog.MediaFileList) log.Info($"  user  : {TryxDevice.MediaName(m)} ({m.FileExt}, {m.FileSize} B{(m.ReadOnly ? ", read-only" : "")})");
            foreach (var m in catalog.PresetFileList) log.Info($"  preset: {TryxDevice.MediaName(m)} ({m.FileExt}, {m.FileSize} B)");
            log.Info($"Playing: {config.WorkConfig?.SingleModeMediaFile} loop {config.WorkConfig?.LoopMode}, brightness {config.DisplayConfig?.BacklightBrightness}, backlight {config.DisplayConfig?.BacklightEnable}");
            return 0;

        case "test-brightness":
        {
            uint original = config.DisplayConfig.BacklightBrightness;
            int probe = original >= 60 ? (int)original - 40 : (int)original + 40;
            log.Info($"Brightness test: {original} -> {probe} for 5 s -> back to {original}");
            device.SetBrightness(probe);
            log.Info($"Brightness now {probe} (verified by readback). Waiting 5 s; keepalive continues.");
            for (int s = 0; s < 5; s++) { Thread.Sleep(1000); if (s % 2 == 1) device.Ping(); }
            device.Restore(config);
            var after = device.QueryUserConfiguration();
            bool same = after.WorkConfig.Equals(config.WorkConfig) && after.DisplayConfig.Equals(config.DisplayConfig);
            log.Info($"Restored: {JsonFormatter.Default.Format(after)} -> {(same ? "identical to backup" : "DIFFERS from backup")}");
            return same ? 0 : 7;
        }

        case "test-overlay":
        {
            int seconds = args.Length > 1 ? Math.Clamp(int.Parse(args[1]), 5, 600) : 40;
            var start = DateTime.Now;
            OverlayMetric[] metrics = [OverlayMetric.Clock, OverlayMetric.CpuUsage];
            (string, string) Read(OverlayMetric m) => m.DateTime
                ? (DateTime.Now.ToString("d"), DateTime.Now.ToString("HH:mm:ss"))
                : (((int)(DateTime.Now - start).TotalSeconds).ToString(), m.Unit);
            var layout = OverlayBuilder.Build(metrics, 0xFFFFFF, Read);
            device.SetOverlay(layout);
            log.Info($"Overlay shown for {seconds} s.");
            for (int s = 1; s <= seconds; s++)
            {
                Thread.Sleep(1000);
                device.SendMetrics(OverlayBuilder.Update(metrics, Read));
                if (s % 4 == 0) device.RefreshOverlayLease(layout);
                else if (s % 2 == 0) device.Ping();
            }
            device.SetOverlay(new OverlayLayout());
            device.Ping();
            log.Info($"Overlay removed. pings={device.PingsSent} pongs={device.PongsReceived}");
            return 0;
        }

        case "brightness":
            device.SetBrightness(int.Parse(args[1]));
            log.Info("Brightness set and verified.");
            return 0;

        case "play":
        {
            var loop = (args.Length > 2 ? args[2] : "single") switch
            {
                "all" => WorkConfiguration.Types.LoopMode.LoopAll,
                "random" => WorkConfiguration.Types.LoopMode.LoopRandom,
                _ => WorkConfiguration.Types.LoopMode.LoopSingle,
            };
            if (!catalog.MediaFileList.Concat(catalog.PresetFileList).Any(m => TryxDevice.MediaName(m) == args[1]))
            {
                log.Error($"\"{args[1]}\" is not in the device catalog.");
                return 8;
            }
            device.PlayMedia(args[1], loop);
            log.Info("Media set and verified.");
            return 0;
        }

        case "restore":
        {
            var saved = UserConfiguration.Parser.ParseJson(File.ReadAllText(args[1]));
            device.Restore(saved);
            log.Info("Configuration restored and verified.");
            return 0;
        }

        default:
            log.Error($"Unknown command {command}");
            return 1;
    }
}
catch (Exception ex)
{
    log.Error($"STOPPED: {ex.GetType().Name}: {ex.Message}");
    return 5;
}
finally
{
    device?.Dispose();
    log.Info($"Device present after run: {TryxControl.Probe.Usb.DeviceLocator.Find(0x391A, 0x1011).Count == 1}");
}

static string FindRepoRoot()
{
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        if (File.Exists(Path.Combine(dir.FullName, "TryxControl.sln"))) return dir.FullName;
    return Environment.CurrentDirectory;
}
