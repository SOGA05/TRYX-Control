using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using TryxControl.Probe.Logging;

namespace TryxControl.Probe.Usb;

/// <summary>Raised when the transport is no longer usable. The Probe stops on any fault.</summary>
public sealed class UsbTransportException(string message) : Exception(message);

/// <summary>
/// Byte transport over the usbprint.sys device interface, using only CreateFile,
/// ReadFile and WriteFile in overlapped mode (the same primitives as the official
/// bridge). No IOCTL, no driver change.
///
/// Guarantees:
///  - the handle is opened with share mode 0, so no other process (KANALI's UDB.exe
///    included) can hold the device at the same time;
///  - one bulk IN read is kept pending at all times by a dedicated thread and re-armed
///    as soon as it completes (DXVSI 2.5.3 fix: an un-polled Panorama drops off USB);
///  - every transfer is logged as raw hex;
///  - any Win32 error latches a fault; nothing is retried silently;
///  - native buffers whose I/O could not be confirmed cancelled are never freed.
/// </summary>
public sealed unsafe class UsbPrintTransport : IDisposable
{
    public const int ReadBufferSize = 64 * 1024; // multiple of the 512-byte high-speed bulk packet
    private const int CancelConfirmTimeoutMs = 2000;

    private readonly SafeFileHandle _handle;
    private readonly ProbeLog _log;
    private readonly ManualResetEvent _stop = new(false);
    private readonly ManualResetEvent _readEvent = new(false);
    private readonly ManualResetEvent _writeEvent = new(false);
    private readonly BlockingCollection<byte[]> _incoming = new(new ConcurrentQueue<byte[]>());
    private readonly object _writeGate = new();
    private readonly Thread _reader;

    private Native.OVERLAPPED* _readOverlapped;
    private byte* _readBuffer;
    private bool _readMemoryLeaked;
    private readonly ManualResetEvent _firstReadArmed = new(false);
    private volatile string? _fault;
    private int _disposed;
    private int _readerStarted; // explicit flag: never infer from Thread.ThreadState

    public long ReadCompletions;
    public long ZeroLengthReads;
    public long BytesIn;
    public long BytesOut;

    public string? Fault => _fault;
    public string DevicePath { get; }

    private UsbPrintTransport(SafeFileHandle handle, string devicePath, ProbeLog log)
    {
        _handle = handle;
        _log = log;
        DevicePath = devicePath;
        _readOverlapped = (Native.OVERLAPPED*)NativeMemory.AllocZeroed((nuint)sizeof(Native.OVERLAPPED));
        _readBuffer = (byte*)NativeMemory.AllocZeroed(ReadBufferSize);
        _reader = new Thread(ReaderLoop) { IsBackground = true, Name = "tryx-bulk-in" };
    }

    public static UsbPrintTransport Open(string devicePath, ProbeLog log)
    {
        log.Info($"Opening usbprint interface exclusively (share mode 0): {devicePath}");
        SafeFileHandle handle = Native.CreateFileW(devicePath, Native.GENERIC_READ | Native.GENERIC_WRITE,
            Native.FILE_SHARE_NONE, IntPtr.Zero, Native.OPEN_EXISTING, Native.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            string hint = error is Native.ERROR_SHARING_VIOLATION or Native.ERROR_ACCESS_DENIED
                ? " The device is held by another process (KANALI UDB.exe?). Close KANALI completely."
                : string.Empty;
            throw new UsbTransportException($"CreateFile failed, Win32 error {error}.{hint}");
        }
        log.Info("Gate 4 OK: exclusive handle opened (no transfer issued yet).");
        return new UsbPrintTransport(handle, devicePath, log);
    }

    public bool ReaderStarted => Volatile.Read(ref _readerStarted) == 1;

    /// <summary>True once a bulk IN ReadFile has been accepted by the driver (pending or completed).</summary>
    public bool ReadArmed => _firstReadArmed.WaitOne(0);

    /// <summary>
    /// Starts the permanent bulk IN reader and waits until its first ReadFile is
    /// actually pending in the driver. Throws (and the Probe stops) otherwise.
    /// </summary>
    public void StartReceiving(int armTimeoutMs = 1000)
    {
        if (Interlocked.Exchange(ref _readerStarted, 1) == 0)
        {
            _log.Info("Starting the permanent bulk IN reader...");
            _reader.Start();
        }
        if (!_firstReadArmed.WaitOne(armTimeoutMs) || _fault is not null)
        {
            throw new UsbTransportException(_fault ?? $"Bulk IN was not armed within {armTimeoutMs} ms");
        }
        _log.Info("Bulk IN armed: a ReadFile is pending before any request is sent.");
    }

    // ------------------------------------------------------------------ bulk IN

    private void ReaderLoop()
    {
        int idleBackoffMs = 0;
        var waitSet = new WaitHandle[] { _readEvent, _stop };
        try
        {
            while (!_stop.WaitOne(0))
            {
                *_readOverlapped = default;
                _readOverlapped->hEvent = _readEvent.SafeWaitHandle.DangerousGetHandle();
                _readEvent.Reset();

                bool completedSynchronously = Native.ReadFile(_handle, _readBuffer, ReadBufferSize, IntPtr.Zero, _readOverlapped);
                if (!completedSynchronously)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error != Native.ERROR_IO_PENDING)
                    {
                        Latch($"ReadFile (bulk IN) failed immediately, Win32 error {error}{DescribeError(error)}");
                        return;
                    }
                }
                _firstReadArmed.Set();

                if (WaitHandle.WaitAny(waitSet) == 1)
                {
                    CancelPendingRead();
                    return;
                }

                if (!Native.GetOverlappedResult(_handle, _readOverlapped, out uint read, false))
                {
                    int error = Marshal.GetLastWin32Error();
                    Latch($"Bulk IN completed with Win32 error {error}{DescribeError(error)}");
                    return;
                }

                Interlocked.Increment(ref ReadCompletions);
                if (read == 0)
                {
                    // The device ended an idle IN without data: re-arm after a short,
                    // growing delay (20 ms .. 200 ms), as the community driver does.
                    Interlocked.Increment(ref ZeroLengthReads);
                    idleBackoffMs = idleBackoffMs == 0 ? Native.IdleBackoffInitialMs : Math.Min(idleBackoffMs * 2, Native.IdleBackoffMaxMs);
                    _log.Detail($"Bulk IN: zero-length completion, re-arm in {idleBackoffMs} ms");
                    if (_stop.WaitOne(idleBackoffMs)) return;
                    continue;
                }

                idleBackoffMs = 0;
                var chunk = new ReadOnlySpan<byte>(_readBuffer, (int)read).ToArray();
                Interlocked.Add(ref BytesIn, read);
                _log.Hex($"USB IN  raw chunk #{ReadCompletions}", chunk);
                _incoming.Add(chunk);
            }
        }
        catch (Exception ex)
        {
            Latch($"Bulk IN reader crashed: {ex.GetType().Name}: {ex.Message}");
            CancelPendingRead();
        }
        finally
        {
            _incoming.CompleteAdding();
        }
    }

    private void CancelPendingRead()
    {
        if (_readMemoryLeaked) return;
        bool cancelIssued = Native.CancelIoEx(_handle, _readOverlapped);
        int cancelError = cancelIssued ? 0 : Marshal.GetLastWin32Error();
        if (!cancelIssued && cancelError == Native.ERROR_NOT_FOUND)
        {
            return; // nothing pending
        }
        if (!_readEvent.WaitOne(CancelConfirmTimeoutMs))
        {
            _readMemoryLeaked = true;
            _log.Error("Pending bulk IN did not confirm cancellation within 2 s; its buffer is intentionally leaked.");
            return;
        }
        if (Native.GetOverlappedResult(_handle, _readOverlapped, out uint read, false) && read > 0)
        {
            var chunk = new ReadOnlySpan<byte>(_readBuffer, (int)read).ToArray();
            _log.Hex("USB IN  raw chunk received while cancelling (not processed)", chunk);
        }
        _log.Detail("Pending bulk IN cancelled.");
    }

    /// <summary>Waits for the next raw chunk received from the device.</summary>
    public bool TryReceive(out byte[] chunk, int timeoutMs, CancellationToken cancellation)
    {
        chunk = Array.Empty<byte>();
        try
        {
            if (_incoming.TryTake(out byte[]? taken, timeoutMs, cancellation))
            {
                chunk = taken;
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidOperationException)
        {
            // Collection completed: the reader stopped.
        }
        if (_fault is not null) throw new UsbTransportException(_fault);
        return false;
    }

    // ------------------------------------------------------------------ bulk OUT

    /// <summary>Writes the whole buffer or throws. A partial write is a fault.</summary>
    public void Write(ReadOnlySpan<byte> data, int timeoutMs, string label)
    {
        if (_fault is not null) throw new UsbTransportException(_fault);
        if (!ReadArmed)
        {
            // Never send a request without a pending bulk IN to receive the answer.
            throw Latch($"Refusing bulk OUT '{label}': the bulk IN reader is not armed");
        }
        lock (_writeGate)
        {
            _log.Hex($"USB OUT {label}", data);
            var overlapped = (Native.OVERLAPPED*)NativeMemory.AllocZeroed((nuint)sizeof(Native.OVERLAPPED));
            var buffer = (byte*)NativeMemory.Alloc((nuint)data.Length);
            bool leak = false;
            try
            {
                data.CopyTo(new Span<byte>(buffer, data.Length));
                overlapped->hEvent = _writeEvent.SafeWaitHandle.DangerousGetHandle();
                _writeEvent.Reset();

                if (!Native.WriteFile(_handle, buffer, (uint)data.Length, IntPtr.Zero, overlapped))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error != Native.ERROR_IO_PENDING)
                    {
                        throw Latch($"WriteFile (bulk OUT) failed immediately, Win32 error {error}{DescribeError(error)}");
                    }
                }

                int signalled = WaitHandle.WaitAny(new WaitHandle[] { _writeEvent, _stop }, timeoutMs);
                if (signalled != 0)
                {
                    Native.CancelIoEx(_handle, overlapped);
                    if (!_writeEvent.WaitOne(CancelConfirmTimeoutMs))
                    {
                        leak = true;
                        _log.Error("Bulk OUT did not confirm cancellation within 2 s; its buffer is intentionally leaked.");
                    }
                    throw Latch(signalled == WaitHandle.WaitTimeout
                        ? $"Bulk OUT timed out after {timeoutMs} ms"
                        : "Bulk OUT cancelled by shutdown");
                }

                if (!Native.GetOverlappedResult(_handle, overlapped, out uint written, false))
                {
                    int error = Marshal.GetLastWin32Error();
                    throw Latch($"Bulk OUT completed with Win32 error {error}{DescribeError(error)}");
                }
                if (written != data.Length)
                {
                    throw Latch($"Partial bulk OUT: {written}/{data.Length} bytes written");
                }
                Interlocked.Add(ref BytesOut, written);
                _log.Detail($"Bulk OUT complete: {written} bytes");
            }
            finally
            {
                if (!leak)
                {
                    NativeMemory.Free(buffer);
                    NativeMemory.Free(overlapped);
                }
            }
        }
    }

    // ------------------------------------------------------------------ lifecycle

    private UsbTransportException Latch(string message)
    {
        if (_fault is null)
        {
            _fault = message;
            _log.Error($"USB FAULT: {message}");
        }
        return new UsbTransportException(message);
    }

    private static string DescribeError(int error) => error switch
    {
        Native.ERROR_DEVICE_NOT_CONNECTED => " (device not connected: it left the bus)",
        Native.ERROR_GEN_FAILURE => " (device not functioning / stalled)",
        Native.ERROR_OPERATION_ABORTED => " (I/O aborted)",
        Native.ERROR_FILE_NOT_FOUND => " (device removed)",
        _ => string.Empty,
    };

    /// <summary>
    /// Stops the reader, cancels any pending I/O and closes the handle.
    /// Never throws: a failure while closing must not hide the error that caused it.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        bool joined = true;
        try
        {
            _log.Info("Closing transport: stopping bulk IN reader...");
            _stop.Set();
            if (ReaderStarted)
            {
                joined = _reader.Join(CancelConfirmTimeoutMs + 1000);
                if (!joined)
                {
                    _log.Error("Bulk IN reader did not stop in time; cancelling I/O from the closing thread.");
                    Native.CancelIoEx(_handle, null);
                    _readMemoryLeaked = true;
                }
            }
            else
            {
                _log.Info("Bulk IN reader was never started.");
            }

            lock (_writeGate)
            {
                _handle.Dispose();
            }
            _log.Info($"Device handle closed. bytes_out={BytesOut} bytes_in={BytesIn} in_completions={ReadCompletions} zero_length_in={ZeroLengthReads}");
        }
        catch (Exception ex)
        {
            _readMemoryLeaked = true; // unknown I/O state: never free buffers the driver may still use
            try { _log.Error($"Error while closing the transport (ignored, the original error is kept): {ex.GetType().Name}: {ex.Message}"); }
            catch { /* logging must not throw either */ }
            try { _handle.Dispose(); } catch { /* best effort */ }
        }
        finally
        {
            if (!_readMemoryLeaked)
            {
                NativeMemory.Free(_readBuffer);
                NativeMemory.Free(_readOverlapped);
            }
            _readBuffer = null;
            _readOverlapped = null;
            if (joined)
            {
                _incoming.Dispose(); // a reader that never stopped may still complete it
            }
        }
    }
}
