using Altrove.Core.Protocol;

namespace Altrove.App;

/// <summary>
/// How Altrove streams to one receiver, remembered by its id: mode, screen to duplicate, resolution, frame rate,
/// bitrate, video format and, in Estendi, where its virtual monitor goes, whether it stands up and at which Windows scale.
/// </summary>
public sealed record ReceiverProfile(
    string Mode = StreamModes.Mirror,
    string? Monitor = null,
    int MaxHeight = 0,
    int Fps = 60,
    int BitrateMbps = 12,
    string Codec = VideoCodecs.H264,
    string Position = MonitorPositions.Right,
    int Scale = 0,
    string Orientation = MonitorOrientations.Landscape)
{
    public bool IsExtend => Mode == StreamModes.Extend;

    /// <summary>Estendi's virtual monitor stands up, however the receiver is held.</summary>
    public bool IsPortrait => IsExtend && Orientation == MonitorOrientations.Portrait;
}
