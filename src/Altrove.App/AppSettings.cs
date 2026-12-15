using System.IO;
using System.Text.Json;

namespace Altrove.App;

/// <summary>What the app remembers between runs, in %APPDATA%\Altrove\settings.json.</summary>
public sealed class AppSettings
{
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");
    public List<string> ManualAddresses { get; set; } = [];
    public string? LastReceiverId { get; set; }
    // The choices of the last stream: where a receiver seen for the first time starts from (and, before profiles,
    // the only choices there were).
    public string? LastMonitor { get; set; }
    public int MaxHeight { get; set; }
    public int Fps { get; set; } = 60;
    public int BitrateMbps { get; set; } = 12;
    public bool SoftwareEncoder { get; set; }
    public string Mode { get; set; } = "mirror";
    public string Codec { get; set; } = "h264";
    public string Position { get; set; } = "right";
    public string Orientation { get; set; } = "landscape";
    /// <summary>Receiver id → how Altrove streams to it.</summary>
    public Dictionary<string, ReceiverProfile> Profiles { get; set; } = [];
    /// <summary>A receiver that can draw the PC's pointer itself: it moves without waiting for the video.</summary>
    public bool ReceiverDrawsCursor { get; set; } = true;
    public bool AllowTouch { get; set; } = true;
    /// <summary>Windows scale of the virtual monitor in percent, 0 = what Windows picks.</summary>
    public int ExtendScale { get; set; }
    public bool SendAudio { get; set; } = true;
    public bool UseTabletMic { get; set; }
    /// <summary>The bitrate follows the network, up to the chosen one.</summary>
    public bool AdaptiveBitrate { get; set; } = true;
    /// <summary>"Riduci la latenza al minimo": fastest encoder preset, small frames, short queues on both sides.</summary>
    public bool LowLatency { get; set; }
    /// <summary>The note that X leaves Altrove in the notification area was shown once.</summary>
    public bool TrayHintShown { get; set; }
    /// <summary>
    /// The revision of the virtual display's service the user said no to (0: never asked): not asked again until a newer
    /// one comes with an update. Estendi then takes the monitor off the desktop instead of turning it off.
    /// </summary>
    public int DisplayServiceDeclined { get; set; }
    /// <summary>The first run checked for a hardware encoder (and, without one, started from 720p at 30 fps).</summary>
    public bool EncoderChecked { get; set; }
    /// <summary>Receiver id → the token it gave when paired with its PIN.</summary>
    public Dictionary<string, string> PairingTokens { get; set; } = [];

    /// <summary>This receiver's profile, or for one seen for the first time the choices of the last stream.</summary>
    public ReceiverProfile ProfileFor(string? receiverId) =>
        receiverId is not null && Profiles.TryGetValue(receiverId, out var profile)
            ? profile
            : new ReceiverProfile(Mode, LastMonitor, MaxHeight, Fps, BitrateMbps, Codec, Position, ExtendScale, Orientation);

    /// <summary>Remembers a receiver's profile, and makes it the starting point for receivers to come.</summary>
    public void Remember(string? receiverId, ReceiverProfile profile)
    {
        if (receiverId is not null)
        {
            Profiles[receiverId] = profile;
            LastReceiverId = receiverId;
        }
        (Mode, LastMonitor, MaxHeight, Fps, BitrateMbps, Codec, Position, ExtendScale, Orientation) =
            (profile.Mode, profile.Monitor ?? LastMonitor, profile.MaxHeight, profile.Fps, profile.BitrateMbps, profile.Codec, profile.Position,
                profile.Scale, profile.Orientation);
        Save();
    }

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Altrove", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temporary = FilePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, Options));
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
