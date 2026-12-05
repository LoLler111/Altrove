namespace Altrove.Core.Streaming;

/// <summary>
/// One compressed access unit in Annex B format, in <c>Codec</c> (<see cref="Protocol.VideoCodecs"/>);
/// <c>TimestampMicros</c> on <see cref="MediaClock"/>, when it was captured.
/// </summary>
public readonly record struct EncodedFrame(ReadOnlyMemory<byte> Data, long TimestampMicros, bool IsKeyframe, string Codec = Protocol.VideoCodecs.H264);

/// <param name="LowLatency">
/// "Riduci la latenza al minimo": the encoder favours speed and keeps every frame near its share of the bitrate
/// (no frame big enough to clog the Wi-Fi), and the send queue is short (frames dropped rather than delayed).
/// </param>
/// <param name="Codec">
/// The codec wanted (<see cref="Protocol.VideoCodecs"/>). HEVC falls back to H.264 where the PC has no HEVC encoder:
/// each frame says which one it is in.
/// </param>
public sealed record EncoderSettings(int Width, int Height, int Fps, int BitrateKbps, bool LowLatency = false, string Codec = Protocol.VideoCodecs.H264);

/// <summary>Something that produces H.264 or HEVC: the screen capture + encoder on Windows, a fake one in tests.</summary>
public interface IEncodedVideoSource : IAsyncDisposable
{
    /// <summary>Size of what is captured, before any scaling.</summary>
    (int Width, int Height) SourceSize { get; }

    /// <summary>Human-readable name of the encoder in use, e.g. "AMD H.264 (hardware)".</summary>
    string EncoderName { get; }

    /// <summary>Raised on a background thread for every encoded frame, in presentation order.</summary>
    event Action<EncodedFrame>? FrameEncoded;

    /// <summary>Raised when capture or encoding fails for good.</summary>
    event Action<Exception>? Failed;

    Task StartAsync(EncoderSettings settings, CancellationToken token);

    /// <summary>Asks for the next frame to be an IDR, re-encoding the last image if the screen is still.</summary>
    void RequestKeyframe();

    /// <summary>Changes the mean bitrate while encoding (adaptive bitrate); ignored by encoders that cannot.</summary>
    void SetBitrate(int kbps);
}
