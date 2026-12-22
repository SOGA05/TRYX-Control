using Google.Protobuf;
using TryxControl.Probe.Protocol;
using TryxControl.Probe.Wire;

namespace TryxControl.Probe.Tests;

public class BootstrapRequestTests
{
    // Expected bytes computed by hand from the protobuf wire format:
    //   0A 02 08 01        header { version: 1 }
    //   A2 06 04 0A 02 4E 41   field 100 { dummy: "NA" }
    [Fact]
    public void DeviceInformationFrameMatchesHandEncodedBytes()
    {
        byte[] frame = BootstrapRequests.Frame(BootstrapRequests.DeviceInformation());
        Assert.Equal("545259580B0000000A020801A206040A024E41", Convert.ToHexString(frame));
    }

    [Fact]
    public void SystemConfigurationFrameMatchesHandEncodedBytes()
    {
        byte[] frame = BootstrapRequests.Frame(BootstrapRequests.SystemConfiguration());
        Assert.Equal("545259580B0000000A020801B206040A024E41", Convert.ToHexString(frame));
    }

    [Fact]
    public void DeviceAuthenticationFrameMatchesHandEncodedBytes()
    {
        byte[] frame = BootstrapRequests.Frame(BootstrapRequests.DeviceAuthentication());
        Assert.Equal("54525958090000000A020801AA06020801", Convert.ToHexString(frame));
    }

    // Expected bytes: 0A 00 (empty header) 52 08 { 0A 06 "hello?" } (field 10 Ping)
    [Fact]
    public void PingFrameMatchesHandEncodedBytes()
    {
        byte[] frame = BootstrapRequests.Frame(BootstrapRequests.Ping());
        Assert.Equal("545259580C0000000A0052080A0668656C6C6F3F", Convert.ToHexString(frame));
    }

    [Fact]
    public void RequestSchemaOnlyDeclaresTheAuthorisedReadOnlyQueriesAndPing()
    {
        var bodyFields = Request.Descriptor.Oneofs.Single(o => o.Name == "body").Fields
            .Select(f => f.FieldNumber).OrderBy(n => n).ToArray();
        Assert.Equal(new[] { 10, 100, 101, 102 }, bodyFields);
        Assert.Equal(new[] { 1, 10, 100, 101, 102 },
            Request.Descriptor.Fields.InFieldNumberOrder().Select(f => f.FieldNumber).ToArray());
    }
}

public class FrameDecoderTests
{
    private static byte[] Frame(params byte[] payload) => FrameCodec.Encode(payload);

    [Fact]
    public void ReassemblesAFrameSplitAcrossSeveralReads()
    {
        var decoder = new FrameDecoder();
        byte[] frame = Frame(1, 2, 3, 4, 5);
        Assert.Empty(decoder.Push(frame.AsSpan(0, 3)));   // partial magic
        Assert.Empty(decoder.Push(frame.AsSpan(3, 6)));   // header + 1 byte
        var results = decoder.Push(frame.AsSpan(9)).ToList();
        Assert.Single(results);
        Assert.Equal(DecodeEvent.Frame, results[0].Kind);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, results[0].Data);
        Assert.Equal(0, decoder.BufferedBytes);
    }

    [Fact]
    public void ReturnsSeveralFramesFromOneRead()
    {
        var decoder = new FrameDecoder();
        byte[] both = Frame(9).Concat(Frame(7, 7)).ToArray();
        var results = decoder.Push(both).ToList();
        Assert.Equal(2, results.Count);
        Assert.Equal(new byte[] { 9 }, results[0].Data);
        Assert.Equal(new byte[] { 7, 7 }, results[1].Data);
    }

    [Fact]
    public void ReportsGarbageBeforeAFrame()
    {
        var decoder = new FrameDecoder();
        byte[] data = new byte[] { 0xAA, 0xBB }.Concat(Frame(1)).ToArray();
        var results = decoder.Push(data).ToList();
        Assert.Equal(DecodeEvent.DiscardedBytes, results[0].Kind);
        Assert.Equal(new byte[] { 0xAA, 0xBB }, results[0].Data);
        Assert.Equal(DecodeEvent.Frame, results[1].Kind);
    }

    [Fact]
    public void RejectsImplausibleLength()
    {
        var decoder = new FrameDecoder();
        byte[] bad = "TRYX"u8.ToArray().Concat(new byte[] { 0xFF, 0xFF, 0xFF, 0x7F }).ToArray();
        var results = decoder.Push(bad).ToList();
        Assert.Contains(results, r => r.Kind == DecodeEvent.DiscardedBytes);
        Assert.DoesNotContain(results, r => r.Kind == DecodeEvent.Frame);
    }

    [Fact]
    public void ParsesAResponseAndKeepsUnknownFields()
    {
        var response = new Response
        {
            Header = new WireHeader { Version = 1 },
            DeviceInformation = new DeviceInformation { ProductName = "PANO", FirmwareVersion = "1.0" },
        };
        byte[] payload = response.ToByteArray().Concat(new byte[] { 0xF8, 0x07, 0x05 }).ToArray(); // field 127 = 5
        var parsed = Response.Parser.ParseFrom(payload);
        Assert.Equal("PANO", parsed.DeviceInformation.ProductName);
        Assert.Contains("#127 varint = 5", RawProtobufDump.Dump(payload));
    }
}
