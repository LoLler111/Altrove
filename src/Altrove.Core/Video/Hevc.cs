namespace Altrove.Core.Video;

/// <summary>Just enough H.265 (HEVC) Annex B parsing to label frames and find VPS/SPS/PPS. Same start codes as H.264.</summary>
public static class Hevc
{
    public const int NalBlaWLp = 16;
    public const int NalIdrWRadl = 19;
    public const int NalIdrNLp = 20;
    public const int NalCra = 21;
    public const int NalVps = 32;
    public const int NalSps = 33;
    public const int NalPps = 34;
    public const int NalAud = 35;
    public const int NalFiller = 38;

    /// <summary>The type in the first byte of the two-byte NAL header.</summary>
    public static int NalType(ReadOnlySpan<byte> nal) => nal.IsEmpty ? -1 : (nal[0] >> 1) & 0x3F;

    /// <summary>A picture a decoder can start from (IRAP: BLA, IDR, CRA): with no B-frames nothing before it is needed.</summary>
    public static bool IsKeyframe(int nalType) => nalType is >= NalBlaWLp and <= NalCra;

    /// <summary>Picture data of any kind: the slice types, below the parameter sets.</summary>
    public static bool IsSlice(int nalType) => nalType is >= 0 and < NalVps;

    /// <summary>What the access unit holds, up to its first slice (as <see cref="H264.Describe"/>).</summary>
    public static (bool HasIdr, bool HasParameterSets) Describe(ReadOnlyMemory<byte> annexB)
    {
        var data = annexB.Span;
        bool vps = false, sps = false, pps = false;
        for (var nal = H264.NextNal(data, 0); nal >= 0; nal = H264.NextNal(data, nal))
        {
            var type = NalType(data[nal..]);
            if (IsSlice(type))
                return (IsKeyframe(type), vps && sps && pps);
            vps |= type == NalVps;
            sps |= type == NalSps;
            pps |= type == NalPps;
        }
        return (false, vps && sps && pps);
    }

    public static int FillerBytes(ReadOnlyMemory<byte> annexB) =>
        H264.NalUnits(annexB).Where(n => NalType(n.Span) == NalFiller).Sum(n => n.Length + 4);
}

/// <summary>The codec-independent questions about an access unit, for <see cref="Protocol.VideoCodecs"/>.</summary>
public static class VideoBitstream
{
    public static (bool HasIdr, bool HasParameterSets) Describe(string codec, ReadOnlyMemory<byte> annexB) =>
        codec == Protocol.VideoCodecs.Hevc ? Hevc.Describe(annexB) : H264.Describe(annexB);

    public static int FillerBytes(string codec, ReadOnlyMemory<byte> annexB) =>
        codec == Protocol.VideoCodecs.Hevc ? Hevc.FillerBytes(annexB) : H264.FillerBytes(annexB);
}
