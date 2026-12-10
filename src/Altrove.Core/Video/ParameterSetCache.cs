using Altrove.Core.Protocol;

namespace Altrove.Core.Video;

/// <summary>
/// Remembers the latest parameter sets (H.264: SPS and PPS; HEVC: VPS, SPS and PPS) and puts them in front of any
/// keyframe that lacks them, so every keyframe is a point where a receiver can start decoding (docs/PROTOCOLLO.md).
/// </summary>
public sealed class ParameterSetCache(string codec = VideoCodecs.H264)
{
    private readonly bool _hevc = codec == VideoCodecs.Hevc;
    private readonly Dictionary<int, ReadOnlyMemory<byte>> _sets = [];

    private readonly HashSet<int> _present = [];

    private int[] SetTypes => _hevc ? HevcSets : H264Sets;
    private static readonly int[] HevcSets = [Hevc.NalVps, Hevc.NalSps, Hevc.NalPps];
    private static readonly int[] H264Sets = [H264.NalSps, H264.NalPps];

    public ReadOnlyMemory<byte> Complete(ReadOnlyMemory<byte> accessUnit)
    {
        var keyframe = false;
        var present = _present;
        present.Clear();
        var types = SetTypes;
        foreach (var nal in H264.NalUnits(accessUnit))
        {
            var type = _hevc ? Hevc.NalType(nal.Span) : H264.NalType(nal.Span);
            if (types.Contains(type))
            {
                _sets[type] = nal.ToArray();
                present.Add(type);
            }
            else if (_hevc ? Hevc.IsKeyframe(type) : type == H264.NalIdr)
                keyframe = true;
        }
        if (!keyframe || present.Count == types.Length || types.Any(t => !_sets.ContainsKey(t)))
            return accessUnit;
        var prefix = H264.ToAnnexB(types.Select(t => _sets[t]));
        // Room for the packet header in front, as the encoder leaves it (VideoPacket.WithHeadroom).
        var head = VideoPacket.HeaderSize;
        var result = new byte[head + prefix.Length + accessUnit.Length];
        prefix.CopyTo(result, head);
        accessUnit.Span.CopyTo(result.AsSpan(head + prefix.Length));
        return result.AsMemory(head);
    }
}
