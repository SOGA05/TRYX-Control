using System.Diagnostics;
using System.IO.Pipes;
using Google.Protobuf;
using TryxControl.Probe.Logging;
using TryxControl.Probe.Protocol;
using TryxControl.Probe.Usb;
using TryxControl.Probe.Wire;

namespace TryxControl.Probe.Tests;

/// <summary>
/// A fake TRYX display behind a Windows named pipe opened in overlapped mode.
/// UsbPrintTransport opens it with exactly the same CreateFile / ReadFile / WriteFile
/// calls it uses on the usbprint device. No USB device is involved.
/// </summary>
internal sealed class FakeDisplay : IAsyncDisposable
{
    public string Path { get; }
    private readonly NamedPipeServerStream _server;
    private readonly Task _script;
    public List<string> Problems { get; } = new();
    public int RequestsReceived;

    /// <summary>One scripted exchange: expect these bytes, then answer with these chunks.</summary>
    public sealed record Step(byte[] ExpectedRequest, IReadOnlyList<byte[]> ReplyChunks, int DelayBetweenChunksMs = 30);

    /// <summary>Called for each Ping after the scripted steps; returns the bytes to answer (or null).</summary>
    public Func<int, byte[]?>? OnPing { get; init; }
    public int PingsReceived;
    public static readonly byte[] PingFrame = BootstrapRequests.Frame(BootstrapRequests.Ping());

    public FakeDisplay(IReadOnlyList<Step> steps, byte[]? sendBeforeRequests = null, bool disconnectAfterFirstRequest = false)
    {
        string name = "tryx-probe-test-" + Guid.NewGuid().ToString("N");
        Path = @"\\.\pipe\" + name;
        _server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        _script = Task.Run(() => RunAsync(steps, sendBeforeRequests, disconnectAfterFirstRequest));
    }

    private async Task RunAsync(IReadOnlyList<Step> steps, byte[]? early, bool disconnect)
    {
        try
        {
            await _server.WaitForConnectionAsync();
            if (early is not null)
            {
                await _server.WriteAsync(early);
                await _server.FlushAsync();
            }
            foreach (var step in steps)
            {
                var request = new byte[step.ExpectedRequest.Length];
                int read = 0;
                while (read < request.Length)
                {
                    int n = await _server.ReadAsync(request.AsMemory(read));
                    if (n == 0) return; // client closed
                    read += n;
                }
                Interlocked.Increment(ref RequestsReceived);
                if (!request.AsSpan().SequenceEqual(step.ExpectedRequest))
                {
                    Problems.Add($"unexpected request {Convert.ToHexString(request)}");
                }
                if (disconnect)
                {
                    _server.Disconnect();
                    return;
                }
                foreach (var chunk in step.ReplyChunks)
                {
                    await _server.WriteAsync(chunk);
                    await _server.FlushAsync();
                    await Task.Delay(step.DelayBetweenChunksMs);
                }
            }
            if (OnPing is not null)
            {
                while (true)
                {
                    var ping = new byte[PingFrame.Length];
                    int got = 0;
                    while (got < ping.Length)
                    {
                        int n = await _server.ReadAsync(ping.AsMemory(got));
                        if (n == 0) return;
                        got += n;
                    }
                    int index = Interlocked.Increment(ref PingsReceived);
                    if (!ping.AsSpan().SequenceEqual(PingFrame)) Problems.Add($"unexpected keepalive {Convert.ToHexString(ping)}");
                    byte[]? reply = OnPing(index);
                    if (reply is null) continue;
                    if (reply.Length == 0) { _server.Disconnect(); return; }
                    await _server.WriteAsync(reply);
                    await _server.FlushAsync();
                }
            }
            // Stay connected and silent, like an idle display.
            var sink = new byte[64];
            while (await _server.ReadAsync(sink) > 0)
            {
                Interlocked.Increment(ref RequestsReceived);
                Problems.Add("received data after the scripted exchanges");
            }
        }
        catch (IOException)
        {
            // Client closed the pipe.
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _server.Dispose();
        await Task.WhenAny(_script, Task.Delay(2000));
    }

    // ---- response builders -------------------------------------------------

    public static byte[] Frame(Response response) => FrameCodec.Encode(response.ToByteArray());

    public static Response DeviceInfo(ulong trackId = 0) => new()
    {
        Header = new WireHeader { Version = 1, TrackId = trackId },
        DeviceInformation = new DeviceInformation
        {
            ProductName = "PANO", FirmwareVersion = "9.9.9-test", SerialNumber = "SN-TEST", OsName = "Linux",
        },
    };

    public static Response SysConfig() => new()
    {
        Header = new WireHeader { Version = 1 },
        SystemConfiguration = new SystemConfiguration
        {
            ReportedProduct = "PANO",
            VideoDecoder = new FrameSize { Width = 2240, Height = 1080 },
        },
    };

    public static Response Auth() => new()
    {
        Header = new WireHeader { Version = 1 },
        DeviceAuthentication = new DeviceAuthentication { Auth = "ok" },
    };

    /// <summary>Splits a frame into pieces so the header itself arrives in two reads.</summary>
    public static IReadOnlyList<byte[]> Split(byte[] frame) =>
        [frame[..3], frame[3..10], frame[10..]];
}

public class TransportTests : IDisposable
{
    private readonly string _logPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"tryx-probe-test-{Guid.NewGuid():N}.log");
    private readonly ProbeLog _log;

    public TransportTests() => _log = new ProbeLog(_logPath, verboseConsole: false);

    public void Dispose()
    {
        _log.Dispose();
        File.Delete(_logPath);
    }

    private string LogText()
    {
        using var stream = new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return new StreamReader(stream).ReadToEnd();
    }

    private static readonly byte[] DevInfoRequest = BootstrapRequests.Frame(BootstrapRequests.DeviceInformation());
    private static readonly byte[] SysConfigRequest = BootstrapRequests.Frame(BootstrapRequests.SystemConfiguration());
    private static readonly byte[] AuthRequest = BootstrapRequests.Frame(BootstrapRequests.DeviceAuthentication());

    private static FakeDisplay.Step Step(byte[] request, Response reply) =>
        new(request, FakeDisplay.Split(FakeDisplay.Frame(reply)));

    private static ProbeOptions Options(int responseTimeoutMs = 2000) => new(responseTimeoutMs, 2000, 200);

    [Fact]
    public async Task FullBootstrapWithPartialReads_Succeeds_AndMatchesTrackIds()
    {
        await using var display = new FakeDisplay([
            Step(DevInfoRequest, FakeDisplay.DeviceInfo()),
            Step(SysConfigRequest, FakeDisplay.SysConfig()),
            Step(AuthRequest, FakeDisplay.Auth()),
        ]);
        ProbeSession session;
        using (var transport = UsbPrintTransport.Open(display.Path, _log))
        {
            session = new ProbeSession(transport, _log, Options());
            session.Run(CancellationToken.None);
            Assert.True(transport.ReaderStarted);
            Assert.True(transport.ReadArmed);
            Assert.True(transport.ReadCompletions >= 9, $"expected partial reads, got {transport.ReadCompletions} completions");
        }

        var r = session.Report;
        Assert.Equal("PANO", r.ProductName);
        Assert.Equal("9.9.9-test", r.FirmwareVersion);
        Assert.Equal("SN-TEST", r.SerialNumber);
        Assert.Equal(2240u, r.DecoderWidth);
        Assert.Equal(1080u, r.DecoderHeight);
        Assert.True(r.AuthenticationConfirmed);
        Assert.All(r.Exchanges, e => Assert.Equal(e.RequestTrackId, e.ResponseTrackId));
        Assert.Equal(new[] { "DeviceInformation", "SystemConfiguration", "DeviceAuthentication" },
            r.Exchanges.Select(e => e.ResponseBody).ToArray());
        Assert.Empty(display.Problems);
        Assert.Contains("Bulk IN armed: a ReadFile is pending before any request is sent.", LogText());
    }

    [Fact]
    public async Task WriteIsRefusedWhileTheReaderIsNotArmed()
    {
        await using var display = new FakeDisplay([Step(DevInfoRequest, FakeDisplay.DeviceInfo())]);
        using var transport = UsbPrintTransport.Open(display.Path, _log);
        var ex = Assert.Throws<UsbTransportException>(() => transport.Write(DevInfoRequest, 1000, "test"));
        Assert.Contains("not armed", ex.Message);
        await Task.Delay(200);
        Assert.Equal(0, display.RequestsReceived);
    }

    [Fact]
    public async Task DisposeWithoutStartingTheReader_DoesNotThrow()
    {
        // Regression: on 2026-12-16 Dispose() threw "Thread has not been started" and crashed Probe.
        await using var display = new FakeDisplay([]);
        var transport = UsbPrintTransport.Open(display.Path, _log);
        Assert.False(transport.ReaderStarted);
        transport.Dispose();
        transport.Dispose(); // idempotent
        Assert.Contains("Bulk IN reader was never started.", LogText());
    }

    [Fact]
    public async Task ResponseTimeout_StopsCleanly_AndCloseIsFast()
    {
        await using var display = new FakeDisplay([new FakeDisplay.Step(DevInfoRequest, [])]); // never answers
        var transport = UsbPrintTransport.Open(display.Path, _log);
        var session = new ProbeSession(transport, _log, Options(responseTimeoutMs: 400));

        var timer = Stopwatch.StartNew();
        var ex = Assert.Throws<ProbeStopException>(() => session.Run(CancellationToken.None));
        Assert.Contains("no complete response within 400 ms", ex.Message);

        var closing = Stopwatch.StartNew();
        transport.Dispose(); // must not throw
        Assert.True(closing.Elapsed < TimeSpan.FromSeconds(3), $"close took {closing.ElapsedMilliseconds} ms");
        Assert.Equal(1, display.RequestsReceived);
        Assert.Contains("Device handle closed.", LogText());
    }

    [Fact]
    public async Task CtrlC_CancelsTheWait_AndClosesCleanly()
    {
        await using var display = new FakeDisplay([new FakeDisplay.Step(DevInfoRequest, [])]);
        var transport = UsbPrintTransport.Open(display.Path, _log);
        var session = new ProbeSession(transport, _log, Options(responseTimeoutMs: 10_000));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        var timer = Stopwatch.StartNew();
        Assert.ThrowsAny<OperationCanceledException>(() => session.Run(cts.Token));
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(3));
        transport.Dispose();
        Assert.Contains("Device handle closed.", LogText());
    }

    [Fact]
    public async Task DeviceDisappearing_IsAUsbFault_AndStopsTheProbe()
    {
        await using var display = new FakeDisplay([Step(DevInfoRequest, FakeDisplay.DeviceInfo())], disconnectAfterFirstRequest: true);
        var transport = UsbPrintTransport.Open(display.Path, _log);
        var session = new ProbeSession(transport, _log, Options());

        Assert.Throws<UsbTransportException>(() => session.Run(CancellationToken.None));
        Assert.NotNull(transport.Fault);
        transport.Dispose();
        Assert.Contains("USB FAULT", LogText());
    }

    [Fact]
    public async Task TrackIdMismatch_Stops_AndTheFrameIsLogged()
    {
        var wrong = FakeDisplay.DeviceInfo(trackId: 7);
        await using var display = new FakeDisplay([Step(DevInfoRequest, wrong)]);
        var transport = UsbPrintTransport.Open(display.Path, _log);
        var session = new ProbeSession(transport, _log, Options());

        var ex = Assert.Throws<ProbeStopException>(() => session.Run(CancellationToken.None));
        Assert.Contains("track_id 7 does not match request track_id 0", ex.Message);
        transport.Dispose();
        string hex = HexDumpLine(FakeDisplay.Frame(wrong)[8..]);
        Assert.Contains(hex, LogText());
    }

    [Fact]
    public async Task UnexpectedBody_Stops_IsNotSkipped_AndIsLogged()
    {
        var unexpected = new Response { Header = new WireHeader { Version = 1 }, Pong = new Pong() };
        await using var display = new FakeDisplay([Step(DevInfoRequest, unexpected)]);
        var transport = UsbPrintTransport.Open(display.Path, _log);
        var session = new ProbeSession(transport, _log, Options());

        var ex = Assert.Throws<ProbeStopException>(() => session.Run(CancellationToken.None));
        Assert.Contains("expected body DeviceInformation, received Pong", ex.Message);
        transport.Dispose();
        Assert.Single(session.Report.Exchanges[0].ReceivedFramesHex);
    }

    [Fact]
    public async Task FrameBeforeAnyRequest_Stops_WithoutSendingAnything_AndIsLogged()
    {
        byte[] stale = FakeDisplay.Frame(FakeDisplay.DeviceInfo());
        await using var display = new FakeDisplay([Step(DevInfoRequest, FakeDisplay.DeviceInfo())], sendBeforeRequests: stale);
        var transport = UsbPrintTransport.Open(display.Path, _log);
        var session = new ProbeSession(transport, _log, Options());

        var ex = Assert.Throws<ProbeStopException>(() => session.Run(CancellationToken.None));
        Assert.Contains("before any request", ex.Message);
        transport.Dispose();
        await Task.Delay(200);
        Assert.Equal(0, display.RequestsReceived);
        Assert.Single(session.Report.DrainedBeforeStartHex);
        Assert.Contains("received BEFORE any request", LogText());
    }

    /// <summary>First line of the log hex dump for this payload (16 bytes max).</summary>
    private static string HexDumpLine(byte[] payload) =>
        HexDump.Format(payload, "        ").Split(Environment.NewLine)[0];
}

public class KeepaliveTests : IDisposable
{
    private readonly string _logPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"tryx-keepalive-test-{Guid.NewGuid():N}.log");
    private readonly ProbeLog _log;

    public KeepaliveTests() => _log = new ProbeLog(_logPath, verboseConsole: false);

    public void Dispose()
    {
        _log.Dispose();
        File.Delete(_logPath);
    }

    private static readonly FakeDisplay.Step[] Bootstrap =
    [
        new(BootstrapRequests.Frame(BootstrapRequests.DeviceInformation()), [FakeDisplay.Frame(FakeDisplay.DeviceInfo())]),
        new(BootstrapRequests.Frame(BootstrapRequests.SystemConfiguration()), [FakeDisplay.Frame(FakeDisplay.SysConfig())]),
        new(BootstrapRequests.Frame(BootstrapRequests.DeviceAuthentication()), [FakeDisplay.Frame(FakeDisplay.Auth())]),
    ];

    private static readonly KeepaliveOptions Short =
        new(TimeSpan.FromMilliseconds(1500), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(300));

    private static byte[] Pong(bool header = false, ProtocolError? error = null) => FakeDisplay.Frame(new Response
    {
        Header = header ? new WireHeader { Version = 1 } : null,
        Error = error,
        Pong = new Pong { Payload = ByteString.CopyFromUtf8("hello?") },
    });

    private (ProbeSession session, UsbPrintTransport transport) Start(FakeDisplay display)
    {
        var transport = UsbPrintTransport.Open(display.Path, _log);
        var session = new ProbeSession(transport, _log, new ProbeOptions(2000, 2000, 100));
        session.Run(CancellationToken.None);
        return (session, transport);
    }

    [Fact]
    public async Task PingsEveryIntervalWithPongs_Completes()
    {
        await using var display = new FakeDisplay(Bootstrap) { OnPing = _ => Pong() };
        var (session, transport) = Start(display);
        using (transport)
        {
            session.RunKeepalive(Short, () => 1, CancellationToken.None);
        }
        var k = session.Keepalive;
        Assert.True(k.Completed);
        Assert.InRange(k.PingsSent, 7, 9);
        Assert.Equal(k.PingsSent, k.PongsReceived);
        Assert.Equal(k.PingsSent, k.PongsWithoutHeader);
        Assert.Equal(0, k.PongPayloadMismatches);
        Assert.True(k.PresenceChecks >= 4);
        Assert.Empty(display.Problems);
        Assert.Equal(k.PingsSent, display.PingsReceived);
    }

    [Fact]
    public async Task PongIsOptional_SilenceStillCompletes()
    {
        await using var display = new FakeDisplay(Bootstrap) { OnPing = _ => null };
        var (session, transport) = Start(display);
        using (transport)
        {
            session.RunKeepalive(Short, () => 1, CancellationToken.None);
        }
        Assert.True(session.Keepalive.Completed);
        Assert.Equal(0, session.Keepalive.PongsReceived);
        Assert.True(session.Keepalive.PingsSent >= 7);
    }

    [Fact]
    public async Task DeviceNotification_IsLoggedAndCounted_NotFatal()
    {
        byte[] notification = FakeDisplay.Frame(new Response
        {
            Header = new WireHeader { Version = 1 },
            AsynchronousEvent = new AsynchronousEvent { PlayFinished = true },
        });
        await using var display = new FakeDisplay(Bootstrap) { OnPing = i => i == 2 ? notification : Pong(header: true) };
        var (session, transport) = Start(display);
        using (transport)
        {
            session.RunKeepalive(Short, () => 1, CancellationToken.None);
        }
        Assert.True(session.Keepalive.Completed);
        Assert.Equal(1, session.Keepalive.UnsolicitedNotifications);
        Assert.Single(session.Keepalive.UnsolicitedFramesHex);
    }

    [Fact]
    public async Task UnexpectedResponse_StopsTheKeepalive()
    {
        await using var display = new FakeDisplay(Bootstrap)
        {
            OnPing = i => i == 3 ? FakeDisplay.Frame(FakeDisplay.DeviceInfo()) : Pong(),
        };
        var (session, transport) = Start(display);
        using (transport)
        {
            var ex = Assert.Throws<ProbeStopException>(() => session.RunKeepalive(Short, () => 1, CancellationToken.None));
            Assert.Contains("Unexpected response during keepalive", ex.Message);
        }
        Assert.False(session.Keepalive.Completed);
        Assert.Single(session.Report.UnprocessedFramesHex);
    }

    [Fact]
    public async Task ErrorCode_StopsTheKeepalive()
    {
        var failure = new ProtocolError { Code = ProtocolError.Types.Code.Failure, Why = "nope" };
        await using var display = new FakeDisplay(Bootstrap) { OnPing = i => i == 2 ? Pong(error: failure) : Pong() };
        var (session, transport) = Start(display);
        using (transport)
        {
            var ex = Assert.Throws<ProbeStopException>(() => session.RunKeepalive(Short, () => 1, CancellationToken.None));
            Assert.Contains("Failure", ex.Message);
        }
    }

    [Fact]
    public async Task DeviceLeavingTheBus_StopsImmediately()
    {
        await using var display = new FakeDisplay(Bootstrap) { OnPing = _ => Pong() };
        var (session, transport) = Start(display);
        int checks = 0;
        using (transport)
        {
            var ex = Assert.Throws<ProbeStopException>(() =>
                session.RunKeepalive(Short, () => ++checks >= 2 ? 0 : 1, CancellationToken.None));
            Assert.Contains("left the USB bus", ex.Message);
        }
    }

    [Fact]
    public async Task UsbDisconnect_IsAFault()
    {
        await using var display = new FakeDisplay(Bootstrap) { OnPing = i => i == 2 ? Array.Empty<byte>() : Pong() };
        var (session, transport) = Start(display);
        using (transport)
        {
            Assert.Throws<UsbTransportException>(() => session.RunKeepalive(Short, () => 1, CancellationToken.None));
            Assert.NotNull(transport.Fault);
        }
    }

    [Fact]
    public async Task CtrlC_StopsTheKeepaliveCleanly()
    {
        await using var display = new FakeDisplay(Bootstrap) { OnPing = _ => Pong() };
        var (session, transport) = Start(display);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var long_ = new KeepaliveOptions(TimeSpan.FromMinutes(5), TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1));
        var timer = Stopwatch.StartNew();
        using (transport)
        {
            Assert.ThrowsAny<OperationCanceledException>(() => session.RunKeepalive(long_, () => 1, cts.Token));
        }
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(4));
        Assert.False(session.Keepalive.Completed);
    }
}
