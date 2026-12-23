using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Google.Protobuf;
using TryxControl.Core.Wire;
using TryxControl.Probe.Logging;
using TryxControl.Probe.Protocol;
using TryxControl.Probe.Usb;

namespace TryxControl.Core.Device;

/// <summary>The device answered with an error code, an unexpected body, or not at all.</summary>
public sealed class TryxProtocolException(string message) : Exception(message);

/// <summary>Minimal transport contract, implemented by <see cref="UsbPrintTransport"/> (and by fakes in tests).</summary>
public interface ITryxTransport : IDisposable
{
    void Write(ReadOnlySpan<byte> data, int timeoutMs, string label);
    bool TryReceive(out byte[] chunk, int timeoutMs, CancellationToken cancellation);
    string? Fault { get; }
}

internal sealed class UsbTransportAdapter(UsbPrintTransport inner) : ITryxTransport
{
    public void Write(ReadOnlySpan<byte> data, int timeoutMs, string label) => inner.Write(data, timeoutMs, label);
    public bool TryReceive(out byte[] chunk, int timeoutMs, CancellationToken cancellation) => inner.TryReceive(out chunk, timeoutMs, cancellation);
    public string? Fault => inner.Fault;
    public void Dispose() => inner.Dispose();
}

/// <summary>
/// One open session with a TRYX PANORAMA (391a:1011) display. Every exchange is serialised on one lock.
/// The bulk IN read stays pending for the whole session (validated in stages 1 and 2).
///
/// Writes are only ever read-modify-write of the device's own UserConfiguration, followed by the
/// activation (empty OverlayLayout) and a readback that must match, or the transfer of one new media
/// file (<see cref="SendMedia"/>), which never replaces an existing one. No firmware or removal body exists.
/// </summary>
public sealed partial class TryxDevice : IDisposable
{
    public const int ResponseTimeoutMs = 3000;
    public const int WriteTimeoutMs = 2000;
    private const int MaxSkippedFrames = 32;
    private const int OptionalResponseWindowMs = 250;

    private readonly ITryxTransport _transport;
    private readonly ProbeLog _log;
    private readonly object _io = new();
    private readonly FrameDecoder _decoder = new();
    private readonly Queue<byte[]> _pending = new();
    private ulong _nextTrackId;
    private bool _disposed;

    public DeviceInformation Information { get; private set; } = new();
    public SystemConfiguration System { get; private set; } = new();
    public string Authentication { get; private set; } = "";
    public long PingsSent { get; private set; }
    public long PongsReceived { get; private set; }

    /// <summary>Raised (outside the I/O lock) for device notifications such as play-finished events.</summary>
    public event Action<Response>? Notification;

    internal TryxDevice(ITryxTransport transport, ProbeLog log)
    {
        _transport = transport;
        _log = log;
        Span<byte> seed = stackalloc byte[8];
        RandomNumberGenerator.Fill(seed);
        _nextTrackId = BitConverter.ToUInt64(seed) | 1UL;
    }

    /// <summary>Finds the single RK PANO interface, opens it exclusively, arms the bulk IN and runs the bootstrap.</summary>
    public static TryxDevice Connect(ProbeLog log)
    {
        var devices = DeviceLocator.Find(DeviceLocator.TryxVendorId, DeviceLocator.PanoramaProductId);
        if (devices.Count != 1)
        {
            throw new TryxProtocolException(devices.Count == 0
                ? "TRYX PANORAMA (391a:1011) not found on USB."
                : $"{devices.Count} TRYX PANORAMA interfaces found; exactly one is supported.");
        }
        var usb = UsbPrintTransport.Open(devices[0].InterfacePath, log);
        try
        {
            usb.StartReceiving();
            var device = new TryxDevice(new UsbTransportAdapter(usb), log);
            device.Bootstrap();
            return device;
        }
        catch
        {
            usb.Dispose();
            throw;
        }
    }

    public static TryxDevice Attach(ITryxTransport transport, ProbeLog log)
    {
        var device = new TryxDevice(transport, log);
        device.Bootstrap();
        return device;
    }

    /// <summary>The same three read-only queries, with the same bytes, as the validated stage-1 Probe.</summary>
    private void Bootstrap()
    {
        Information = Transact(new Request { DeviceInformationQuery = new QueryToken { Dummy = "NA" } },
            Response.BodyOneofCase.DeviceInformation, fixedTrackZero: true).DeviceInformation;
        System = Transact(new Request { SystemConfigurationQuery = new QueryToken { Dummy = "NA" } },
            Response.BodyOneofCase.SystemConfiguration, fixedTrackZero: true).SystemConfiguration;
        Authentication = Transact(new Request { DeviceAuthenticationQuery = new DeviceAuthQuery { Key = 1 } },
            Response.BodyOneofCase.DeviceAuthentication, fixedTrackZero: true).DeviceAuthentication.Auth;
        _log.Info($"Connected: {Information.ProductName} firmware {Information.FirmwareVersion} app {Information.AppVersion}, auth \"{Authentication}\".");
    }

    // ---- Read queries ----------------------------------------------------------------------

    public MediaCatalog QueryMediaCatalog() =>
        Transact(new Request { MediaCatalogQuery = new QueryToken { Dummy = "NA" } }, Response.BodyOneofCase.MediaCatalog).MediaCatalog;

    public UserConfiguration QueryUserConfiguration() =>
        Transact(new Request { UserConfigurationQuery = new QueryToken { Dummy = "NA" } }, Response.BodyOneofCase.UserConfiguration).UserConfiguration;

    // ---- Keepalive ---------------------------------------------------------------------------

    /// <summary>Untracked Ping "hello?"; the device answers Pong "Hey!" (observed), which is optional.</summary>
    public void Ping()
    {
        lock (_io)
        {
            ThrowIfFaulted();
            var request = new Request { Header = new WireHeader(), Ping = new Ping { Payload = ByteString.CopyFromUtf8("hello?") } };
            byte[] frame = FrameCodec.Encode(request.ToByteArray());
            _transport.Write(frame, WriteTimeoutMs, "Ping");
            PingsSent++;
            DrainOptional(OptionalResponseWindowMs, trackId: null);
        }
    }

    // ---- Overlay (metrics on top of the media) ----------------------------------------------

    /// <summary>Activates an overlay layout (tracked; response optional, an error code fails).</summary>
    public void SetOverlay(OverlayLayout layout)
    {
        lock (_io)
        {
            ThrowIfFaulted();
            WriteTrackedOnly(new Request { OverlayLayout = layout }, "OverlayLayout");
        }
    }

    /// <summary>Re-sends the layout as the untracked "lease" the vendor app alternates with Ping every 2 s.</summary>
    public void RefreshOverlayLease(OverlayLayout layout)
    {
        lock (_io)
        {
            ThrowIfFaulted();
            var request = new Request { Header = new WireHeader(), OverlayLayout = layout };
            _transport.Write(FrameCodec.Encode(request.ToByteArray()), WriteTimeoutMs, "OverlayLayout (lease)");
            DrainOptional(OptionalResponseWindowMs, trackId: null);
        }
    }

    /// <summary>Headerless, write-only label text update (once per second).</summary>
    public void SendMetrics(MetricBatch batch)
    {
        lock (_io)
        {
            ThrowIfFaulted();
            var request = new Request { MetricBatch = batch };
            _transport.Write(FrameCodec.Encode(request.ToByteArray()), WriteTimeoutMs, "MetricBatch");
            DrainOptional(0, trackId: null);
        }
    }

    /// <summary>After an overlay refusal: consume (and log) the replies still queued for earlier overlay frames.</summary>
    public int DiscardQueuedReplies(int windowMs)
    {
        lock (_io)
        {
            int count = 0;
            var deadline = Environment.TickCount64 + windowMs;
            while (NextResponse((int)Math.Max(0, deadline - Environment.TickCount64)) is { } response)
            {
                count++;
                _log.Info($"Discarded queued reply: {JsonFormatter.Default.Format(response)}");
            }
            return count;
        }
    }

    // ---- Configuration writes ----------------------------------------------------------------

    /// <summary>
    /// Read-modify-write: reads the device's configuration, lets <paramref name="change"/> edit a copy, writes it
    /// (Acknowledgement required), activates it and reads it back. Returns the configuration read back.
    /// </summary>
    public UserConfiguration ApplyUserConfiguration(Action<UserConfiguration> change, Func<UserConfiguration, string?> verify)
    {
        lock (_io)
        {
            UserConfiguration current = QueryUserConfiguration();
            if (current.WorkConfig is null || current.DisplayConfig is null)
            {
                throw new TryxProtocolException("The device configuration has no work or display section; refusing a synthetic write.");
            }
            UserConfiguration next = current.Clone();
            change(next);
            Validate(next);
            if (next.Equals(current))
            {
                _log.Info("Configuration unchanged; nothing written.");
                return current;
            }
            _log.Info($"Writing user configuration: {JsonFormatter.Default.Format(next)}");
            Transact(new Request { UserConfiguration = next }, Response.BodyOneofCase.Acknowledgement);
            WriteTrackedOnly(new Request { OverlayLayout = new OverlayLayout() }, "OverlayLayout (activation)");
            UserConfiguration readback = QueryUserConfiguration();
            string? mismatch = verify(readback);
            if (mismatch is not null)
            {
                throw new TryxProtocolException($"Device readback does not match the requested change: {mismatch}");
            }
            return readback;
        }
    }

    public UserConfiguration SetBrightness(int percent)
    {
        if (percent is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(percent), "Brightness must be 0-100.");
        return ApplyUserConfiguration(c => c.DisplayConfig.BacklightBrightness = (uint)percent,
            r => r.DisplayConfig?.BacklightBrightness == (uint)percent ? null : $"brightness reads {r.DisplayConfig?.BacklightBrightness}");
    }

    public UserConfiguration SetBacklight(bool on) =>
        ApplyUserConfiguration(c => c.DisplayConfig.BacklightEnable = on,
            r => r.DisplayConfig?.BacklightEnable == on ? null : "display power");

    /// <summary>Plays one media file already stored on the device (from <see cref="QueryMediaCatalog"/>).</summary>
    public UserConfiguration PlayMedia(string deviceFile, WorkConfiguration.Types.LoopMode loop)
    {
        if (!IsSafeMediaName(deviceFile)) throw new ArgumentException($"Unsupported media name: {deviceFile}");
        return ApplyUserConfiguration(c =>
        {
            c.WorkConfig.MediaMode = WorkConfiguration.Types.MediaMode.MediaSingle;
            c.WorkConfig.LoopMode = loop;
            c.WorkConfig.SingleModeMediaFile = deviceFile;
            c.DisplayConfig.BacklightEnable = true;
        }, r => r.WorkConfig?.SingleModeMediaFile == deviceFile && r.WorkConfig.MediaMode == WorkConfiguration.Types.MediaMode.MediaSingle
            ? null : $"media reads \"{r.WorkConfig?.SingleModeMediaFile}\"");
    }

    // ---- Media transfer ----------------------------------------------------------------------

    public const int TransferChunkSize = 0x40000;
    public const long MaxMediaSize = 200L * 1024 * 1024;
    private const int TransferWriteTimeoutMs = 15000;
    private const int TransferResponseTimeoutMs = 30000;

    [GeneratedRegex(@"^\d{4}-\d\d-\d\d_\d\d-\d\d-\d\d-\d{3}\.(png|gif|mp4)\.h264_2240x1080$")]
    private static partial Regex UploadName();

    /// <summary>Same naming as the files KANALI stored on the display.</summary>
    public static string NewMediaName(DateTime at, string extension) => $"{at:yyyy-MM-dd_HH-mm-ss-fff}.{extension}.h264_2240x1080";

    /// <summary>
    /// Stores one new H.264 file: begin, 256 KiB chunks, end. Each step needs an OK status before the next, and the
    /// file must then appear in the catalog. Any failure ends the session, so no transfer is resumed half-way.
    /// </summary>
    public void SendMedia(string name, Stream content, Action<long, long>? progress = null)
    {
        if (!UploadName().IsMatch(name)) throw new ArgumentException($"Unsupported media name: {name}");
        long size = content.Length;
        if (size is <= 0 or > MaxMediaSize) throw new ArgumentException($"Unsupported media size: {size} bytes");
        lock (_io)
        {
            if (Contains(QueryMediaCatalog(), name)) throw new TryxProtocolException($"{name} already exists on the display.");
            _log.Info($"Sending media {name}, {size} bytes.");
            ulong track = AllocateTrackId();
            Step(new Request { TransferBegin = new TransferBegin { FileName = ByteString.CopyFromUtf8(name), FileSize = (uint)size } },
                Response.BodyOneofCase.TransferBeginStatus, r => r.TransferBeginStatus);

            var buffer = new byte[TransferChunkSize];
            long sent = 0;
            long lastPing = Environment.TickCount64;
            while (sent < size)
            {
                int count = content.ReadAtLeast(buffer.AsSpan(0, (int)Math.Min(buffer.Length, size - sent)), (int)Math.Min(buffer.Length, size - sent));
                Step(new Request { TransferChunk = new TransferChunk { FileData = ByteString.CopyFrom(buffer, 0, count) } },
                    Response.BodyOneofCase.TransferChunkStatus, r => r.TransferChunkStatus);
                sent += count;
                progress?.Invoke(sent, size);
                if (Environment.TickCount64 - lastPing >= 2000)
                {
                    Ping();
                    lastPing = Environment.TickCount64;
                }
            }
            Step(new Request { TransferEnd = new TransferEnd { FileType = ByteString.CopyFromUtf8("media"), Checksum = 0 } },
                Response.BodyOneofCase.TransferEndStatus, r => r.TransferEndStatus);

            for (int attempt = 0; !Contains(QueryMediaCatalog(), name); attempt++)
            {
                if (attempt == 10) throw new TryxProtocolException("The display accepted the file but does not list it.");
                Thread.Sleep(500);
            }
            _log.Info($"Media {name} stored and listed by the display.");

            void Step(Request request, Response.BodyOneofCase expected, Func<Response, TransferStatus> read)
            {
                var status = read(Transact(request, expected, track, TransferWriteTimeoutMs, TransferResponseTimeoutMs)).Status;
                if (status == TransferStatus.Types.Code.SpaceNotEnough) throw new TryxProtocolException(Lang.T("la mémoire de l'écran est pleine.", "the display's memory is full."));
                if (status != TransferStatus.Types.Code.Ok) throw new TryxProtocolException($"{request.BodyCase} refused: {status}.");
            }
        }
    }

    private static bool Contains(MediaCatalog catalog, string name) =>
        catalog.MediaFileList.Concat(catalog.PresetFileList).Any(e => MediaName(e) == name);

    /// <summary>Restores a configuration previously read from this device (backup).</summary>
    public UserConfiguration Restore(UserConfiguration backup) =>
        ApplyUserConfiguration(c =>
        {
            c.WorkConfig = backup.WorkConfig.Clone();
            c.DisplayConfig = backup.DisplayConfig.Clone();
        }, r => r.WorkConfig.Equals(backup.WorkConfig) && r.DisplayConfig.Equals(backup.DisplayConfig) ? null : "restored configuration");

    /// <summary>The name the configuration uses: the catalog path's file name (with its extension).</summary>
    public static string MediaName(MediaEntry entry)
    {
        string name = entry.FilePath.Trim();
        int slash = name.LastIndexOfAny(['/', '\\']);
        if (slash >= 0) name = name[(slash + 1)..];
        string ext = entry.FileExt.Trim();
        if (ext.Length > 0 && !name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) name += ext.StartsWith('.') ? ext : "." + ext;
        return name;
    }

    public static bool IsSafeMediaName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 255 && !name.Contains("..") &&
        name.All(ch => ch >= 0x20 && ch != '\\' && ch != '/' && ch != ':' && ch != '*' && ch != '?' && ch != '"' && ch != '<' && ch != '>' && ch != '|');

    private static void Validate(UserConfiguration c)
    {
        if (c.DisplayConfig.BacklightBrightness > 100) throw new TryxProtocolException("Brightness above 100.");
        if (c.DisplayConfig.UiRotation is not (0 or 90 or 180 or 270) || c.DisplayConfig.MediaRotation is not (0 or 90 or 180 or 270))
            throw new TryxProtocolException("Invalid rotation.");
        if (c.WorkConfig.MediaMode == WorkConfiguration.Types.MediaMode.MediaSingle && !IsSafeMediaName(c.WorkConfig.SingleModeMediaFile))
            throw new TryxProtocolException("Refusing to write an empty or unsafe media name.");
    }

    // ---- Exchange core ---------------------------------------------------------------------

    internal Response Transact(Request request, Response.BodyOneofCase expected, bool fixedTrackZero = false) =>
        Transact(request, expected, fixedTrackZero ? 0 : AllocateTrackId(), WriteTimeoutMs, ResponseTimeoutMs);

    private Response Transact(Request request, Response.BodyOneofCase expected, ulong trackId, int writeTimeoutMs, int responseTimeoutMs)
    {
        lock (_io)
        {
            ThrowIfFaulted();
            request.Header = new WireHeader { Version = 1, TrackId = trackId };
            byte[] frame = FrameCodec.Encode(request.ToByteArray());
            _log.Detail($"OUT {request.BodyCase} track {trackId}");
            _transport.Write(frame, writeTimeoutMs, $"{request.BodyCase} track {trackId}");

            var deadline = Environment.TickCount64 + responseTimeoutMs;
            for (int skipped = 0; skipped <= MaxSkippedFrames;)
            {
                int remaining = (int)Math.Max(0, deadline - Environment.TickCount64);
                Response? response = NextResponse(remaining);
                if (response is null)
                {
                    throw new TryxProtocolException($"No {expected} response within {responseTimeoutMs} ms.");
                }
                bool ours = response.Header is { Version: 1 } h && h.TrackId == trackId;
                if (ours && response.Error is { } error && error.Code != ProtocolError.Types.Code.Success)
                {
                    throw new TryxProtocolException($"Device rejected {request.BodyCase}: {error.Code} \"{error.Why}\"");
                }
                if (ours && response.BodyCase == expected)
                {
                    return response;
                }
                if (ours && response.BodyCase != Response.BodyOneofCase.Pong && response.BodyCase != Response.BodyOneofCase.AsynchronousEvent)
                {
                    throw new TryxProtocolException($"Unexpected {response.BodyCase} for {request.BodyCase} (expected {expected}).");
                }
                Skip(response);
                skipped++;
            }
            throw new TryxProtocolException($"Too many unrelated frames while waiting for {expected}.");
        }
    }

    private void WriteTrackedOnly(Request request, string label)
    {
        ulong trackId = AllocateTrackId();
        request.Header = new WireHeader { Version = 1, TrackId = trackId };
        _transport.Write(FrameCodec.Encode(request.ToByteArray()), WriteTimeoutMs, $"{label} track {trackId}");
        DrainOptional(OptionalResponseWindowMs, trackId);
    }

    /// <summary>Consumes frames for a short window; an error code for <paramref name="trackId"/> (or untracked) fails.</summary>
    private void DrainOptional(int windowMs, ulong? trackId)
    {
        var deadline = Environment.TickCount64 + windowMs;
        while (true)
        {
            int remaining = (int)(deadline - Environment.TickCount64);
            if (remaining <= 0 && _pending.Count == 0) return;
            Response? response = NextResponse(Math.Max(0, remaining));
            if (response is null) return;
            if (response.Error is { } error && error.Code != ProtocolError.Types.Code.Success &&
                (trackId is null || response.Header?.TrackId == trackId))
            {
                throw new TryxProtocolException($"Device returned {error.Code} \"{error.Why}\".");
            }
            if (response.BodyCase == Response.BodyOneofCase.Pong) PongsReceived++;
            else Skip(response);
            if (trackId is not null && response.Header?.TrackId == trackId) return;
        }
    }

    private void Skip(Response response)
    {
        if (response.BodyCase == Response.BodyOneofCase.Pong)
        {
            PongsReceived++;
            return;
        }
        _log.Info($"Device notification / unrelated frame: {JsonFormatter.Default.Format(response)}");
        var handler = Notification;
        if (handler is not null) ThreadPool.QueueUserWorkItem(_ => handler(response));
    }

    private Response? NextResponse(int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (_pending.Count == 0)
        {
            int remaining = (int)Math.Max(0, deadline - Environment.TickCount64);
            if (!_transport.TryReceive(out byte[] chunk, remaining, CancellationToken.None))
            {
                ThrowIfFaulted();
                return null;
            }
            foreach (var result in _decoder.Push(chunk))
            {
                if (result.Kind == DecodeEvent.DiscardedBytes)
                {
                    throw new TryxProtocolException($"{result.Data.Length} bytes outside a TRYX frame: {Convert.ToHexString(result.Data)}");
                }
                _pending.Enqueue(result.Data);
            }
        }
        byte[] payload = _pending.Dequeue();
        try
        {
            return Response.Parser.ParseFrom(payload);
        }
        catch (InvalidProtocolBufferException ex)
        {
            throw new TryxProtocolException($"Undecodable response {Convert.ToHexString(payload)}: {ex.Message}");
        }
    }

    private ulong AllocateTrackId()
    {
        ulong id = _nextTrackId++;
        if (id == 0) id = _nextTrackId++;
        return id;
    }

    private void ThrowIfFaulted()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_transport.Fault is { } fault) throw new UsbTransportException(fault);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_io)
        {
            _transport.Dispose();
        }
    }
}
