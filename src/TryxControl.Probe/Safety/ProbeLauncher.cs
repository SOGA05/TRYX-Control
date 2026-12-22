using TryxControl.Probe.Logging;

namespace TryxControl.Probe.Safety;

/// <summary>Single-owner lock for the device across TRYX Control processes.</summary>
public interface IDeviceOwnerLock : IDisposable
{
    bool TryAcquire();
}

public sealed class GlobalMutexOwnerLock : IDeviceOwnerLock
{
    private const string Name = @"Global\TryxControl.UsbDeviceOwner";
    private readonly Mutex _mutex = new(initiallyOwned: false, Name);
    private bool _owned;

    public bool TryAcquire()
    {
        try
        {
            _owned = _mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            _owned = true; // previous owner died; the lock is ours now
        }
        return _owned;
    }

    public void Dispose()
    {
        if (_owned) _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}

public interface IProbeEnvironment
{
    IProcessSystem Processes { get; }
    IUserConfirmation Confirmation { get; }
    /// <summary>Number of 391a:1011 usbprint interfaces present (enumeration only).</summary>
    int CountDevices();
    IDeviceOwnerLock CreateOwnerLock();
}

public static class ProbeExitCodes
{
    public const int Ok = 0;
    public const int ForbiddenProcessRunning = 2;
    public const int DeviceNotPresent = 3;
    public const int CloseKanaliFailed = 6;
    public const int AnotherOwner = 2; // unchanged from the first Probe version
}

/// <summary>
/// Pre-USB safety gates, in order. The USB stage is invoked only if every gate passes:
///  0. (--close-kanali only) close KANALI and its bridge, with confirmation before any Kill;
///  1. no KANALI / bridge / firmware process running (unchanged behaviour without --close-kanali);
///  2. exactly one RK PANO device present;
///  3. no other TRYX Control process owns the device.
/// Gate 4 (exclusive handle) is the first step of the USB stage, before any transfer.
/// </summary>
public sealed class ProbeLauncher(IProbeEnvironment environment, ProbeLog log, TimeSpan closeGracePeriod)
{
    public int Run(bool closeKanali, Func<int> usbStage)
    {
        if (closeKanali)
        {
            var shutdown = new KanaliShutdown(environment.Processes, environment.Confirmation, log, closeGracePeriod);
            ShutdownResult result = shutdown.Execute();
            if (!result.Success)
            {
                log.Error($"Gate 0 failed (--close-kanali): {result.Message}");
                return result.Outcome == ShutdownOutcome.FlashToolRunning
                    ? ProbeExitCodes.ForbiddenProcessRunning
                    : ProbeExitCodes.CloseKanaliFailed;
            }
        }

        var running = environment.Processes.Find(TryxProcesses.All);
        if (running.Count > 0)
        {
            string names = string.Join(", ", running.Select(p => $"{p.Name}.exe (PID {p.Pid})"));
            log.Error($"Refusing to start: {names} running. Close KANALI completely first (or use --close-kanali).");
            return ProbeExitCodes.ForbiddenProcessRunning;
        }
        log.Info("Gate 1 OK: no KANALI / UDB / bridge / firmware process running.");

        int devices = environment.CountDevices();
        if (devices != 1)
        {
            log.Error($"Gate 2 failed: expected exactly one 391a:1011 usbprint interface, found {devices}. Stopping.");
            return ProbeExitCodes.DeviceNotPresent;
        }
        log.Info("Gate 2 OK: RK PANO present.");

        using IDeviceOwnerLock ownerLock = environment.CreateOwnerLock();
        if (!ownerLock.TryAcquire())
        {
            log.Error("Gate 3 failed: another TRYX Control process owns the device.");
            return ProbeExitCodes.AnotherOwner;
        }
        log.Info("Gate 3 OK: device owner lock acquired.");

        return usbStage();
    }
}

public sealed class WindowsProbeEnvironment : IProbeEnvironment
{
    public IProcessSystem Processes { get; } = new WindowsProcessSystem();
    public IUserConfirmation Confirmation { get; } = new ConsoleConfirmation();

    public int CountDevices() =>
        Usb.DeviceLocator.Find(Usb.DeviceLocator.TryxVendorId, Usb.DeviceLocator.PanoramaProductId).Count;

    public IDeviceOwnerLock CreateOwnerLock() => new GlobalMutexOwnerLock();
}
