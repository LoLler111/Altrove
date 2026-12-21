namespace Altrove.Core.Video;

/// <summary>Just enough H.264 Annex B parsing to label frames and find SPS/PPS.</summary>
public static class H264
{
    public const int NalSlice = 1;
    public const int NalIdr = 5;
    public const int NalSei = 6;
    public const int NalSps = 7;
    public const int NalPps = 8;
    public const int NalAud = 9;

    /// <summary>Each NAL unit in an Annex B buffer, without its start code.</summary>
    public static IEnumerable<ReadOnlyMemory<byte>> NalUnits(ReadOnlyMemory<byte> annexB)
    {
        var start = NextStart(annexB.Span, 0, out var codeLength);
        while (start >= 0)
        {
            var payload = start + codeLength;
            var next = NextStart(annexB.Span, payload, out var nextCodeLength);
            var end = next >= 0 ? next : annexB.Length;
            if (end > payload)
                yield return annexB[payload..end];
            start = next;
            codeLength = nextCodeLength;
        }
    }

    public const int NalFiller = 12;

    public static int NalType(ReadOnlySpan<byte> nal) => nal.IsEmpty ? -1 : nal[0] & 0x1F;

    /// <summary>Bytes spent on filler data: padding a CBR encoder adds, worth nothing to the picture.</summary>
    public static int FillerBytes(ReadOnlyMemory<byte> annexB) =>
        NalUnits(annexB).Where(n => NalType(n.Span) == NalFiller).Sum(n => n.Length + 4);

    /// <summary>
    /// What the access unit holds, up to its first slice: parameter sets come before the slices, and the slices of a
    /// picture are all of one kind (IDR or not), so the picture data, nearly all of the bytes, is not read.
    /// </summary>
    public static (bool HasIdr, bool HasParameterSets) Describe(ReadOnlyMemory<byte> annexB)
    {
        var data = annexB.Span;
        bool sps = false, pps = false;
        for (var nal = NextNal(data, 0); nal >= 0; nal = NextNal(data, nal))
        {
            var type = NalType(data[nal..]);
            if (IsSlice(type))
                return (type == NalIdr, sps && pps);
            sps |= type == NalSps;
            pps |= type == NalPps;
        }
        return (false, sps && pps);
    }

    /// <summary>Picture data: a slice, one of its partitions, or an IDR slice.</summary>
    public static bool IsSlice(int nalType) => nalType is >= NalSlice and <= NalIdr;

    /// <summary>Where the next NAL unit begins (after its start code) at or after <paramref name="from"/>; -1 when there is none.</summary>
    internal static int NextNal(ReadOnlySpan<byte> data, int from)
    {
        var start = NextStart(data, from, out var codeLength);
        return start < 0 ? -1 : start + codeLength;
    }

    /// <summary>Concatenates NAL units back into Annex B with 4-byte start codes.</summary>
    public static byte[] ToAnnexB(IEnumerable<ReadOnlyMemory<byte>> nals)
    {
        var list = nals.ToList();
        var result = new byte[list.Sum(n => n.Length + 4)];
        var offset = 0;
        foreach (var nal in list)
        {
            result[offset + 3] = 1;
            nal.Span.CopyTo(result.AsSpan(offset + 4));
            offset += nal.Length + 4;
        }
        return result;
    }

    // Finds 00 00 01 or 00 00 00 01 at or after `from`; returns the index of the first zero.
    internal static int NextStart(ReadOnlySpan<byte> data, int from, out int codeLength)
    {
        codeLength = 0;
        if (from >= data.Length)
            return -1;
        // IndexOf looks at 16 or 32 bytes at a time.
        var found = data[from..].IndexOf(StartCode);
        if (found < 0)
            return -1;
        var i = from + found;
        if (i > from && data[i - 1] == 0)
        {
            codeLength = 4;
            return i - 1;
        }
        codeLength = 3;
        return i;
    }

    private static ReadOnlySpan<byte> StartCode => [0, 0, 1];
}
