using System.Collections.Concurrent;
using Google.Protobuf;
using TryxControl.Core.Device;
using TryxControl.Core.Wire;
using TryxControl.Probe.Logging;
using TryxControl.Probe.Protocol;

namespace TryxControl.Core.Tests;

/// <summary>In-memory display: decodes each written frame and answers like the PANORAMA observed in stages 1-2.</summary>
internal sealed class FakePanorama : ITryxTransport
{
    private readonly BlockingCollection<byte[]> _out = new();
    private readonly FrameDecoder _decoder = new();
    public UserConfiguration Stored = new()
    {
        WorkConfig = new WorkConfiguration { SingleModeMediaFile = "user.mp4", LoopMode = WorkConfiguration.Types.LoopMode.LoopSingle },
        DisplayConfig = new DisplayConfiguration { BacklightEnable = true, BacklightBrightness = 80 },
        PoweronConfig = new PowerOnConfiguration { MediaFile = "boot.mp4" },
    };
    public List<Request> Received { get; } = new();
    public Func<Request, Response?>? Override;
    public bool IgnoreConfigWrites;
    public string? Fault { get; set; }

    public void Write(ReadOnlySpan<byte> data, int timeoutMs, string label)
    {
        foreach (var r in _decoder.Push(data))
        {
            var request = Request.Parser.ParseFrom(r.Data);
            Received.Add(request);
            var response = Override?.Invoke(request) ?? Answer(request);
            if (response is not null) _out.Add(FrameCodec.Encode(response.ToByteArray()));
        }
    }

    private Response? Answer(Request q)
    {
        var header = new WireHeader { Version = 1, TrackId = q.Header?.TrackId ?? 0 };
        var ok = new ProtocolError();
        return q.BodyCase switch
        {
            Request.BodyOneofCase.Ping => new Response { Header = new WireHeader { Version = 1 }, Error = ok, Pong = new Pong { Payload = ByteString.CopyFromUtf8("Hey!") } },
            Request.BodyOneofCase.DeviceInformationQuery => new Response { Header = header, Error = ok, DeviceInformation = new DeviceInformation { ProductName = "PANO", FirmwareVersion = "v2.0.6" } },
            Request.BodyOneofCase.SystemConfigurationQuery => new Response { Header = header, Error = ok, SystemConfiguration = new SystemConfiguration { ReportedProduct = "PANO" } },
            Request.BodyOneofCase.DeviceAuthenticationQuery => new Response { Header = header, Error = ok, DeviceAuthentication = new DeviceAuthentication { Auth = "ok" } },
            Request.BodyOneofCase.MediaCatalogQuery => new Response { Header = header, Error = ok, MediaCatalog = new MediaCatalog { MediaFileList = { new MediaEntry { FilePath = "user.mp4" }, Files.Select(f => new MediaEntry { FilePath = "/userdata/user/" + f.Key }) } } },
            Request.BodyOneofCase.UserConfigurationQuery => new Response { Header = header, Error = ok, UserConfiguration = Stored.Clone() },
            Request.BodyOneofCase.UserConfiguration => Store(q, header),
            Request.BodyOneofCase.TransferBegin => Begin(q, header),
            Request.BodyOneofCase.TransferChunk => Chunk(q, header),
            Request.BodyOneofCase.TransferEnd => End(header),
            Request.BodyOneofCase.OverlayLayout => null, // optional response, as observed by the community driver
            Request.BodyOneofCase.MetricBatch => null, // write-only
            _ => new Response { Header = header, Error = new ProtocolError { Code = ProtocolError.Types.Code.UnsupportedBody } },
        };
    }

    public Dictionary<string, byte[]> Files { get; } = new();
    private string _uploadName = "";
    private readonly MemoryStream _upload = new();

    private Response Begin(Request q, WireHeader header)
    {
        _uploadName = q.TransferBegin.FileName.ToStringUtf8();
        _upload.SetLength(0);
        return new Response { Header = header, TransferBeginStatus = new TransferStatus() };
    }

    private Response Chunk(Request q, WireHeader header)
    {
        q.TransferChunk.FileData.WriteTo(_upload);
        return new Response { Header = header, TransferChunkStatus = new TransferStatus() };
    }

    private Response End(WireHeader header)
    {
        Files[_uploadName] = _upload.ToArray();
        return new Response { Header = header, TransferEndStatus = new TransferStatus() };
    }

    private Response Store(Request q, WireHeader header)
    {
        if (!IgnoreConfigWrites) Stored = q.UserConfiguration.Clone();
        return new Response { Header = header, Error = new ProtocolError(), Acknowledgement = new Acknowledgement() };
    }

    public void Inject(Response response) => _out.Add(FrameCodec.Encode(response.ToByteArray()));

    public bool TryReceive(out byte[] chunk, int timeoutMs, CancellationToken cancellation)
    {
        if (Fault is not null) throw new TryxControl.Probe.Usb.UsbTransportException(Fault);
        return _out.TryTake(out chunk!, timeoutMs, cancellation);
    }

    public void Dispose() { }
}

public class DeviceTests : IDisposable
{
    private readonly ProbeLog _log = new(null, verboseConsole: false);
    public void Dispose() => _log.Dispose();

    private (TryxDevice, FakePanorama) Connect()
    {
        var fake = new FakePanorama();
        return (TryxDevice.Attach(fake, _log), fake);
    }

    [Fact]
    public void Bootstrap_UsesTheValidatedStage1Frames()
    {
        var (device, fake) = Connect();
        Assert.Equal("PANO", device.Information.ProductName);
        Assert.Equal("ok", device.Authentication);
        var probeFrames = new[]
        {
            "545259580B0000000A020801A206040A024E41",
            "545259580B0000000A020801B206040A024E41",
            "54525958090000000A020801AA06020801",
        };
        Assert.Equal(probeFrames, fake.Received.Take(3).Select(r => Convert.ToHexString(FrameCodec.Encode(r.ToByteArray()))));
    }

    [Fact]
    public void Ping_MatchesTheStage2Frame_AndCountsPong()
    {
        var (device, fake) = Connect();
        device.Ping();
        Assert.Equal("545259580C0000000A0052080A0668656C6C6F3F", Convert.ToHexString(FrameCodec.Encode(fake.Received[^1].ToByteArray())));
        Assert.Equal(1, device.PongsReceived);
    }

    [Fact]
    public void TrackedQueries_UseDistinctNonZeroTrackIds()
    {
        var (device, fake) = Connect();
        device.QueryMediaCatalog();
        device.QueryUserConfiguration();
        var ids = fake.Received.Skip(3).Select(r => r.Header.TrackId).ToList();
        Assert.All(ids, id => Assert.NotEqual(0UL, id));
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public void SetBrightness_ReadModifyWrite_PreservesEverythingElse()
    {
        var (device, fake) = Connect();
        var before = fake.Stored.Clone();
        device.SetBrightness(40);
        Assert.Equal(40u, fake.Stored.DisplayConfig.BacklightBrightness);
        before.DisplayConfig.BacklightBrightness = 40;
        Assert.Equal(before, fake.Stored);
        var bodies = fake.Received.Skip(3).Select(r => r.BodyCase).ToArray();
        Assert.Equal(new[]
        {
            Request.BodyOneofCase.UserConfigurationQuery, Request.BodyOneofCase.UserConfiguration,
            Request.BodyOneofCase.OverlayLayout, Request.BodyOneofCase.UserConfigurationQuery,
        }, bodies);
    }

    [Fact]
    public void Write_IsSkipped_WhenNothingChanges()
    {
        var (device, fake) = Connect();
        device.SetBrightness(80);
        Assert.DoesNotContain(fake.Received, r => r.BodyCase == Request.BodyOneofCase.UserConfiguration);
    }

    [Fact]
    public void ReadbackMismatch_Throws()
    {
        var (device, fake) = Connect();
        fake.IgnoreConfigWrites = true;
        var ex = Assert.Throws<TryxProtocolException>(() => device.SetBrightness(10));
        Assert.Contains("readback", ex.Message);
    }

    [Fact]
    public void ErrorCode_Throws()
    {
        var (device, fake) = Connect();
        fake.Override = q => q.BodyCase == Request.BodyOneofCase.UserConfiguration
            ? new Response { Header = new WireHeader { Version = 1, TrackId = q.Header.TrackId }, Error = new ProtocolError { Code = ProtocolError.Types.Code.Failure, Why = "no" } }
            : null;
        Assert.Throws<TryxProtocolException>(() => device.SetBrightness(10));
    }

    [Fact]
    public void InvalidValues_AreRefusedBeforeAnyWrite()
    {
        var (device, fake) = Connect();
        Assert.Throws<ArgumentOutOfRangeException>(() => device.SetBrightness(101));
        Assert.Throws<ArgumentException>(() => device.PlayMedia("..\\x", WorkConfiguration.Types.LoopMode.LoopSingle));
        Assert.Throws<TryxProtocolException>(() => device.ApplyUserConfiguration(c => c.WorkConfig.SingleModeMediaFile = "", _ => null));
        Assert.DoesNotContain(fake.Received, r => r.BodyCase == Request.BodyOneofCase.UserConfiguration);
    }

    [Fact]
    public void PlayMedia_AndRestore_RoundTrip()
    {
        var (device, fake) = Connect();
        var backup = device.QueryUserConfiguration();
        device.PlayMedia("other.mp4", WorkConfiguration.Types.LoopMode.LoopAll);
        Assert.Equal("other.mp4", fake.Stored.WorkConfig.SingleModeMediaFile);
        device.Restore(backup);
        Assert.Equal(backup, fake.Stored);
    }

    [Fact]
    public void Notification_DuringTransaction_IsSkippedAndReported()
    {
        var (device, fake) = Connect();
        var seen = new ManualResetEventSlim();
        device.Notification += _ => seen.Set();
        fake.Override = q =>
        {
            if (q.BodyCase == Request.BodyOneofCase.MediaCatalogQuery)
                fake.Inject(new Response { Header = new WireHeader { Version = 1 }, AsynchronousEvent = new AsynchronousEvent { PlayFinished = true } });
            return null;
        };
        Assert.Single(device.QueryMediaCatalog().MediaFileList);
        Assert.True(seen.Wait(1000));
    }

    [Fact]
    public void UnexpectedBody_ForOurTrack_Throws()
    {
        var (device, fake) = Connect();
        fake.Override = q => q.BodyCase == Request.BodyOneofCase.MediaCatalogQuery
            ? new Response { Header = new WireHeader { Version = 1, TrackId = q.Header.TrackId }, Error = new ProtocolError(), Acknowledgement = new Acknowledgement() }
            : null;
        Assert.Throws<TryxProtocolException>(() => device.QueryMediaCatalog());
    }

    [Fact]
    public void Session_ConnectsPings_AndReconnectsAfterFault()
    {
        int connections = 0;
        FakePanorama? current = null;
        using var session = new TryxSession(_log, () => { connections++; current = new FakePanorama(); return TryxDevice.Attach(current, _log); }, () => Array.Empty<string>());
        session.Start();
        Assert.True(SpinWait.SpinUntil(() => session.State == SessionState.Connected, 3000));
        Assert.True(SpinWait.SpinUntil(() => current!.Received.Any(r => r.BodyCase == Request.BodyOneofCase.Ping), 3000));
        Assert.Equal(80u, session.RunAsync(d => d.QueryUserConfiguration()).Result.DisplayConfig.BacklightBrightness);
        current!.Fault = "unplugged";
        Assert.True(SpinWait.SpinUntil(() => connections == 2 && session.State == SessionState.Connected, 12000));
    }

    [Fact]
    public void Session_StaysBlocked_WhileKanaliRuns()
    {
        int connections = 0;
        using var session = new TryxSession(_log, () => { connections++; return TryxDevice.Attach(new FakePanorama(), _log); }, () => new[] { "KANALI" });
        session.Start();
        Assert.True(SpinWait.SpinUntil(() => session.State == SessionState.Blocked, 3000));
        Thread.Sleep(300);
        Assert.Equal(0, connections);
    }
}

public class UnstableDisplayTests
{
    [Fact]
    public void RebootLoop_SlowsReconnectionDown()
    {
        using var log = new ProbeLog(null, verboseConsole: false);
        int connections = 0;
        using var session = new TryxSession(log, () =>
        {
            connections++;
            var fake = new FakePanorama();
            var device = TryxDevice.Attach(fake, log);
            fake.Fault = "reboot";
            return device;
        }, () => Array.Empty<string>(), TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(60));
        session.Start();
        Assert.True(SpinWait.SpinUntil(() => session.IsUnstable, 5000));
        Thread.Sleep(500);
        Assert.Equal(TryxSession.ShortSessionsBeforeSlowdown, connections);
        Assert.Contains(Lang.T("boucle", "restarting"), session.StatusText);
    }
}

public class MediaNameTests
{
    [Fact]
    public void CatalogPath_BecomesBareFileName_AsTheDeviceStoresIt()
    {
        // Observed on the real display (2026-12-17): catalog has full paths, work_config stores the bare name.
        var e = new MediaEntry { FilePath = "/userdata/user/2026-12-04_17-22-10-304.gif.h264_2240x1080", FileExt = ".h264_2240x1080" };
        Assert.Equal("2026-12-04_17-22-10-304.gif.h264_2240x1080", TryxDevice.MediaName(e));
        Assert.Equal("default_01.mp4.h264_2240x1080", TryxDevice.MediaName(new MediaEntry { FilePath = "/userdata/default/default_01.mp4", FileExt = ".h264_2240x1080" }));
        Assert.False(TryxDevice.IsSafeMediaName("/userdata/user/x.h264"));
    }
}
