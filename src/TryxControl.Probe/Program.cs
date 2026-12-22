using System.Text.Json;
using TryxControl.Probe.Logging;
using TryxControl.Probe.Protocol;
using TryxControl.Probe.Safety;
using TryxControl.Probe.Usb;

namespace TryxControl.Probe;

public static class Program
{
    // Process lists, the owner lock and the pre-USB gates live in Safety/ (ProbeLauncher).

    public static int Main(string[] args)
    {
        string command = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
        int responseTimeout = IntOption(args, "--timeout", 3000);
        int writeTimeout = IntOption(args, "--write-timeout", 2000);
        int drainMs = IntOption(args, "--drain", 500);
        bool verbose = args.Contains("--verbose");
        string logDir = StringOption(args, "--log-dir") ?? Path.Combine(FindRepoRoot(), "logs");

        return command switch
        {
            "list" => List(),
            "dry-run" => DryRun(),
            "run" => Run(new ProbeOptions(responseTimeout, writeTimeout, drainMs), logDir, verbose, args.Contains("--close-kanali"), null),
            "keepalive" => Run(new ProbeOptions(responseTimeout, writeTimeout, drainMs), logDir, verbose, args.Contains("--close-kanali"),
                new KeepaliveOptions(TimeSpan.FromMinutes(IntOption(args, "--minutes", 30)),
                    TimeSpan.FromMilliseconds(IntOption(args, "--interval", 2000)), TimeSpan.FromSeconds(10))),
            _ => Help(),
        };
    }

    private static int Help()
    {
        Console.WriteLine("""
            TRYX Control Probe - stage 1 (read-only bootstrap)

              list      Enumerate TRYX 391a:1011 usbprint interfaces (does not open the device)
              dry-run   Print the three frames that 'run' would send (no device access)
              run       Open the device and send ONLY: DeviceInformationQuery (100),
                        SystemConfigurationQuery (102), DeviceAuthenticationQuery (101, key=1)
              keepalive Stage 2: the same three queries, then ONLY the Ping keepalive (10)
                        every --interval ms (default 2000) for --minutes (default 30),
                        with the bulk IN always pending; stops on any anomaly

            Options for run:
              --timeout <ms>        response timeout per request (default 3000)
              --write-timeout <ms>  bulk OUT timeout (default 2000)
              --drain <ms>          listen before the first request (default 500)
              --log-dir <path>      log folder (default <repo>/logs)
              --verbose             also print hex dumps to the console
              --close-kanali        close KANALI and its USB bridge first (graceful close,
                                    forced stop only after you type OUI). Firmware tools are
                                    never closed: Probe aborts if one is running.
            """);
        return 0;
    }

    private static int List()
    {
        var devices = DeviceLocator.Find(DeviceLocator.TryxVendorId, DeviceLocator.PanoramaProductId);
        Console.WriteLine($"{devices.Count} TRYX PANORAMA (391a:1011) usbprint interface(s):");
        foreach (var d in devices) Console.WriteLine($"  {d.InstanceId}{Environment.NewLine}    {d.InterfacePath}");
        return devices.Count == 1 ? 0 : 1;
    }

    private static int DryRun()
    {
        foreach (var (name, request) in new[]
                 {
                     ("DeviceInformationQuery", BootstrapRequests.DeviceInformation()),
                     ("SystemConfigurationQuery", BootstrapRequests.SystemConfiguration()),
                     ("DeviceAuthenticationQuery", BootstrapRequests.DeviceAuthentication()),
                 })
        {
            byte[] frame = BootstrapRequests.Frame(request);
            Console.WriteLine($"{name,-26} {request}");
            Console.WriteLine($"{"",-26} {HexDump.Spaced(frame)}");
        }
        return 0;
    }

    private static int Run(ProbeOptions options, string logDir, bool verbose, bool closeKanali, KeepaliveOptions? keepalive)
    {
        string stamp = (keepalive is null ? "probe-" : "keepalive-") + DateTime.Now.ToString("yyyyMMdd-HHmmss");
        using var log = new ProbeLog(Path.Combine(logDir, $"{stamp}.log"), verbose);
        log.Info(keepalive is null ? "Mode: stage 1 (three read-only queries)." :
            $"Mode: stage 2 keepalive (three read-only queries, then Ping every {keepalive.Interval.TotalMilliseconds} ms for {keepalive.Duration.TotalMinutes} min).");
        log.Info($"TRYX Control Probe stage 1. Log: {log.FilePath}");
        log.Info($"Options: response_timeout={options.ResponseTimeoutMs}ms write_timeout={options.WriteTimeoutMs}ms drain={options.DrainMs}ms close_kanali={closeKanali}");

        var launcher = new ProbeLauncher(new WindowsProbeEnvironment(), log, TimeSpan.FromSeconds(5));
        int exitCode = launcher.Run(closeKanali, () => RunUsbStage(options, logDir, stamp, log, keepalive));
        if (exitCode != ProbeExitCodes.Ok)
        {
            log.Info($"RESULT: {(keepalive is null ? "stage 1" : "stage 2")} not completed (exit code {exitCode}).");
        }
        return exitCode;
    }

    /// <summary>Runs only after every pre-USB gate passed.</summary>
    private static int RunUsbStage(ProbeOptions options, string logDir, string stamp, ProbeLog log, KeepaliveOptions? keepalive)
    {
        var devices = DeviceLocator.Find(DeviceLocator.TryxVendorId, DeviceLocator.PanoramaProductId);
        if (devices.Count != 1)
        {
            log.Error($"Device disappeared before opening ({devices.Count} interfaces). Stopping.");
            return ProbeExitCodes.DeviceNotPresent;
        }
        UsbPrintDevice device = devices[0];
        log.Info($"Device: {device.InstanceId}");

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true; // keep the process alive so the handle is closed cleanly
            log.Warn("Ctrl+C received: stopping cleanly...");
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;

        ProbeSession? session = null;
        UsbPrintTransport? transport = null;
        int exitCode;
        try
        {
            // Gate 4: exclusive open. Fails (and stops) if anything else holds the device.
            transport = UsbPrintTransport.Open(device.InterfacePath, log);
            session = new ProbeSession(transport, log, options);
            session.Run(cts.Token);
            if (keepalive is not null)
            {
                session.RunKeepalive(keepalive,
                    () => DeviceLocator.Find(DeviceLocator.TryxVendorId, DeviceLocator.PanoramaProductId).Count,
                    cts.Token);
            }
            exitCode = 0;
        }
        catch (OperationCanceledException)
        {
            log.Warn("Stopped by user (Ctrl+C).");
            exitCode = 130;
        }
        catch (ProbeStopException ex)
        {
            log.Error($"TEST STOPPED (unexpected answer): {ex.Message}");
            if (session is not null) session.Report.StopReason = ex.Message;
            exitCode = 4;
        }
        catch (UsbTransportException ex)
        {
            log.Error($"TEST STOPPED (USB error): {ex.Message}");
            if (session is not null) session.Report.StopReason = ex.Message;
            exitCode = 5;
        }
        catch (Exception ex)
        {
            log.Error($"TEST STOPPED (internal error): {ex}");
            exitCode = 1;
        }
        finally
        {
            // The catch blocks above have already logged the original error: close only now.
            transport?.Dispose();
            Console.CancelKeyPress -= onCancel;
        }
        session?.LogUnprocessedFrames();

        // After the handle is closed: is the device still on the bus?
        Thread.Sleep(500);
        var after = DeviceLocator.Find(DeviceLocator.TryxVendorId, DeviceLocator.PanoramaProductId);
        if (after.Count == 1) log.Info("Post-check: device still present on USB.");
        else log.Error($"Post-check: device NOT present ({after.Count} interfaces). Do not retry; report this.");

        if (session is not null)
        {
            string reportPath = Path.Combine(logDir, $"{stamp}.json");
            object report = keepalive is null
                ? session.Report
                : new { Bootstrap = session.Report, Keepalive = session.Keepalive };
            File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            log.Info($"Report written: {reportPath}");
            PrintSummary(session.Report, log);
        }
        if (keepalive is not null && session is not null)
        {
            var k = session.Keepalive;
            log.Info($"Keepalive: {k.ActualDurationSeconds} s, pings={k.PingsSent}, pongs={k.PongsReceived} " +
                     $"(with header {k.PongsWithHeader}, without {k.PongsWithoutHeader}, payload mismatches {k.PongPayloadMismatches}), " +
                     $"latency min/avg/max={k.PongLatencyMinMs}/{k.PongLatencyAvgMs}/{k.PongLatencyMaxMs} ms, " +
                     $"notifications={k.UnsolicitedNotifications}, presence checks={k.PresenceChecks}, in_completions={k.InCompletions}, zero_length_in={k.ZeroLengthIn}");
        }
        string stage = keepalive is null ? "stage 1" : "stage 2";
        log.Info(exitCode == 0 ? $"RESULT: {stage} succeeded." : $"RESULT: {stage} stopped (exit code {exitCode}).");
        return exitCode;
    }

    private static void PrintSummary(ProbeReport r, ProbeLog log)
    {
        log.Info("------------------------------------------------------------");
        log.Info($"Product name      : {r.ProductName ?? "-"}");
        log.Info($"Firmware version  : {r.FirmwareVersion ?? "-"}");
        log.Info($"Serial number     : {r.SerialNumber ?? "-"} (locked: {r.SerialNumberLocked?.ToString() ?? "-"})");
        log.Info($"OS / app version  : {r.OsName ?? "-"} {r.OsVersion ?? ""} / {r.AppVersion ?? "-"}");
        log.Info($"Reported product  : {r.ReportedProduct ?? "-"}");
        log.Info($"Decoder resolution: {Size(r.DecoderWidth, r.DecoderHeight)}");
        log.Info($"Output resolution : {Size(r.OutputWidth, r.OutputHeight)}");
        log.Info($"Panel             : {r.PanelKind ?? "-"}   usb_auto_keepalive: {r.UsbAutoKeepalive?.ToString() ?? "-"}");
        log.Info($"Authentication    : {(r.AuthenticationConfirmed ? "confirmed" : "NOT confirmed")} {r.AuthenticationValue}");
        log.Info("------------------------------------------------------------");
    }

    private static string Size(uint? w, uint? h) => w is null && h is null ? "-" : $"{w?.ToString() ?? "?"} x {h?.ToString() ?? "?"}";

    private static int IntOption(string[] args, string name, int fallback)
    {
        string? value = StringOption(args, name);
        return value is not null && int.TryParse(value, out int parsed) && parsed > 0 ? parsed : fallback;
    }

    private static string? StringOption(string[] args, string name)
    {
        int index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TryxControl.sln"))) dir = dir.Parent;
        return dir?.FullName ?? Directory.GetCurrentDirectory();
    }
}
