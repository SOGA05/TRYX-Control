using TryxControl.Probe.Safety;

namespace TryxControl.Core.Device;

/// <summary>
/// The same guards as the Probe gates: never share the display with KANALI / its bridge, never run while a
/// firmware tool is present, and only one TRYX Control process may own the device.
/// The mutex is thread-affine: create and dispose this object on the same thread.
/// </summary>
public sealed class DeviceGuard : IDisposable
{
    private const string MutexName = @"Global\TryxControl.UsbDeviceOwner";
    private readonly Mutex _mutex = new(initiallyOwned: false, MutexName);
    private bool _owned;

    public bool TryAcquire()
    {
        try { _owned = _mutex.WaitOne(0); }
        catch (AbandonedMutexException) { _owned = true; }
        return _owned;
    }

    /// <summary>Names of KANALI / bridge / firmware processes currently running (empty = OK to use the device).</summary>
    public static IReadOnlyList<ProcessInfo> ConflictingProcesses() =>
        new WindowsProcessSystem().Find(TryxProcesses.All);

    public static bool AnyFlashTool(IEnumerable<ProcessInfo> processes) =>
        processes.Any(p => TryxProcesses.IsFlashTool(p.Name));

    public void Dispose()
    {
        if (_owned) _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}
