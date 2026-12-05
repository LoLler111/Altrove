using Altrove.Core.Protocol;

namespace Altrove.App;

/// <summary>
/// How Altrove streams to one receiver, remembered by its id: mode, screen to duplicate, resolution, frame rate,
/// bitrate, video format and, in Estendi, where its virtual monitor goes and at which Windows scale.
/// </summary>
public sealed record ReceiverProfile(
    string Mode = StreamModes.Mirror,
    string? Monitor = null,
    int MaxHeight = 0,
    int Fps = 60,
    int BitrateMbps = 12,
    string Codec = VideoCodecs.H264,
    string Position = MonitorPositions.Right,
    int Scale = 0)
{
    public bool IsExtend => Mode == StreamModes.Extend;
}
