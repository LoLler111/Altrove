using System.Buffers.Binary;

namespace Altrove.Core.Protocol;

[Flags]
public enum VideoPacketFlags : byte
{
    None = 0,
    Keyframe = 1,
    ParameterSets = 2,
}

/// <summary>
/// One binary WebSocket message: a compressed frame (H.264 or HEVC, as the last start said) with a 10-byte header (docs/PROTOCOLLO.md).
/// </summary>
public static class VideoPacket
{
    public const byte KindVideo = 1;
    public const byte KindAudio = 2;
    public const byte KindMic = 3;

    /// <summary>A shape of the PC's pointer (<see cref="CursorShape"/>, feature <see cref="Features.Cursor"/>).</summary>
    public const byte KindCursor = 4;
    public const int HeaderSize = 10;

    /// <summary>
    /// An access unit in an array with <see cref="HeaderSize"/> free bytes in front, so <see cref="Encode(ReadOnlyMemory{byte}, long, VideoPacketFlags)"/>
    /// writes the header there instead of copying the whole frame into a new packet.
    /// </summary>
    public static ReadOnlyMemory<byte> WithHeadroom(ReadOnlySpan<byte> accessUnit)
    {
        var buffer = new byte[HeaderSize + accessUnit.Length];
        accessUnit.CopyTo(buffer.AsSpan(HeaderSize));
        return buffer.AsMemory(HeaderSize);
    }

    /// <summary>The packet for an access unit; in place, without a copy, when it ends its array and has the header's room in front (<see cref="WithHeadroom"/>).</summary>
    public static byte[] Encode(ReadOnlyMemory<byte> accessUnit, long presentationMicros, VideoPacketFlags flags)
    {
        if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(accessUnit, out var segment) && segment.Array is { } array
            && segment.Offset == HeaderSize && segment.Offset + segment.Count == array.Length)
        {
            array[0] = KindVideo;
            array[1] = (byte)flags;
            BinaryPrimitives.WriteInt64BigEndian(array.AsSpan(2, 8), presentationMicros);
            return array;
        }
        return Encode(accessUnit.Span, presentationMicros, flags);
    }

    public static byte[] Encode(ReadOnlySpan<byte> accessUnit, long presentationMicros, VideoPacketFlags flags)
    {
        var packet = new byte[HeaderSize + accessUnit.Length];
        packet[0] = KindVideo;
        packet[1] = (byte)flags;
        BinaryPrimitives.WriteInt64BigEndian(packet.AsSpan(2, 8), presentationMicros);
        accessUnit.CopyTo(packet.AsSpan(HeaderSize));
        return packet;
    }

    /// <summary>An audio packet (kind 2): an Opus packet or a block of PCM, after the same 10-byte header.</summary>
    public static byte[] EncodeAudio(ReadOnlySpan<byte> payload, long presentationMicros)
    {
        var packet = new byte[HeaderSize + payload.Length];
        packet[0] = KindAudio;
        BinaryPrimitives.WriteInt64BigEndian(packet.AsSpan(2, 8), presentationMicros);
        payload.CopyTo(packet.AsSpan(HeaderSize));
        return packet;
    }

    public static bool TryDecode(ReadOnlyMemory<byte> packet, out VideoPacketFlags flags, out long presentationMicros, out ReadOnlyMemory<byte> accessUnit)
    {
        flags = VideoPacketFlags.None;
        presentationMicros = 0;
        accessUnit = default;
        var span = packet.Span;
        if (span.Length < HeaderSize || span[0] != KindVideo)
            return false;
        flags = (VideoPacketFlags)span[1];
        presentationMicros = BinaryPrimitives.ReadInt64BigEndian(span.Slice(2, 8));
        accessUnit = packet[HeaderSize..];
        return true;
    }
}
