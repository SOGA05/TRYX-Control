using System.Diagnostics;
using TryxControl.Probe.Logging;
using TryxControl.Probe.Wire;

namespace TryxControl.Probe.Protocol;

public sealed record KeepaliveOptions(TimeSpan Duration, TimeSpan Interval, TimeSpan PresenceCheckInterval);

public sealed class KeepaliveReport
{
    public double PlannedDurationSeconds { get; set; }
    public double ActualDurationSeconds { get; set; }
    public int IntervalMs { get; set; }
    public string PingFrameHex { get; set; } = "";
    public int PingsSent { get; set; }
    public int PongsReceived { get; set; }
    public int PongsWithHeader { get; set; }
    public int PongsWithoutHeader { get; set; }
    public int PongPayloadMismatches { get; set; }
    public double? PongLatencyMinMs { get; set; }
    public double? PongLatencyAvgMs { get; set; }
    public double? PongLatencyMaxMs { get; set; }
    public int UnsolicitedNotifications { get; set; }
    public int PresenceChecks { get; set; }
    public long InCompletions { get; set; }
    public long ZeroLengthIn { get; set; }
    public List<string> DistinctPongFramesHex { get; } = new();
    public List<string> UnsolicitedFramesHex { get; } = new();
    public bool Completed { get; set; }
}

/// <summary>
/// Stage 2: after the three read-only bootstrap queries, send only the Ping keepalive
/// every <see cref="KeepaliveOptions.Interval"/> for <see cref="KeepaliveOptions.Duration"/>,
/// with the bulk IN permanently pending.
///
/// As in the community driver, a Pong answer is optional. The session stops on:
/// a USB fault, the device leaving the bus, a protocol error code, any response that is
/// neither a Pong nor a known device notification, or bytes outside a TRYX frame.
/// </summary>
public sealed partial class ProbeSession
{
    private static readonly ByteStringComparer PayloadComparer = new();

    public KeepaliveReport Keepalive { get; } = new();

    public void RunKeepalive(KeepaliveOptions keepalive, Func<int> presentDeviceCount, CancellationToken cancellation)
    {
        byte[] pingFrame = BootstrapRequests.Frame(BootstrapRequests.Ping());
        var expectedPayload = BootstrapRequests.Ping().Ping.Payload;
        Keepalive.PlannedDurationSeconds = keepalive.Duration.TotalSeconds;
        Keepalive.IntervalMs = (int)keepalive.Interval.TotalMilliseconds;
        Keepalive.PingFrameHex = Convert.ToHexString(pingFrame);

        log.Info($"=== Stage 2 keepalive: Ping every {keepalive.Interval.TotalSeconds:0.#} s for {keepalive.Duration.TotalMinutes:0.#} min ===");
        log.Info($"Ping request : {Json.Format(BootstrapRequests.Ping())}");
        log.Info($"Ping frame   : {HexDump.Spaced(pingFrame)}");

        var latencies = new List<double>();
        var clock = Stopwatch.StartNew();
        TimeSpan nextPing = TimeSpan.Zero;
        TimeSpan nextPresence = keepalive.PresenceCheckInterval;
        TimeSpan nextProgress = TimeSpan.FromMinutes(1);
        TimeSpan lastPingAt = TimeSpan.Zero;

        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                TimeSpan now = clock.Elapsed;
                bool finished = now >= keepalive.Duration;

                if (!finished && now >= nextPing)
                {
                    Keepalive.PingsSent++;
                    lastPingAt = clock.Elapsed;
                    transport.Write(pingFrame, options.WriteTimeoutMs, $"Ping #{Keepalive.PingsSent}");
                    nextPing += keepalive.Interval;
                }

                if (now >= nextPresence || finished)
                {
                    Keepalive.PresenceChecks++;
                    int count = presentDeviceCount();
                    if (count != 1)
                    {
                        throw new ProbeStopException($"Device left the USB bus during keepalive ({count} interfaces) after {clock.Elapsed.TotalSeconds:0} s");
                    }
                    nextPresence += keepalive.PresenceCheckInterval;
                }

                if (now >= nextProgress)
                {
                    log.Info($"Keepalive progress {clock.Elapsed:mm\\:ss}: pings={Keepalive.PingsSent} pongs={Keepalive.PongsReceived} " +
                             $"notifications={Keepalive.UnsolicitedNotifications} in_completions={transport.ReadCompletions} zero_length_in={transport.ZeroLengthReads}");
                    nextProgress += TimeSpan.FromMinutes(1);
                }

                if (finished)
                {
                    // Give the last optional Pong the same 250 ms window the community driver uses.
                    DrainKeepaliveFrames(250, lastPingAt, clock, expectedPayload, latencies, cancellation);
                    break;
                }

                TimeSpan untilNext = Min(nextPing, nextPresence, keepalive.Duration) - clock.Elapsed;
                int waitMs = (int)Math.Clamp(untilNext.TotalMilliseconds, 1, 250);
                DrainKeepaliveFrames(waitMs, lastPingAt, clock, expectedPayload, latencies, cancellation);
            }
            Keepalive.Completed = true;
        }
        finally
        {
            Keepalive.ActualDurationSeconds = Math.Round(clock.Elapsed.TotalSeconds, 1);
            Keepalive.InCompletions = transport.ReadCompletions;
            Keepalive.ZeroLengthIn = transport.ZeroLengthReads;
            if (latencies.Count > 0)
            {
                Keepalive.PongLatencyMinMs = Math.Round(latencies.Min(), 1);
                Keepalive.PongLatencyAvgMs = Math.Round(latencies.Average(), 1);
                Keepalive.PongLatencyMaxMs = Math.Round(latencies.Max(), 1);
            }
        }
        log.Info($"Keepalive finished: {Keepalive.PingsSent} pings, {Keepalive.PongsReceived} pongs, " +
                 $"{Keepalive.UnsolicitedNotifications} device notifications, {Keepalive.PresenceChecks} presence checks.");
    }

    private void DrainKeepaliveFrames(int waitMs, TimeSpan lastPingAt, Stopwatch clock, Google.Protobuf.ByteString expectedPayload,
        List<double> latencies, CancellationToken cancellation)
    {
        if (_pendingFrames.Count == 0 && transport.TryReceive(out byte[] chunk, waitMs, cancellation))
        {
            foreach (var frame in DecodeChunk(chunk)) _pendingFrames.Enqueue(frame);
        }

        while (_pendingFrames.Count > 0)
        {
            byte[] payload = _pendingFrames.Dequeue();
            log.Hex("IN  frame payload (keepalive)", payload);
            Response response = Parse(payload);
            string json = Json.Format(response);

            if (response.Error is { } error && error.Code != ProtocolError.Types.Code.Success)
            {
                throw new ProbeStopException($"Device returned error {error.Code} \"{error.Why}\" during keepalive: {json}");
            }

            switch (response.BodyCase)
            {
                case Response.BodyOneofCase.Pong:
                    Keepalive.PongsReceived++;
                    if (response.Header is null) Keepalive.PongsWithoutHeader++; else Keepalive.PongsWithHeader++;
                    double latency = (clock.Elapsed - lastPingAt).TotalMilliseconds;
                    latencies.Add(latency);
                    string hex = Convert.ToHexString(payload);
                    if (!Keepalive.DistinctPongFramesHex.Contains(hex) && Keepalive.DistinctPongFramesHex.Count < 20)
                    {
                        Keepalive.DistinctPongFramesHex.Add(hex);
                        log.Info($"Pong (new form): {json}");
                    }
                    if (!PayloadComparer.Equals(response.Pong.Payload, expectedPayload))
                    {
                        // Observed on firmware v2.0.6: the display answers "Hey!" rather than echoing "hello?".
                        // Counted, logged once; not an error.
                        if (Keepalive.PongPayloadMismatches++ == 0)
                            log.Info($"Pong payload is not an echo of the Ping payload (logged once): {json}");
                    }
                    log.Detail($"Pong #{Keepalive.PongsReceived} after {latency:0.0} ms");
                    break;

                case Response.BodyOneofCase.HostVolumeSet:
                case Response.BodyOneofCase.QuickLauncherShortcutLaunch:
                case Response.BodyOneofCase.AppException:
                case Response.BodyOneofCase.AsynchronousEvent:
                    Keepalive.UnsolicitedNotifications++;
                    if (Keepalive.UnsolicitedFramesHex.Count < 50) Keepalive.UnsolicitedFramesHex.Add(Convert.ToHexString(payload));
                    log.Warn($"Device notification during keepalive (logged, not answered): {json}");
                    break;

                default:
                    Report.UnprocessedFramesHex.Add(Convert.ToHexString(payload));
                    throw new ProbeStopException($"Unexpected response during keepalive (body {response.BodyCase}): {json}");
            }
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b, TimeSpan c) => a < b ? (a < c ? a : c) : (b < c ? b : c);

    private sealed class ByteStringComparer : IEqualityComparer<Google.Protobuf.ByteString>
    {
        public bool Equals(Google.Protobuf.ByteString? x, Google.Protobuf.ByteString? y) =>
            x is not null && y is not null && x.Span.SequenceEqual(y.Span);

        public int GetHashCode(Google.Protobuf.ByteString obj) => obj.GetHashCode();
    }
}
