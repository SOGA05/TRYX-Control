using System.Diagnostics;
using Google.Protobuf;
using TryxControl.Probe.Logging;
using TryxControl.Probe.Usb;
using TryxControl.Probe.Wire;

namespace TryxControl.Probe.Protocol;

/// <summary>Stops the Probe: an unexpected answer, a USB fault or a timeout.</summary>
public sealed class ProbeStopException(string message) : Exception(message);

public sealed record ProbeOptions(int ResponseTimeoutMs, int WriteTimeoutMs, int DrainMs);

public sealed class ExchangeRecord
{
    public required string Name { get; init; }
    public required string SentFrameHex { get; init; }
    public ulong RequestTrackId { get; init; }
    public ulong? ResponseTrackId { get; set; }
    public string? ResponseBody { get; set; }
    public List<string> ReceivedFramesHex { get; } = new();
    public List<string> SkippedFramesHex { get; } = new();
    public string? ResponseJson { get; set; }
    public string? ResponseRawFields { get; set; }
    public long ElapsedMs { get; set; }
}

public sealed class ProbeReport
{
    public string? ProductName { get; set; }
    public string? FirmwareVersion { get; set; }
    public string? SerialNumber { get; set; }
    public bool? SerialNumberLocked { get; set; }
    public string? OsName { get; set; }
    public string? OsVersion { get; set; }
    public string? AppVersion { get; set; }
    public string? ChipId { get; set; }
    public string? ReportedProduct { get; set; }
    public uint? DecoderWidth { get; set; }
    public uint? DecoderHeight { get; set; }
    public uint? OutputWidth { get; set; }
    public uint? OutputHeight { get; set; }
    public string? PanelKind { get; set; }
    public bool? UsbAutoKeepalive { get; set; }
    public string? PowerOnMedia { get; set; }
    public string? StandbyMedia { get; set; }
    public bool AuthenticationConfirmed { get; set; }
    public string? AuthenticationValue { get; set; }
    public List<string> DrainedBeforeStartHex { get; } = new();
    public List<string> UnprocessedFramesHex { get; } = new();
    public string? StopReason { get; set; }
    public List<ExchangeRecord> Exchanges { get; } = new();
}

/// <summary>Runs the three authorised read-only bootstrap exchanges, nothing else.</summary>
public sealed partial class ProbeSession(UsbPrintTransport transport, ProbeLog log, ProbeOptions options)
{
    private const int MaxSkippedFrames = 16;
    private static readonly JsonFormatter Json = new(JsonFormatter.Settings.Default.WithFormatDefaultValues(true));
    private readonly FrameDecoder _decoder = new();
    private readonly Queue<byte[]> _pendingFrames = new();

    public ProbeReport Report { get; } = new();

    public void Run(CancellationToken cancellation)
    {
        transport.StartReceiving();
        DrainBeforeStart(cancellation);

        var info = Exchange("1/3 DeviceInformationQuery (field 100)", BootstrapRequests.DeviceInformation(),
            Response.BodyOneofCase.DeviceInformation, cancellation).DeviceInformation;
        Report.ProductName = info.ProductName;
        Report.FirmwareVersion = info.FirmwareVersion;
        Report.SerialNumber = info.SerialNumber;
        Report.SerialNumberLocked = info.SerialNumberLocked;
        Report.OsName = info.OsName;
        Report.OsVersion = info.OsVersion;
        Report.AppVersion = info.AppVersion;
        Report.ChipId = info.ChipId;

        var sys = Exchange("2/3 SystemConfigurationQuery (field 102)", BootstrapRequests.SystemConfiguration(),
            Response.BodyOneofCase.SystemConfiguration, cancellation).SystemConfiguration;
        Report.ReportedProduct = sys.HasReportedProduct ? sys.ReportedProduct : null;
        Report.PowerOnMedia = sys.HasPoweronMediaFile ? sys.PoweronMediaFile : null;
        Report.StandbyMedia = sys.HasStandbyMediaFile ? sys.StandbyMediaFile : null;
        if (sys.VideoDecoder is { } decoder)
        {
            Report.DecoderWidth = decoder.HasWidth ? decoder.Width : null;
            Report.DecoderHeight = decoder.HasHeight ? decoder.Height : null;
        }
        if (sys.VideoOutput is { } output)
        {
            Report.OutputWidth = output.HasWidth ? output.Width : null;
            Report.OutputHeight = output.HasHeight ? output.Height : null;
        }
        if (sys.BoardSummary?.DisplayPanel is { HasKind: true } panel) Report.PanelKind = panel.Kind.ToString();
        if (sys.RuntimeBehavior is { HasUsbAutoKeepalive: true } rt) Report.UsbAutoKeepalive = rt.UsbAutoKeepalive;

        var auth = Exchange("3/3 DeviceAuthenticationQuery (field 101, key=1)", BootstrapRequests.DeviceAuthentication(),
            Response.BodyOneofCase.DeviceAuthentication, cancellation).DeviceAuthentication;
        Report.AuthenticationConfirmed = true;
        Report.AuthenticationValue = auth.Auth;
    }

    /// <summary>Collects anything the device sends before we speak (stale data).</summary>
    private void DrainBeforeStart(CancellationToken cancellation)
    {
        log.Info($"Listening {options.DrainMs} ms before the first request (stale data check)...");
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < options.DrainMs)
        {
            int remaining = (int)Math.Max(1, options.DrainMs - timer.ElapsedMilliseconds);
            if (!transport.TryReceive(out byte[] chunk, remaining, cancellation)) continue;
            foreach (var payload in DecodeChunk(chunk))
            {
                Report.DrainedBeforeStartHex.Add(Convert.ToHexString(payload));
                log.Hex("IN  frame payload received BEFORE any request", payload);
                var response = Parse(payload);
                if (!IsSkippable(response))
                {
                    throw new ProbeStopException($"Unexpected frame before any request: {Json.Format(response)}");
                }
                log.Warn($"Skipped device-initiated frame before start: {Json.Format(response)}");
            }
        }
        if (_decoder.BufferedBytes > 0)
        {
            throw new ProbeStopException($"{_decoder.BufferedBytes} bytes of an incomplete frame before any request");
        }
        log.Info("No stale data pending. Starting the authorised exchanges.");
    }

    private Response Exchange(string name, Request request, Response.BodyOneofCase expected, CancellationToken cancellation)
    {
        byte[] payload = request.ToByteArray();
        byte[] frame = FrameCodec.Encode(payload);
        ulong requestTrackId = request.Header?.TrackId ?? 0;
        var record = new ExchangeRecord { Name = name, SentFrameHex = Convert.ToHexString(frame), RequestTrackId = requestTrackId };
        Report.Exchanges.Add(record);

        log.Info($"=== {name} ===");
        log.Info($"OUT request  : {Json.Format(request)}");
        log.Info($"OUT frame    : {HexDump.Spaced(frame)}");

        var timer = Stopwatch.StartNew();
        transport.Write(frame, options.WriteTimeoutMs, name);

        int skipped = 0;
        while (true)
        {
            Response response = NextFrame(record, timer, cancellation, out byte[] rawPayload);
            if (IsSkippable(response))
            {
                if (++skipped > MaxSkippedFrames)
                {
                    throw new ProbeStopException($"{name}: more than {MaxSkippedFrames} unrelated frames");
                }
                record.ReceivedFramesHex.RemoveAt(record.ReceivedFramesHex.Count - 1);
                record.SkippedFramesHex.Add(Convert.ToHexString(rawPayload));
                log.Warn($"Skipped device-initiated frame: {Json.Format(response)}");
                continue;
            }

            record.ElapsedMs = timer.ElapsedMilliseconds;
            record.ResponseTrackId = response.Header?.TrackId;
            record.ResponseBody = response.BodyCase.ToString();
            record.ResponseJson = Json.Format(response);
            record.ResponseRawFields = RawProtobufDump.Dump(rawPayload);
            log.Info($"IN  response : {record.ResponseJson}");
            log.Info($"IN  raw protobuf fields:{Environment.NewLine}{record.ResponseRawFields}");

            if (response.Error is { } error && error.Code != ProtocolError.Types.Code.Success)
            {
                throw new ProbeStopException($"{name}: device returned error {error.Code} \"{error.Why}\"");
            }
            if (response.Header is not { Version: 1, PayloadCrc32: 0 })
            {
                throw new ProbeStopException($"{name}: unexpected response header {response.Header}");
            }
            // Bootstrap queries are sent with track_id 0 (protocol); the answer must carry the same id.
            if (response.Header.TrackId != requestTrackId)
            {
                throw new ProbeStopException(
                    $"{name}: response track_id {response.Header.TrackId} does not match request track_id {requestTrackId}");
            }
            log.Info($"{name}: response track_id {response.Header.TrackId} matches request track_id {requestTrackId}");
            if (response.BodyCase != expected)
            {
                throw new ProbeStopException($"{name}: expected body {expected}, received {response.BodyCase}");
            }
            if (_decoder.BufferedBytes > 0 || _pendingFrames.Count > 0)
            {
                log.Warn($"{_decoder.BufferedBytes} buffered bytes and {_pendingFrames.Count} frames remain after the response.");
            }
            log.Info($"{name}: OK in {record.ElapsedMs} ms");
            return response;
        }
    }

    /// <summary>Logs frames received but never processed (after a stop), so none is lost.</summary>
    public void LogUnprocessedFrames()
    {
        while (_pendingFrames.Count > 0)
        {
            byte[] payload = _pendingFrames.Dequeue();
            Report.UnprocessedFramesHex.Add(Convert.ToHexString(payload));
            log.Hex("IN  frame received but not processed (session stopped)", payload);
            try { log.Info($"    decoded: {Json.Format(Response.Parser.ParseFrom(payload))}"); }
            catch (InvalidProtocolBufferException) { log.Info("    not a valid protobuf message"); }
        }
        if (_decoder.BufferedBytes > 0)
        {
            log.Warn($"{_decoder.BufferedBytes} bytes of an incomplete frame were buffered when the session stopped (raw chunks are in the log).");
        }
    }

    private Response NextFrame(ExchangeRecord record, Stopwatch timer, CancellationToken cancellation, out byte[] payload)
    {
        while (_pendingFrames.Count == 0)
        {
            long remaining = options.ResponseTimeoutMs - timer.ElapsedMilliseconds;
            if (remaining <= 0)
            {
                throw new ProbeStopException(
                    $"{record.Name}: no complete response within {options.ResponseTimeoutMs} ms " +
                    $"({_decoder.BufferedBytes} bytes of a partial frame buffered)");
            }
            if (transport.TryReceive(out byte[] chunk, (int)remaining, cancellation))
            {
                foreach (var frame in DecodeChunk(chunk)) _pendingFrames.Enqueue(frame);
            }
        }
        payload = _pendingFrames.Dequeue();
        record.ReceivedFramesHex.Add(Convert.ToHexString(FrameCodec.Encode(payload)));
        log.Hex("IN  frame payload", payload);
        return Parse(payload);
    }

    private IEnumerable<byte[]> DecodeChunk(byte[] chunk)
    {
        var frames = new List<byte[]>();
        foreach (var result in _decoder.Push(chunk))
        {
            if (result.Kind == DecodeEvent.DiscardedBytes)
            {
                log.Hex("Bytes outside any TRYX frame", result.Data);
                throw new ProbeStopException($"{result.Data.Length} bytes received outside a TRYX frame");
            }
            frames.Add(result.Data);
        }
        return frames;
    }

    private static Response Parse(byte[] payload)
    {
        try
        {
            return Response.Parser.ParseFrom(payload);
        }
        catch (InvalidProtocolBufferException ex)
        {
            throw new ProbeStopException($"Response is not a valid protobuf message: {ex.Message}");
        }
    }

    /// <summary>Device-initiated notifications and a headerless Pong are not answers.</summary>
    private static bool IsSkippable(Response response) => response.BodyCase switch
    {
        Response.BodyOneofCase.HostVolumeSet => true,
        Response.BodyOneofCase.QuickLauncherShortcutLaunch => true,
        Response.BodyOneofCase.AppException => true,
        Response.BodyOneofCase.AsynchronousEvent => true,
        Response.BodyOneofCase.Pong => response.Header is null,
        _ => false,
    };
}
