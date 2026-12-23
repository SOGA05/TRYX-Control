using TryxControl.Core.Device;
using TryxControl.Core.Wire;
using TryxControl.Probe.Logging;

namespace TryxControl.Core.Tests;

public class SendMediaTests : IDisposable
{
    private const string Name = "2026-12-22_17-30-00-123.png.h264_2240x1080";
    private readonly ProbeLog _log = new(null, verboseConsole: false);
    private readonly FakePanorama _fake = new();
    private readonly TryxDevice _device;

    public SendMediaTests() => _device = TryxDevice.Attach(_fake, _log);
    public void Dispose() => _log.Dispose();

    private static byte[] Data(int size)
    {
        var data = new byte[size];
        new Random(1).NextBytes(data);
        return data;
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(TryxDevice.TransferChunkSize, 1)]
    [InlineData(TryxDevice.TransferChunkSize * 2 + 5, 3)]
    public void File_ArrivesIntact_InChunks_OnOneTrack(int size, int chunks)
    {
        var data = Data(size);
        long reported = 0;
        _device.SendMedia(Name, new MemoryStream(data), (sent, _) => reported = sent);
        Assert.Equal(data, _fake.Files[Name]);
        Assert.Equal(size, reported);
        var transfer = _fake.Received.Where(r => (int)r.BodyCase is >= 400 and <= 402).ToList();
        Assert.Equal(chunks + 2, transfer.Count);
        Assert.Single(transfer.Select(r => r.Header.TrackId).Distinct());
        Assert.Equal((uint)size, transfer[0].TransferBegin.FileSize);
        Assert.Equal("media", transfer[^1].TransferEnd.FileType.ToStringUtf8());
    }

    [Theory]
    [InlineData("start.mp4.h264_2240x1080")]
    [InlineData("../2026-12-22_17-30-00-123.png.h264_2240x1080")]
    [InlineData("firmware.img")]
    public void OtherNames_AreRefused_BeforeAnyTransfer(string name)
    {
        Assert.Throws<ArgumentException>(() => _device.SendMedia(name, new MemoryStream(Data(10))));
        Assert.DoesNotContain(_fake.Received, r => r.BodyCase == Request.BodyOneofCase.TransferBegin);
    }

    [Fact]
    public void ExistingFile_IsNeverReplaced()
    {
        _fake.Files[Name] = [1];
        Assert.Throws<TryxProtocolException>(() => _device.SendMedia(Name, new MemoryStream(Data(10))));
        Assert.Equal([1], _fake.Files[Name]);
    }

    [Fact]
    public void FullMemory_StopsBeforeTheFirstChunk()
    {
        _fake.Override = q => q.BodyCase == Request.BodyOneofCase.TransferBegin
            ? new Response { Header = q.Header.Clone(), TransferBeginStatus = new TransferStatus { Status = TransferStatus.Types.Code.SpaceNotEnough } } : null;
        var ex = Assert.Throws<TryxProtocolException>(() => _device.SendMedia(Name, new MemoryStream(Data(10))));
        Assert.Contains(Lang.T("pleine", "full"), ex.Message);
        Assert.DoesNotContain(_fake.Received, r => r.BodyCase == Request.BodyOneofCase.TransferChunk);
    }

    [Fact]
    public void RefusedChunk_StopsTheTransfer()
    {
        _fake.Override = q => q.BodyCase == Request.BodyOneofCase.TransferChunk
            ? new Response { Header = q.Header.Clone(), TransferChunkStatus = new TransferStatus { Status = TransferStatus.Types.Code.FileError } } : null;
        Assert.Throws<TryxProtocolException>(() => _device.SendMedia(Name, new MemoryStream(Data(TryxDevice.TransferChunkSize * 3))));
        Assert.Single(_fake.Received, r => r.BodyCase == Request.BodyOneofCase.TransferChunk);
        Assert.DoesNotContain(_fake.Received, r => r.BodyCase == Request.BodyOneofCase.TransferEnd);
    }

    [Fact]
    public void NewName_IsAccepted() =>
        _device.SendMedia(TryxDevice.NewMediaName(new DateTime(2026, 12, 22, 17, 5, 9, 7), "gif"), new MemoryStream(Data(10)));
}
