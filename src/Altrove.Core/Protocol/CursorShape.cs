using System.Buffers.Binary;
using System.IO.Compression;

namespace Altrove.Core.Protocol;

/// <summary>
/// One shape of the PC's pointer, as Windows draws it (feature <see cref="Features.Cursor"/>, docs/PROTOCOLLO.md):
/// <c>Frames</c> pictures of <c>Width</c>×<c>Height</c> one under the other in <c>Rgba</c>, shown <c>FrameMs</c> apart
/// (animated cursors; one frame otherwise). Pixels are R, G, B, A with straight alpha; <see cref="InvertPixel"/>
/// (white with alpha 0) inverts the screen under it, as Windows' text cursor does.
/// </summary>
public sealed record CursorShape(int Id, int Width, int Height, int HotX, int HotY, int Frames, int FrameMs, byte[] Rgba)
{
    /// <summary>Header of the payload after the packet's 10 bytes: width, height, hotspot, frames, frame time (6 × uint16).</summary>
    public const int InfoSize = 12;

    /// <summary>R, G, B, A of a pixel that inverts the screen under it.</summary>
    public static ReadOnlySpan<byte> InvertPixel => [255, 255, 255, 0];

    public static bool IsInvert(ReadOnlySpan<byte> rgba) => rgba[3] == 0 && rgba[0] == 255 && rgba[1] == 255 && rgba[2] == 255;

    /// <summary>
    /// Some pixel inverts the screen (the text cursor). A receiver draws the pointer over a video it cannot read back,
    /// so the sender puts these pointers in the picture instead.
    /// </summary>
    public bool HasInvert
    {
        get
        {
            for (var i = 0; i + 3 < Rgba.Length; i += 4)
                if (IsInvert(Rgba.AsSpan(i, 4)))
                    return true;
            return false;
        }
    }

    /// <summary>
    /// Binary kind 4: the usual 10-byte header with the shape's id where video has its instant, the sizes, then the
    /// pixels compressed with zlib (RFC 1950).
    /// </summary>
    public byte[] Encode()
    {
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(Rgba);
        var packet = new byte[VideoPacket.HeaderSize + InfoSize + compressed.Length];
        packet[0] = VideoPacket.KindCursor;
        BinaryPrimitives.WriteInt64BigEndian(packet.AsSpan(2, 8), Id);
        var info = packet.AsSpan(VideoPacket.HeaderSize, InfoSize);
        BinaryPrimitives.WriteUInt16BigEndian(info[0..], (ushort)Width);
        BinaryPrimitives.WriteUInt16BigEndian(info[2..], (ushort)Height);
        BinaryPrimitives.WriteUInt16BigEndian(info[4..], (ushort)HotX);
        BinaryPrimitives.WriteUInt16BigEndian(info[6..], (ushort)HotY);
        BinaryPrimitives.WriteUInt16BigEndian(info[8..], (ushort)Frames);
        BinaryPrimitives.WriteUInt16BigEndian(info[10..], (ushort)FrameMs);
        compressed.GetBuffer().AsSpan(0, (int)compressed.Length).CopyTo(packet.AsSpan(VideoPacket.HeaderSize + InfoSize));
        return packet;
    }

    /// <summary>The shape in a binary message of kind 4; null for anything else or a damaged one.</summary>
    public static CursorShape? Decode(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < VideoPacket.HeaderSize + InfoSize || packet[0] != VideoPacket.KindCursor)
            return null;
        var id = (int)BinaryPrimitives.ReadInt64BigEndian(packet[2..10]);
        var info = packet.Slice(VideoPacket.HeaderSize, InfoSize);
        int width = BinaryPrimitives.ReadUInt16BigEndian(info[0..]), height = BinaryPrimitives.ReadUInt16BigEndian(info[2..]);
        int frames = Math.Max(1, (int)BinaryPrimitives.ReadUInt16BigEndian(info[8..]));
        var rgba = new byte[width * height * frames * 4];
        try
        {
            using var zlib = new ZLibStream(new MemoryStream(packet[(VideoPacket.HeaderSize + InfoSize)..].ToArray()), CompressionMode.Decompress);
            zlib.ReadExactly(rgba);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            return null;
        }
        return new CursorShape(id, width, height, BinaryPrimitives.ReadUInt16BigEndian(info[4..]), BinaryPrimitives.ReadUInt16BigEndian(info[6..]),
            frames, BinaryPrimitives.ReadUInt16BigEndian(info[10..]), rgba);
    }
}
