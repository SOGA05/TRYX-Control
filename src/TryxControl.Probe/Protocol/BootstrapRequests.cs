using Google.Protobuf;
using TryxControl.Probe.Wire;

namespace TryxControl.Probe.Protocol;

/// <summary>
/// The only three requests the stage-1 Probe may send. They mirror the
/// community driver's session bootstrap exactly: header version 1, track id 0,
/// CRC 0, query token "NA", authentication key 1.
/// </summary>
public static class BootstrapRequests
{
    public static Request DeviceInformation() => new()
    {
        Header = new WireHeader { Version = 1 },
        DeviceInformationQuery = new QueryToken { Dummy = "NA" },
    };

    public static Request SystemConfiguration() => new()
    {
        Header = new WireHeader { Version = 1 },
        SystemConfigurationQuery = new QueryToken { Dummy = "NA" },
    };

    public static Request DeviceAuthentication() => new()
    {
        Header = new WireHeader { Version = 1 },
        DeviceAuthenticationQuery = new DeviceAuthQuery { Key = 1 },
    };

    /// <summary>
    /// Stage-2 keepalive, as the community driver sends it to the Panorama family:
    /// an empty (untracked) header and payload "hello?", write-only, every 2 s.
    /// </summary>
    public static Request Ping() => new()
    {
        Header = new WireHeader(),
        Ping = new Wire.Ping { Payload = ByteString.CopyFromUtf8("hello?") },
    };

    public static byte[] Frame(Request request) => FrameCodec.Encode(request.ToByteArray());
}
