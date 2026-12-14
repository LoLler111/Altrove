using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Altrove.Core.Protocol;

/// <summary>Constants shared by every Altrove sender and receiver (docs/PROTOCOLLO.md).</summary>
public static class AltroveProtocol
{
    public const int Version = 1;
    public const int DefaultPort = 47800;
    public const string ServiceType = "_altrove._tcp";
}

public sealed record DisplayInfo(int Width, int Height, double RefreshRate);

/// <summary>A control message: one JSON text frame with a "type" field.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type", IgnoreUnrecognizedTypeDiscriminators = false)]
[JsonDerivedType(typeof(HelloMessage), "hello")]
[JsonDerivedType(typeof(StartMessage), "start")]
[JsonDerivedType(typeof(StopMessage), "stop")]
[JsonDerivedType(typeof(KeyframeMessage), "keyframe")]
[JsonDerivedType(typeof(PingMessage), "ping")]
[JsonDerivedType(typeof(PongMessage), "pong")]
[JsonDerivedType(typeof(StatsMessage), "stats")]
[JsonDerivedType(typeof(ByeMessage), "bye")]
[JsonDerivedType(typeof(SettingsMessage), "settings")]
[JsonDerivedType(typeof(ConfigureMessage), "configure")]
[JsonDerivedType(typeof(TouchMessage), "touch")]
[JsonDerivedType(typeof(MouseMessage), "mouse")]
[JsonDerivedType(typeof(AudioStartMessage), "audioStart")]
[JsonDerivedType(typeof(AudioStopMessage), "audioStop")]
[JsonDerivedType(typeof(MicStartMessage), "micStart")]
[JsonDerivedType(typeof(MicStopMessage), "micStop")]
[JsonDerivedType(typeof(PairMessage), "pair")]
[JsonDerivedType(typeof(PinRequiredMessage), "pinRequired")]
[JsonDerivedType(typeof(PairedMessage), "paired")]
[JsonDerivedType(typeof(KeyMessage), "key")]
[JsonDerivedType(typeof(TextInputMessage), "textInput")]
[JsonDerivedType(typeof(CursorMessage), "cursor")]
public abstract record ControlMessage
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Other peers (Kotlin, JavaScript) may not put "type" first.
        AllowOutOfOrderMetadataProperties = true,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    /// <summary>
    /// Parses a control message. Returns null for a message type this version does not know, so a newer
    /// peer can add messages without breaking an older one; throws <see cref="JsonException"/> for text that is not a message at all.
    /// </summary>
    public static ControlMessage? Parse(string json)
    {
        var node = JsonNode.Parse(json) as JsonObject ?? throw new JsonException("Not a JSON object.");
        if (node["type"] is not JsonValue typeValue || !typeValue.TryGetValue<string>(out var type))
            throw new JsonException("Missing \"type\".");
        if (!KnownTypes.Contains(type))
            return null;
        return node.Deserialize<ControlMessage>(Options);
    }

    private static readonly HashSet<string> KnownTypes =
        ["hello", "start", "stop", "keyframe", "ping", "pong", "stats", "bye", "settings", "configure", "touch", "mouse", "audioStart", "audioStop", "micStart", "micStop", "pair", "pinRequired", "paired", "key", "textInput", "cursor"];
}

public static class Roles
{
    public const string Sender = "sender";
    public const string Receiver = "receiver";
}

public static class StreamModes
{
    public const string Mirror = "mirror";
    public const string Extend = "extend";
}

/// <summary>Video codecs of <see cref="StartMessage"/> and of the receiver's hello (<c>codecs</c>).</summary>
public static class VideoCodecs
{
    public const string H264 = "h264";

    /// <summary>H.265 (from 0.8): the same picture in fewer bits, where the PC encodes it and the receiver decodes it.</summary>
    public const string Hevc = "hevc";
}

/// <summary>Where Estendi's virtual monitor goes, next to the PC's screens (from 0.8).</summary>
public static class MonitorPositions
{
    public const string Right = "right";
    public const string Left = "left";
    public const string Above = "above";
    public const string Below = "below";

    public static IReadOnlyList<string> All { get; } = [Right, Left, Above, Below];
}

/// <summary>
/// Estendi's virtual monitor lying or standing (from 0.8.7): a choice of the stream, not of how the receiver is held.
/// A portrait monitor on a tablet held in landscape shows with black bars, and fills it once the tablet is turned.
/// </summary>
public static class MonitorOrientations
{
    public const string Landscape = "landscape";
    public const string Portrait = "portrait";

    public static IReadOnlyList<string> All { get; } = [Landscape, Portrait];
}

/// <summary>Optional abilities a peer lists in its hello (docs/PROTOCOLLO.md, "features").</summary>
public static class Features
{
    /// <summary>The sender accepts touch messages.</summary>
    public const string Touch = "touch";

    /// <summary>The sender sends settings and accepts configure.</summary>
    public const string Configure = "configure";

    /// <summary>The sender accepts mouse messages (the receiver as a trackpad).</summary>
    public const string Mouse = "mouse";

    /// <summary>In extend mode the receiver may choose the virtual monitor's scale.</summary>
    public const string Scale = "scale";

    /// <summary>The sender streams the PC's sound (to receivers with audioCodecs) and accepts configure.audio.</summary>
    public const string Audio = "audio";

    /// <summary>The sender takes the receiver's microphone and makes it a Windows microphone.</summary>
    public const string Mic = "mic";

    /// <summary>Receiver: a sender must pair (pair → paired) before anything else. Sender: it knows how to.</summary>
    public const string Pairing = "pairing";

    /// <summary>The sender accepts key messages: the receiver types on the PC.</summary>
    public const string Keyboard = "keyboard";

    /// <summary>The receiver accepts textInput: it opens its keyboard when a touch on the PC lands in a text field.</summary>
    public const string TextInput = "textInput";

    /// <summary>
    /// The receiver draws the PC's pointer itself, from cursor messages and cursor shapes (binary kind 4): the picture
    /// then comes without it, and the pointer moves on the receiver without waiting for the encoder (from 0.8).
    /// </summary>
    public const string Cursor = "cursor";
}

public static class TouchStates
{
    public const string Down = "down";
    public const string Move = "move";
    public const string Up = "up";
    public const string Cancel = "cancel";
}

public static class MouseActions
{
    public const string Move = "move";
    public const string Down = "down";
    public const string Up = "up";
    public const string Click = "click";
    public const string Scroll = "scroll";
}

public static class MouseButtons
{
    public const string Left = "left";
    public const string Right = "right";
    public const string Middle = "middle";
}

public static class ByeReasons
{
    public const string User = "user";
    public const string Replaced = "replaced";
    public const string Protocol = "protocol";
    public const string Error = "error";

    /// <summary>The receiver went to the background or its screen turned off: it listens again when it is back.</summary>
    public const string Away = "away";

    /// <summary>Pairing failed or was refused on the receiver.</summary>
    public const string Pairing = "pairing";

    /// <summary>The other side is too old for something this side requires (pairing).</summary>
    public const string Update = "update";
}

public sealed record HelloMessage(
    int Protocol,
    string Role,
    string Id,
    string Name,
    string? App = null,
    DisplayInfo? Display = null,
    IReadOnlyList<string>? Codecs = null,
    int? MaxWidth = null,
    int? MaxHeight = null,
    IReadOnlyList<string>? Features = null,
    IReadOnlyList<string>? AudioCodecs = null) : ControlMessage
{
    public bool Supports(string feature) => Features?.Contains(feature) == true;
}

/// <summary>A stream follows. <c>LowLatency</c> true: the receiver keeps its Wi-Fi awake and its queue short (absent = false).</summary>
/// <param name="Cursor">
/// From 0.8 (feature <see cref="Features.Cursor"/>): true when the pointer is not in the picture and comes in cursor
/// messages, for the receiver to draw.
/// </param>
/// <param name="CursorScale">With <c>Cursor</c>: pixels of the picture per pixel of the cursor shapes (the PC's screen pixels).</param>
public sealed record StartMessage(string Codec, int Width, int Height, int Fps, string Mode, bool? LowLatency = null,
    bool? Cursor = null, double? CursorScale = null) : ControlMessage;

public sealed record StopMessage : ControlMessage;

public sealed record KeyframeMessage : ControlMessage;

public sealed record PingMessage(long T) : ControlMessage;

/// <summary>
/// <c>Now</c> (from 0.7, sender only): the sender's clock of the video packets' presentation instants, in microseconds,
/// when it answered. With it the receiver estimates the offset between the two clocks and measures the latency.
/// </summary>
public sealed record PongMessage(long T, long? Now = null) : ControlMessage;

/// <param name="LatencyMs">From 0.7: from capture on the sender to the picture on the receiver's screen (estimated with <c>pong.now</c>).</param>
/// <param name="ReceiverMs">From 0.7: the receiver's own share of it, from the packet's arrival to the screen.</param>
public sealed record StatsMessage(double Fps, double? DecodeMs = null, int? Dropped = null, double? LatencyMs = null, double? ReceiverMs = null) : ControlMessage;

public sealed record ByeMessage(string Reason) : ControlMessage;

public sealed record ScreenChoice(string Id, string Name);

/// <summary>What a receiver may ask for in <see cref="ConfigureMessage"/>.</summary>
public sealed record SettingsChoices(
    IReadOnlyList<string> Modes,
    IReadOnlyList<ScreenChoice> Screens,
    IReadOnlyList<int> MaxHeights,
    IReadOnlyList<int> Fps,
    IReadOnlyList<int> BitratesKbps,
    IReadOnlyList<ResolutionChoice>? Resolutions = null,
    IReadOnlyList<int>? Scales = null,
    IReadOnlyList<string>? Codecs = null,
    IReadOnlyList<string>? Positions = null,
    IReadOnlyList<string>? Orientations = null);

/// <summary>One resolution the receiver may pick: what <c>MaxHeight</c> gives in the current mode, <c>Width</c>×<c>Height</c>.</summary>
public sealed record ResolutionChoice(int MaxHeight, int Width, int Height, bool Recommended);

/// <summary>What is being streamed, and what the receiver can change. <c>MaxHeight</c> 0 means automatic.</summary>
public sealed record SettingsMessage(
    string Mode,
    string? Screen,
    int MaxHeight,
    int Fps,
    int BitrateKbps,
    SettingsChoices Choices,
    string? Notice = null,
    int? Scale = null,
    bool? Audio = null,
    bool? Touch = null,
    bool? Mic = null,
    bool? LowLatency = null,
    string? Codec = null,
    string? Position = null,
    string? Orientation = null) : ControlMessage;

/// <summary>A receiver's request to change some settings; null fields stay as they are.</summary>
public sealed record ConfigureMessage(
    string? Mode = null,
    string? Screen = null,
    int? MaxHeight = null,
    int? Fps = null,
    int? BitrateKbps = null,
    int? Scale = null,
    bool? Audio = null,
    bool? Mic = null,
    bool? LowLatency = null,
    string? Codec = null,
    string? Position = null,
    string? Orientation = null) : ControlMessage;

/// <summary>One finger on the receiver's screen, at a position on the streamed image from 0 to 1.</summary>
public sealed record TouchPointer(int Id, double X, double Y, string State);

/// <summary>Every finger touching the receiver right now, sent at each change.</summary>
public sealed record TouchMessage(IReadOnlyList<TouchPointer> Pointers) : ControlMessage;

/// <summary>The receiver as a trackpad: a relative move (fractions of the image), a button, or the wheel (notches).</summary>
public sealed record MouseMessage(string Action, double? Dx = null, double? Dy = null, string? Button = null) : ControlMessage;

public static class AudioCodecs
{
    public const string Opus = "opus";
    public const string Pcm = "pcm";
}

/// <summary>Audio packets (binary kind 2) in this format follow, until audioStop or another audioStart.</summary>
public sealed record AudioStartMessage(string Codec, int SampleRate, int Channels, int FrameMs) : ControlMessage;

public sealed record AudioStopMessage : ControlMessage;

/// <summary>The receiver's microphone: binary packets of kind 3 in this format follow, until micStop.</summary>
public sealed record MicStartMessage(string Codec, int SampleRate, int Channels, int FrameMs) : ControlMessage;

public sealed record MicStopMessage : ControlMessage;

/// <summary>
/// Sender → receiver, right after the hellos when the receiver announced <see cref="Features.Pairing"/>: the token
/// of an earlier pairing, or the PIN the receiver is showing.
/// </summary>
public sealed record PairMessage(string? Token = null, string? Pin = null) : ControlMessage;

/// <summary>Receiver → sender: it shows a PIN for the user to type on the sender; <c>Wrong</c> after a wrong one.</summary>
public sealed record PinRequiredMessage(bool Wrong = false) : ControlMessage;

/// <summary>Receiver → sender: paired; <c>Token</c> opens the next connections to this receiver without a PIN.</summary>
public sealed record PairedMessage(string Token) : ControlMessage;

/// <summary>Named keys of <see cref="KeyMessage"/>; a single letter or digit is a key too (for shortcuts).</summary>
public static class KeyNames
{
    public const string Enter = "enter";
    public const string Backspace = "backspace";
    public const string Delete = "delete";
    public const string Tab = "tab";
    public const string Escape = "escape";
    public const string Space = "space";
    public const string Left = "left";
    public const string Right = "right";
    public const string Up = "up";
    public const string Down = "down";
    public const string Home = "home";
    public const string End = "end";
    public const string PageUp = "pageUp";
    public const string PageDown = "pageDown";
    public const string Win = "win";
}

public static class KeyModifiers
{
    public const string Ctrl = "ctrl";
    public const string Alt = "alt";
    public const string Shift = "shift";
    public const string Win = "win";
}

/// <summary>
/// Receiver → sender (feature <see cref="Features.Keyboard"/>): <c>Text</c> to type as it is, or one <c>Key</c>
/// (a <see cref="KeyNames"/> name, a letter or a digit) pressed while the <c>Modifiers</c> are held.
/// </summary>
public sealed record KeyMessage(string? Text = null, string? Key = null, IReadOnlyList<string>? Modifiers = null) : ControlMessage;

/// <summary>
/// Sender → receiver (feature <see cref="Features.TextInput"/>), after a touch or a trackpad click from the receiver:
/// <c>Active</c> when it put the focus in a text field (the receiver opens its keyboard), false when it did not.
/// </summary>
public sealed record TextInputMessage(bool Active) : ControlMessage;

/// <summary>
/// Sender → receiver (feature <see cref="Features.Cursor"/>), whenever the PC's pointer moves, changes shape or hides:
/// <c>Shape</c> is the id of a cursor shape sent before (binary kind 4), <c>X</c>, <c>Y</c> where its hotspot is on the
/// picture (0 to 1; outside when the pointer is on another screen), <c>Visible</c> false when Windows hides it.
/// </summary>
public sealed record CursorMessage(int Shape, double X, double Y, bool Visible) : ControlMessage;
