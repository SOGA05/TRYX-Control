using System.Buffers.Binary;

namespace TryxControl.Probe.Protocol;

/// <summary>
/// TRYX frame: ASCII "TRYX", payload length as uint32 little-endian, then the
/// protobuf payload (at most 1 MiB).
/// </summary>
public static class FrameCodec
{
    public const int HeaderSize = 8;
    public const int MaxPayloadSize = 1024 * 1024;
    public static ReadOnlySpan<byte> Magic => "TRYX"u8;

    public static byte[] Encode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayloadSize)
        {
            throw new ArgumentException($"Payload of {payload.Length} bytes exceeds {MaxPayloadSize}");
        }
        var frame = new byte[HeaderSize + payload.Length];
        Magic.CopyTo(frame);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4, 4), (uint)payload.Length);
        payload.CopyTo(frame.AsSpan(HeaderSize));
        return frame;
    }
}

public enum DecodeEvent { Frame, DiscardedBytes }

public readonly record struct DecodeResult(DecodeEvent Kind, byte[] Data);

/// <summary>
/// Reassembles frames from raw USB chunks. Handles frames split across several
/// reads, several frames in one read, and garbage before a frame (reported as
/// discarded bytes so the caller can treat it as an anomaly).
/// </summary>
public sealed class FrameDecoder
{
    private byte[] _buffer = new byte[64 * 1024];
    private int _length;

    public int BufferedBytes => _length;

    public IEnumerable<DecodeResult> Push(ReadOnlySpan<byte> chunk)
    {
        Append(chunk);
        var results = new List<DecodeResult>();
        while (true)
        {
            int magicIndex = _buffer.AsSpan(0, _length).IndexOf(FrameCodec.Magic);
            if (magicIndex < 0)
            {
                // Keep a possible partial magic at the end, discard the rest.
                int keep = PartialMagicSuffix();
                if (_length - keep > 0)
                {
                    results.Add(new DecodeResult(DecodeEvent.DiscardedBytes, _buffer.AsSpan(0, _length - keep).ToArray()));
                    Consume(_length - keep);
                }
                break;
            }
            if (magicIndex > 0)
            {
                results.Add(new DecodeResult(DecodeEvent.DiscardedBytes, _buffer.AsSpan(0, magicIndex).ToArray()));
                Consume(magicIndex);
            }
            if (_length < FrameCodec.HeaderSize) break;

            uint size = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(4, 4));
            if (size > FrameCodec.MaxPayloadSize)
            {
                // Implausible length: drop one byte and look for the next magic.
                results.Add(new DecodeResult(DecodeEvent.DiscardedBytes, _buffer.AsSpan(0, 1).ToArray()));
                Consume(1);
                continue;
            }
            int frameSize = FrameCodec.HeaderSize + (int)size;
            if (_length < frameSize) break; // partial frame: wait for more data

            results.Add(new DecodeResult(DecodeEvent.Frame, _buffer.AsSpan(FrameCodec.HeaderSize, (int)size).ToArray()));
            Consume(frameSize);
        }
        return results;
    }

    private int PartialMagicSuffix()
    {
        for (int keep = Math.Min(3, _length); keep > 0; keep--)
        {
            if (_buffer.AsSpan(_length - keep, keep).SequenceEqual(FrameCodec.Magic[..keep])) return keep;
        }
        return 0;
    }

    private void Append(ReadOnlySpan<byte> chunk)
    {
        if (_length + chunk.Length > _buffer.Length)
        {
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + chunk.Length));
        }
        chunk.CopyTo(_buffer.AsSpan(_length));
        _length += chunk.Length;
    }

    private void Consume(int count)
    {
        _buffer.AsSpan(count, _length - count).CopyTo(_buffer);
        _length -= count;
    }
}
