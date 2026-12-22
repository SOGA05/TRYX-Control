using System.Text;

namespace TryxControl.Probe.Protocol;

/// <summary>
/// Schema-less protobuf dump, so that fields our minimal schema does not know
/// are still visible in the log (field number, wire type, value).
/// </summary>
public static class RawProtobufDump
{
    public static string Dump(ReadOnlySpan<byte> data, int maxDepth = 6)
    {
        var sb = new StringBuilder();
        if (!TryDump(data, 0, maxDepth, sb)) sb.Append("<not a valid protobuf message>");
        return sb.ToString().TrimEnd();
    }

    private static bool TryDump(ReadOnlySpan<byte> data, int depth, int maxDepth, StringBuilder sb)
    {
        var local = new StringBuilder();
        string indent = new(' ', depth * 2);
        int pos = 0;
        while (pos < data.Length)
        {
            if (!TryReadVarint(data, ref pos, out ulong key)) return false;
            int field = (int)(key >> 3);
            int wireType = (int)(key & 7);
            if (field == 0) return false;
            switch (wireType)
            {
                case 0:
                    if (!TryReadVarint(data, ref pos, out ulong v)) return false;
                    local.Append(indent).Append($"#{field} varint = {v}").AppendLine();
                    break;
                case 1:
                    if (pos + 8 > data.Length) return false;
                    local.Append(indent).Append($"#{field} fixed64 = 0x{BitConverter.ToUInt64(data.Slice(pos, 8)):X16}").AppendLine();
                    pos += 8;
                    break;
                case 5:
                    if (pos + 4 > data.Length) return false;
                    local.Append(indent).Append($"#{field} fixed32 = 0x{BitConverter.ToUInt32(data.Slice(pos, 4)):X8}").AppendLine();
                    pos += 4;
                    break;
                case 2:
                    if (!TryReadVarint(data, ref pos, out ulong len) || len > (ulong)(data.Length - pos)) return false;
                    var value = data.Slice(pos, (int)len);
                    pos += (int)len;
                    var nested = new StringBuilder();
                    if (len > 0 && depth < maxDepth && !LooksLikeText(value) && TryDump(value, depth + 1, maxDepth, nested))
                    {
                        local.Append(indent).Append($"#{field} message ({len} bytes) {{").AppendLine();
                        local.Append(nested);
                        local.Append(indent).Append('}').AppendLine();
                    }
                    else if (LooksLikeText(value))
                    {
                        local.Append(indent).Append($"#{field} string = \"{Encoding.UTF8.GetString(value)}\"").AppendLine();
                    }
                    else
                    {
                        local.Append(indent).Append($"#{field} bytes[{len}] = {Convert.ToHexString(value)}").AppendLine();
                    }
                    break;
                default:
                    return false;
            }
        }
        sb.Append(local);
        return true;
    }

    private static bool LooksLikeText(ReadOnlySpan<byte> value)
    {
        if (value.Length == 0) return true;
        foreach (byte b in value)
        {
            if (b < 0x20 && b is not (0x09 or 0x0A or 0x0D)) return false;
        }
        try
        {
            _ = new UTF8Encoding(false, true).GetString(value);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool TryReadVarint(ReadOnlySpan<byte> data, ref int pos, out ulong value)
    {
        value = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            if (pos >= data.Length) return false;
            byte b = data[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
        }
        return false;
    }
}
