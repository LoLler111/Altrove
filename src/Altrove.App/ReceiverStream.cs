using System.Windows;
using Altrove.Capture;
using Altrove.Capture.Input;
using Altrove.Capture.Microphone;
using Altrove.Capture.VirtualDisplay;
using Altrove.Core.Discovery;
using Altrove.Core.Protocol;
using Altrove.Core.Streaming;
using Altrove.Core.Video;

namespace Altrove.App;

/// <summary>What a <see cref="ReceiverStream"/> needs from the app: the choices shared by all receivers and the screens.</summary>
internal interface IStreamHost
{
    AppSettings Settings { get; }
    PcPairing Pairing { get; }
    bool SoftwareEncoder { get; }
    bool LowLatency { get; set; }
    bool AdaptiveBitrate { get; }
    bool AllowTouch { get; }
    bool ReceiverDrawsCursor { get; }
    bool SendAudio { get; set; }
    bool UseTabletMic { get; set; }
    AudioHub Audio { get; }
    MicHub Mic { get; }
    KeyboardInjector Keyboard { get; }

    /// <summary>The PC's screens that can be duplicated.</summary>
    IReadOnlyList<MonitorInfo> Screens { get; }

    /// <summary>The values of the resolution, frame rate and bitrate rows (heights, fps, Mbit/s).</summary>
    IReadOnlyList<int> Heights { get; }
    IReadOnlyList<int> FpsValues { get; }
    IReadOnlyList<int> BitrateValues { get; }

    /// <summary>One stream at a time changes screens and virtual monitors.</summary>
    SemaphoreSlim DisplayLock { get; }

    /// <summary>A virtual monitor at <paramref name="mode"/> for this stream (<see cref="DisplayLock"/> held).</summary>
    Task<MonitorInfo> AttachVirtualAsync(ReceiverStream stream, DisplayMode mode, CancellationToken token);

    /// <summary>Takes this stream's virtual monitor off the desktop, if it has one.</summary>
    void ReleaseVirtual(ReceiverStream stream);

    /// <summary>Takes off the desktop the virtual monitors no stream uses.</summary>
    void DetachUnusedVirtual();

    Task<bool> EnsureVirtualDisplayDriverAsync();

    /// <summary>The receiver as discovery knows it now (it may come back with another address).</summary>
    ReceiverItem? FindReceiver(string id);

    /// <summary>The profile changed from the receiver's panel, or went back after a failed change.</summary>
    void OnProfileChanged(ReceiverStream stream);

    void OnStateChanged(ReceiverStream stream);

    /// <summary>The stream ended: it is let go.</summary>
    void OnEnded(ReceiverStream stream);
}

/// <summary>
/// One receiver Altrove streams to: its connection, picture, pointer, touch and trackpad, the reconnection when it
/// drops off and the changes asked from its panel. Several run side by side (two tablets as two monitors); sound,
/// microphone and keyboard are shared through the host. Lives on the UI thread.
/// </summary>
internal sealed class ReceiverStream
{
    private static readonly TimeSpan ReconnectFor = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ReconnectEvery = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ReconnectProbeTimeout = TimeSpan.FromSeconds(4);
    // Apps move the focus a moment after the click; slow ones get a second look.
    private static readonly int[] TextFocusChecksMs = [250, 500];

    private readonly IStreamHost _host;
    private readonly SemaphoreSlim _reconfiguring = new(1, 1);
    private CancellationTokenSource? _connecting;
    private ScreenVideoSource? _source;
    private TouchInjector? _touch;
    private MouseInjector? _mouse;
    private CursorTracker? _cursor;
    private string _name;
    private int _textFocusCheck;
    private volatile bool _textInputSent;
    private bool _ended;

    /// <summary>What the running picture was started with: a change of any of these starts it again.</summary>
    private (ReceiverProfile Profile, bool Software, bool LowLatency, bool DrawsCursor)? _applied;

    public ReceiverStream(IStreamHost host, ReceiverItem receiver, ReceiverProfile profile)
    {
        _host = host;
        Receiver = receiver;
        Profile = profile;
        _name = receiver.Name;
    }

    public ReceiverItem Receiver { get; private set; }
    public ReceiverProfile Profile { get; private set; }
    public SessionState State { get; private set; } = SessionState.Connecting;
    public SenderSession? Session { get; private set; }

    /// <summary>The screen being streamed: one of the PC's, or this stream's virtual monitor.</summary>
    public MonitorInfo? Target { get; private set; }

    /// <summary>The virtual monitor this stream extends to (kept while it reconnects); set by the host.</summary>
    public string? VirtualDevice { get; set; }

    /// <summary>The virtual monitor's mode now, and every mode this receiver may switch to (the driver lists them all).</summary>
    public DisplayMode? VirtualMode { get; private set; }
    public IReadOnlyList<DisplayMode> OfferedModes { get; private set; } = [];

    public string Name => _name;
    public bool IsActive => !_ended;

    private void SetState(SessionState state)
    {
        State = state;
        Receiver.State = state;
        _host.OnStateChanged(this);
    }

    private void Say(string text, bool error = false)
    {
        Receiver.Status = text;
        Receiver.HasError = error;
        _host.OnStateChanged(this);
    }

    private static void OnUi(Action action) => Application.Current?.Dispatcher.BeginInvoke(action);

    // ---- Start and stop ----

    /// <summary>Connects and streams; on failure says why on the receiver's line and ends.</summary>
    public async Task StartAsync()
    {
        SetState(SessionState.Connecting);
        Receiver.Stats = "";
        Say($"Collegamento a {_name}…");
        _connecting = new CancellationTokenSource();
        try
        {
            await ConnectAndStreamAsync(Receiver, _connecting.Token);
            SetState(SessionState.Streaming);
        }
        catch (PairingCancelledException)
        {
            await StopAsync("Collegamento annullato: serve il PIN che mostra il ricevitore.");
        }
        catch (OperationCanceledException) when (_connecting?.IsCancellationRequested == true)
        {
            await StopAsync("Collegamento annullato.");
        }
        catch (OperationCanceledException)
        {
            // The connection's own timeout, not the user.
            await StopAsync($"{_name} non ha risposto in tempo. Controlla che l'app Altrove sia aperta sul ricevitore.", error: true);
        }
        catch (Exception ex)
        {
            App.Log($"Trasmissione a {_name} non avviata: {ex}");
            await StopAsync(Describe(ex, Receiver), error: true);
        }
    }

    /// <summary>The button: cancels a connection or a reconnection, or stops the stream.</summary>
    public async Task CancelOrStopAsync()
    {
        if (State is SessionState.Connecting or SessionState.Reconnecting)
            _connecting?.Cancel();
        else
            await StopAsync("Trasmissione fermata.");
    }

    public async Task StopAsync(string? why, bool error = false)
    {
        if (_ended)
            return;
        _connecting?.Cancel(); // a reconnection in progress, if any
        if (await ReleaseAsync(keepVirtualMonitor: false) is { } detachError)
            (why, error) = (detachError, true);
        _connecting?.Dispose();
        _connecting = null;
        _ended = true;
        Receiver.Stats = "";
        if (why is not null)
            Say(why, error);
        SetState(SessionState.Idle);
        _host.OnEnded(this);
    }

    /// <summary>
    /// Connects (pairing if the receiver wants it) and starts picture, input, sound and microphone: everything a
    /// stream needs, the first time and after a lost connection.
    /// </summary>
    private async Task ConnectAndStreamAsync(ReceiverItem receiver, CancellationToken token)
    {
        List<string> features = [Features.Configure, Features.Scale, Features.Audio, Features.Mic, Features.Pairing];
        // Always offered: the PC's check box can turn them on and off during the stream.
        features.AddRange([Features.Touch, Features.Mouse, Features.Keyboard]);
        var self = new HelloMessage(AltroveProtocol.Version, Roles.Sender, _host.Settings.DeviceId, Environment.MachineName,
            typeof(MainViewModel).Assembly.GetName().Version?.ToString(3), Features: features);
        var session = await SenderSession.ConnectAsync(ReceiverAddress.ToUri(receiver.Host, receiver.Port), self, _host.Pairing, token);
        Session = session;
        _textInputSent = false;
        _name = receiver.Name = session.Receiver.Name is { Length: > 0 } name ? name : receiver.Name;
        session.AdaptBitrate = _host.AdaptiveBitrate;
        session.StatsUpdated += OnStats;
        session.Closed += why => OnUi(() => _ = OnSessionClosedAsync(session, why));
        session.ConfigureRequested += request => OnUi(() => _ = ConfigureAsync(request));
        // Estendi may start with no screen to duplicate: the injectors get the real target before any input.
        var placeholder = _host.Screens.FirstOrDefault() ?? new MonitorInfo(IntPtr.Zero, "", 0, 0, 1, 1, true, 1);
        try
        {
            _touch = new TouchInjector(placeholder);
            session.TouchReceived += OnTouch;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            _touch = null; // Windows too old for synthetic touch: stream without it
        }
        _mouse = new MouseInjector(placeholder);
        session.MouseReceived += OnMouse;
        session.KeyReceived += OnKey;

        await StartPictureAsync(session, token);
        // The receiver's microphone goes to "Microfono Altrove" whenever the bridge is running.
        _host.Mic.Connect(session);
        if (_host.SendAudio)
            _host.Audio.Add(session);
        _host.Mic.Apply(_host.UseTabletMic && UsbIpSetup.IsInstalled);
        session.SendSettings(CurrentSettings(null)); // the first settings went out before sound and microphone were on
    }

    // ---- A lost connection: try again for a while, with the same choices ----

    private async Task OnSessionClosedAsync(SenderSession session, string why)
    {
        // Our own stop closes sessions too: those are already let go.
        if (!ReferenceEquals(Session, session) || _ended)
            return;
        if (session.CanReconnect && State == SessionState.Streaming)
            await ReconnectAsync(why);
        else
            await StopAsync(why);
    }

    /// <summary>
    /// The receiver dropped off the network, went to the background or turned its screen off: keep trying for
    /// <see cref="ReconnectFor"/>. The virtual monitor stays, so the windows on it stay where they are.
    /// </summary>
    private async Task ReconnectAsync(string why)
    {
        App.Log($"Connessione persa con {_name}: {why} Riprovo per {ReconnectFor.TotalSeconds:0} s.");
        await ReleaseAsync(keepVirtualMonitor: true);
        SetState(SessionState.Reconnecting);
        Receiver.Stats = "";
        _connecting?.Dispose();
        _connecting = new CancellationTokenSource();
        var token = _connecting.Token;
        var deadline = DateTime.UtcNow + ReconnectFor;
        var attempts = 0;
        try
        {
            while (DateTime.UtcNow < deadline)
            {
                var left = (int)Math.Ceiling((deadline - DateTime.UtcNow).TotalSeconds);
                Say($"{why} Riprovo a collegarmi a {_name}… (ancora {left} s)");
                // The receiver may come back with another address: the one discovery knows now.
                var receiver = _host.FindReceiver(Receiver.Id) ?? Receiver;
                Receiver = receiver;
                // More patience than the dots in the list: a tablet waking up answers slowly, and Windows takes about
                // 2 s to give up on "localhost" over IPv6 before trying IPv4 (the emulator behind adb forward).
                if (await ReceiverProbe.IsReachableAsync(receiver.Host, receiver.Port, ReconnectProbeTimeout, token))
                {
                    attempts++;
                    try
                    {
                        await ConnectAndStreamAsync(receiver, token);
                        SetState(SessionState.Streaming);
                        App.Log($"Ricollegato a {_name} al tentativo {attempts}.");
                        return;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                    {
                        App.Log($"Nuovo collegamento a {_name} non riuscito: {ex.Message}");
                        await ReleaseAsync(keepVirtualMonitor: true);
                        if (ex is PairingCancelledException)
                            throw;
                    }
                }
                await Task.Delay(ReconnectEvery, token);
            }
            await StopAsync($"{_name} non è tornato entro {ReconnectFor.TotalMinutes:0} minuti: trasmissione fermata.", error: true);
        }
        catch (OperationCanceledException)
        {
            await StopAsync("Trasmissione fermata.");
        }
        catch (Exception ex)
        {
            App.Log($"Riconnessione fallita: {ex}");
            await StopAsync($"Non sono riuscito a ricollegarmi a {_name}: {ex.Message}", error: true);
        }
    }

    /// <summary>Lets go of the session and everything streaming through it. Returns why the virtual monitor stayed, if it did.</summary>
    private async Task<string?> ReleaseAsync(bool keepVirtualMonitor)
    {
        var session = Session;
        var source = _source;
        Session = null;
        _source = null;
        StopCursor();
        if (session is not null)
        {
            session.StatsUpdated -= OnStats;
            session.TouchReceived -= OnTouch;
            session.MouseReceived -= OnMouse;
            session.KeyReceived -= OnKey;
            _host.Audio.Remove(session, tell: false);
            _host.Mic.End(session);
            await session.DisposeAsync();
        }
        _touch?.Dispose();
        _touch = null;
        _mouse = null;
        _applied = null;
        Target = null;
        if (source is not null)
            await source.DisposeAsync();
        if (!keepVirtualMonitor && VirtualDevice is not null)
        {
            try
            {
                _host.ReleaseVirtual(this);
            }
            catch (InvalidOperationException ex)
            {
                return $"Non sono riuscito a staccare lo schermo virtuale: {ex.Message}";
            }
        }
        return null;
    }

    // ---- The picture ----

    // The receiver's screen and decoder limits, in landscape, for the resolution choices.
    private static (int Width, int Height, int MaxWidth, int MaxHeight) ReceiverLimits(SenderSession session)
    {
        var display = session.Receiver.Display;
        var width = display?.Width ?? 1920;
        var height = display?.Height ?? 1080;
        return (Math.Max(width, height), Math.Min(width, height),
            session.Receiver.MaxWidth ?? Math.Max(width, height), session.Receiver.MaxHeight ?? Math.Min(width, height));
    }

    private IReadOnlyList<ResolutionChoice> ResolutionsFor(SenderSession session)
    {
        var (w, h, maxW, maxH) = ReceiverLimits(session);
        if (Profile.IsExtend)
            return ResolutionPlanner.Extend(w, h, maxW, maxH, Profile.IsPortrait);
        // As Windows lists it now: the host's list stays as it was while streaming, and the screen may have been turned.
        var screen = ScreenToDuplicate() is { } listed
            ? Monitors.List().FirstOrDefault(m => m.DeviceName.Equals(listed.DeviceName, StringComparison.OrdinalIgnoreCase)) ?? listed
            : null;
        var (screenWidth, screenHeight) = screen is not null ? (screen.Width, screen.Height) : (w, h);
        return ResolutionPlanner.Mirror(screenWidth, screenHeight, maxW, maxH, w, h);
    }

    private MonitorInfo? ScreenToDuplicate() =>
        _host.Screens.FirstOrDefault(m => m.DeviceName.Equals(Profile.Monitor, StringComparison.OrdinalIgnoreCase)) ?? _host.Screens.FirstOrDefault();

    private bool DrawsCursor(SenderSession session) => _host.ReceiverDrawsCursor && session.Receiver.Supports(Features.Cursor);

    // The frame rate the running stream should have: a change of the chosen one that does not change it restarts nothing.
    private (ReceiverProfile, bool, bool, bool) Wanted(SenderSession session) =>
        (Profile with { Scale = 0, Fps = StreamFps() }, _host.SoftwareEncoder, _host.LowLatency, DrawsCursor(session));

    // ---- Frame rate: up to what the receiver's screen and the screen streamed show ----

    /// <summary>
    /// The frame rates this receiver can get now, and why the others cannot: no more than its screen's refresh rate
    /// (the receiver says it when it connects) nor than the screen streamed, the duplicated one or, in Estendi, the
    /// virtual monitor at the primary screen's rate. The lowest is always there. All of them before the connection.
    /// </summary>
    public (IReadOnlyList<int> Allowed, string? Why) FpsLimits()
    {
        var values = _host.FpsValues;
        if (Session is not { } session || values.Count == 0)
            return (values, null);
        var receiverHz = session.Receiver.Display?.RefreshRate is { } r && r > 1 ? r : 60.0;
        var sourceHz = SourceRefreshRate();
        // The processor alone does not encode 90 or 120 frames a second without taking the PC down with it.
        var software = _host.SoftwareEncoder || !H264Encoder.HasHardwareH264;
        var encoderHz = software ? 60.0 : double.MaxValue;
        // A little slack: 59.94 Hz screens, and Windows reporting 143 for 144 Hz.
        static bool Fits(int fps, double hz) => fps <= hz * 1.05;
        var lowest = values.Min();
        var allowed = values.Where(f => f == lowest || (Fits(f, receiverHz) && Fits(f, sourceHz) && Fits(f, encoderHz))).ToList();
        if (allowed.Count == values.Count)
            return (allowed, null);
        var why = encoderHz < Math.Min(receiverHz, sourceHz)
            ? _host.SoftwareEncoder
                ? "Con l'encoder software (scelto per tutti i ricevitori) al massimo 60 fps."
                : "Questo PC non ha un encoder video nella scheda grafica: al massimo 60 fps."
            : receiverHz <= sourceHz
            ? $"Lo schermo di {_name} arriva a {receiverHz:0} Hz."
            : Profile.IsExtend
                ? $"Lo schermo principale del PC va a {sourceHz} Hz e quello virtuale ha la stessa frequenza."
                : $"Lo schermo duplicato va a {sourceHz} Hz.";
        return (allowed, why);
    }

    /// <summary>The refresh rate of the screen streamed: the duplicated one, or the virtual monitor in Estendi.</summary>
    private int SourceRefreshRate()
    {
        var hz = Profile.IsExtend
            ? VirtualMonitor.MatchingRefreshRate()
            : ScreenToDuplicate() is { } screen ? DisplaySettings.Current(screen.DeviceName)?.Refresh ?? 60 : 60;
        return hz >= 30 ? hz : 60; // 0 or 1 is "the hardware's default"
    }

    /// <summary>The frame rate streamed: the one chosen, or the highest below it this receiver can have.</summary>
    private int StreamFps()
    {
        var allowed = FpsLimits().Allowed;
        return allowed.Count == 0 ? Profile.Fps : allowed.Where(f => f <= Profile.Fps).DefaultIfEmpty(allowed.Min()).Max();
    }

    // What the running picture streams at, for the status line.
    private int _streamFps;

    /// <summary>
    /// Starts the picture with the profile as it is now, or switches the running one to it: the old source goes first,
    /// then the virtual monitor is attached, resized or detached, then the new source starts.
    /// </summary>
    private async Task StartPictureAsync(SenderSession session, CancellationToken token)
    {
        await _host.DisplayLock.WaitAsync(token);
        try
        {
            await StopPictureAsync(session);
            var profile = Profile;
            MonitorInfo target;
            int width, height;
            if (profile.IsExtend)
            {
                // A new monitor exactly the receiver's shape, streamed 1:1: no scaling, no black bars.
                Say($"Creo lo schermo virtuale per {_name}…");
                var (w, h, maxW, maxH) = ReceiverLimits(session);
                var size = ResolutionPlanner.ExtendSize(w, h, maxW, maxH, profile.MaxHeight, profile.IsPortrait);
                // At the primary screen's refresh rate, not the stream's: see VirtualMonitor.MatchingRefreshRate.
                var refresh = VirtualMonitor.MatchingRefreshRate();
                var mode = new DisplayMode(size.Width, size.Height, refresh);
                // Every size this receiver can pick, lying and standing, so the driver already offers the next change
                // of resolution or orientation (a change of frame rate needs no other mode).
                var sizes = new[] { false, true }.SelectMany(portrait =>
                    _host.Heights.Select(height => ResolutionPlanner.ExtendSize(w, h, maxW, maxH, height, portrait))
                        .Concat(ResolutionPlanner.Extend(w, h, maxW, maxH, portrait).Select(r => (r.Width, r.Height))));
                OfferedModes = sizes.Select(s => new DisplayMode(s.Width, s.Height, refresh)).Append(mode).Distinct().ToList();
                VirtualMode = mode;
                target = await _host.AttachVirtualAsync(this, mode, token);
                if (profile.Scale > 0 && !DisplayScale.Set(target.DeviceName, profile.Scale))
                    App.Log($"Scala {profile.Scale}% non applicata a {target.DeviceName}.");
                (width, height) = (target.Width & ~1, target.Height & ~1);
            }
            else
            {
                var chosen = ScreenToDuplicate()
                    ?? throw new InvalidOperationException("Windows non vede nessuno schermo da duplicare.");
                // Duplica has no virtual monitor of its own; the others' stay.
                VirtualMode = null;
                if (VirtualDevice is not null)
                    _host.ReleaseVirtual(this);
                _host.DetachUnusedVirtual();
                // Monitor handles do not survive a change of the desktop layout: look the screen up again.
                target = Monitors.List().FirstOrDefault(m => m.DeviceName.Equals(chosen.DeviceName, StringComparison.OrdinalIgnoreCase)) ?? chosen;
                var (w, h, maxW, maxH) = ReceiverLimits(session);
                (width, height) = ResolutionPlanner.MirrorSize(target.Width, target.Height, maxW, maxH, w, h, profile.MaxHeight);
            }
            await StartVideoAsync(session, target, width, height, token);
        }
        finally
        {
            _host.DisplayLock.Release();
        }
    }

    private async Task StopPictureAsync(SenderSession session)
    {
        StopCursor();
        var previous = _source;
        _source = null;
        if (previous is null)
            return;
        session.DetachSource();
        await previous.DisposeAsync();
    }

    /// <summary>
    /// The desktop changed (a virtual monitor of another receiver came or went, a resolution changed): the screen
    /// this stream shows may have a new handle and, in Estendi, another position. Capture, touch, trackpad and pointer follow it.
    /// </summary>
    public void OnDesktopChanged()
    {
        if (_source is not { } source || Target is not { } target || _ended)
            return;
        source.RefreshCapture();
        var fresh = Monitors.List().FirstOrDefault(m => m.DeviceName.Equals(target.DeviceName, StringComparison.OrdinalIgnoreCase));
        if (fresh is null || fresh == target)
            return;
        Target = fresh;
        // Duplica of a screen turned (or set to another resolution) in Windows: the stream takes its new shape.
        if (!Profile.IsExtend && (fresh.Width != target.Width || fresh.Height != target.Height))
        {
            _ = FollowScreenSizeAsync(source, fresh);
            return;
        }
        if (fresh.Left != target.Left || fresh.Top != target.Top || fresh.Width != target.Width || fresh.Height != target.Height)
        {
            _touch?.SetTarget(fresh);
            _mouse?.SetTarget(fresh, bringCursor: false);
        }
        _cursor?.SetMonitor(fresh);
    }

    /// <summary>
    /// The duplicated screen changed size: turned upright or back in Windows' settings, or another resolution. The
    /// picture starts again at the new size (the encoder's is fixed), on the same connection.
    /// </summary>
    private async Task FollowScreenSizeAsync(ScreenVideoSource source, MonitorInfo screen)
    {
        await _reconfiguring.WaitAsync();
        try
        {
            if (_ended || _source != source || Session is not { } session || State != SessionState.Streaming)
                return;
            App.Log($"{screen.DeviceName} ora è {screen.Width}×{screen.Height}: riavvio l'immagine per {_name}.");
            await StartPictureAsync(session, CancellationToken.None);
        }
        catch (Exception ex)
        {
            App.Log($"Immagine per {_name} non riavviata dopo il cambio dello schermo: {ex}");
            await StopAsync($"L'immagine per {_name} si è fermata: {ex.Message}", error: true);
        }
        finally
        {
            _reconfiguring.Release();
        }
    }

    private DateTime _lastPictureRestart = DateTime.MinValue;

    /// <summary>
    /// The picture stopped and nothing inside the source could fix it: start it again once, with the screens as they
    /// are now. If it stops again soon after, the stream ends and says why, instead of staying frozen.
    /// </summary>
    private async Task RestartPictureAsync(ScreenVideoSource failed, Exception error)
    {
        if (_ended || _source != failed || Session is not { } session || State != SessionState.Streaming)
            return;
        if (DateTime.UtcNow - _lastPictureRestart < TimeSpan.FromSeconds(30))
        {
            await StopAsync($"L'immagine per {_name} si è fermata: {error.Message}", error: true);
            return;
        }
        _lastPictureRestart = DateTime.UtcNow;
        await _reconfiguring.WaitAsync();
        try
        {
            if (_ended || _source != failed || Session != session)
                return;
            App.Log($"Riavvio l'immagine per {_name}.");
            await StartPictureAsync(session, CancellationToken.None);
        }
        catch (Exception ex)
        {
            App.Log($"Immagine per {_name} non riavviata: {ex}");
            await StopAsync($"L'immagine per {_name} si è fermata: {ex.Message}", error: true);
        }
        finally
        {
            _reconfiguring.Release();
        }
    }

    /// <summary>The driver is about to re-create every virtual monitor: the picture of this one stops meanwhile.</summary>
    public async Task SuspendForReloadAsync()
    {
        if (Session is { } session)
            await StopPictureAsync(session);
    }

    /// <summary>The virtual monitor is back after the driver's reload: the picture starts again on it.</summary>
    public async Task ResumeAfterReloadAsync(MonitorInfo target, CancellationToken token)
    {
        if (Session is not { } session || _ended)
            return;
        if (Profile.Scale > 0)
            DisplayScale.Set(target.DeviceName, Profile.Scale);
        await StartVideoAsync(session, target, target.Width & ~1, target.Height & ~1, token);
    }

    private async Task StartVideoAsync(SenderSession session, MonitorInfo target, int width, int height, CancellationToken token)
    {
        // Attaching or detaching another receiver's virtual monitor gives every screen a new handle: the one this
        // target was found with may already be stale (Windows then refuses the capture with "Parametro non corretto").
        target = Monitors.List().FirstOrDefault(m => m.DeviceName.Equals(target.DeviceName, StringComparison.OrdinalIgnoreCase)) ?? target;
        var profile = Profile;
        // HEVC where the receiver decodes it; the encoder falls back to H.264 by itself if the GPU has none.
        var codec = profile.Codec == VideoCodecs.Hevc && session.Receiver.Codecs?.Contains(VideoCodecs.Hevc) == true
            ? VideoCodecs.Hevc : VideoCodecs.H264;
        var drawsCursor = DrawsCursor(session);
        var fps = StreamFps();
        _streamFps = fps;
        var settings = new EncoderSettings(width, height, fps, profile.BitrateMbps * 1000, _host.LowLatency, codec);
        var source = new ScreenVideoSource(target, _host.SoftwareEncoder, includeCursor: !drawsCursor);
        _source = source;
        var extend = profile.IsExtend;
        source.Failed += ex =>
        {
            App.Log($"Video per {_name} fermato: {ex}");
            OnUi(() => _ = RestartPictureAsync(source, ex));
        };
        source.Recovered += recovery =>
        {
            App.Log($"Video: «{recovery.Before}» non funziona, passo a «{recovery.After}». Errore: {recovery.Error}");
            OnUi(() =>
            {
                if (_source == source && State == SessionState.Streaming)
                    Say(Describe(source, width, height));
            });
        };
        var streamMode = extend ? StreamModes.Extend : StreamModes.Mirror;
        // The pointer's shapes are in the screen's pixels; the picture may be smaller (Duplica of a bigger screen).
        double? cursorScale = drawsCursor ? (double)width / Math.Max(1, target.Width) : null;
        if (session.IsStarted)
            await session.SwitchSourceAsync(source, settings, streamMode, token, cursorScale);
        else
            await session.StartAsync(source, settings, streamMode, token, cursorScale);
        App.Log($"Video per {_name}: {width}×{height}, {fps} fps{(fps != profile.Fps ? $" (scelti {profile.Fps})" : "")}, {session.Codec ?? codec} con {source.EncoderName}.");
        _touch?.SetTarget(target);
        // Mirror: the cursor goes on the streamed screen, the one the receiver shows. Extend: it stays on the PC's
        // screens, and the receiver's trackpad brings it over with its first gesture.
        _mouse?.SetTarget(target, bringCursor: !extend);
        Target = target;
        _applied = Wanted(session);
        if (drawsCursor)
            StartCursor(session, source, target);
        session.SendSettings(CurrentSettings(null));
        Say(Describe(source, width, height));
    }

    private string Describe(ScreenVideoSource source, int width, int height)
    {
        var format = Session?.Codec == VideoCodecs.Hevc ? "HEVC" : "H.264";
        return Profile.IsExtend
            ? $"{_name} è un nuovo schermo {MonitorPlacement.Describe(Profile.Position)}: {width}×{height}, {_streamFps} fps, {format} · {source.EncoderName}"
            : $"In trasmissione su {_name}: {width}×{height}, {_streamFps} fps, {format} · {source.EncoderName}";
    }

    // ---- The pointer, drawn by the receiver ----

    private void StartCursor(SenderSession session, ScreenVideoSource source, MonitorInfo target)
    {
        StopCursor();
        var tracker = new CursorTracker(target);
        var failures = 0;
        tracker.Changed += (position, inImage) =>
        {
            // Pointers that invert the screen go in the picture: the receiver cannot invert its video.
            source.SetCursorInImage(inImage);
            session.SendCursor(position, session.HasCursorShape(position.Shape) ? null : tracker.Shape(position.Shape));
        };
        tracker.Failed += error =>
        {
            if (Interlocked.Increment(ref failures) == 1)
                App.Log($"Puntatore per {_name}: {error}");
        };
        tracker.Start();
        _cursor = tracker;
    }

    private void StopCursor()
    {
        _cursor?.Dispose();
        _cursor = null;
    }

    // ---- Changes: from the PC's choices, or asked from the receiver's panel ----

    /// <summary>The PC's choices for this receiver changed: the running stream follows them.</summary>
    public async Task ApplyAsync(ReceiverProfile profile)
    {
        await _reconfiguring.WaitAsync();
        try
        {
            var before = Profile;
            Profile = profile;
            if (Session is not { } session || State != SessionState.Streaming)
                return;
            if (profile.Scale != before.Scale && profile.Scale > 0 && Target is { IsVirtual: true } monitor && !DisplayScale.Set(monitor.DeviceName, profile.Scale))
                App.Log($"Scala {profile.Scale}% non applicata a {monitor.DeviceName}.");
            if (Wanted(session) == _applied)
            {
                session.SendSettings(CurrentSettings(null));
                return;
            }
            if (profile.IsExtend && !await _host.EnsureVirtualDisplayDriverAsync())
            {
                Profile = before;
                _host.OnProfileChanged(this);
                return;
            }
            try
            {
                await StartPictureAsync(session, CancellationToken.None);
            }
            catch (Exception ex) when (IsRecoverable(ex))
            {
                Profile = before;
                _host.OnProfileChanged(this);
                await StartPictureAsync(session, CancellationToken.None);
                Say($"Non sono riuscito a cambiare: {ex.Message}", error: true);
            }
        }
        catch (Exception ex)
        {
            App.Log($"Cambio impostazioni dal PC fallito: {ex}");
            await StopAsync($"La trasmissione si è fermata cambiando le impostazioni: {ex.Message}", error: true);
        }
        finally
        {
            _reconfiguring.Release();
        }
    }

    /// <summary>Something shared by all receivers changed (encoder, latency, pointer): starts the picture again if it matters.</summary>
    public Task RefreshAsync() => ApplyAsync(Profile);

    private static bool IsRecoverable(Exception ex) => ex is InvalidOperationException or OperationCanceledException
        or SharpGen.Runtime.SharpGenException or System.Runtime.InteropServices.COMException;

    /// <summary>The receiver asked for other settings: apply them to the running stream, or put the old ones back.</summary>
    private async Task ConfigureAsync(ConfigureMessage request)
    {
        // A receiver may ask as soon as the first settings reach it, while sound and microphone are still starting:
        // wait for the stream instead of dropping the request (the receiver would wait for an answer that never comes).
        for (var i = 0; i < 100 && State is SessionState.Connecting or SessionState.Reconnecting && Session is not null; i++)
            await Task.Delay(100);
        await _reconfiguring.WaitAsync();
        try
        {
            if (Session is not { } session || State != SessionState.Streaming)
                return;
            var before = Profile;
            var profile = before;
            string? notice = null;
            if (request.Mode is { } mode && mode != before.Mode)
            {
                if (mode == StreamModes.Extend && !CurrentSettings(null).Choices.Modes.Contains(StreamModes.Extend))
                    notice = "Sul PC lo schermo virtuale non è disponibile: attivalo una volta scegliendo Estendi in Altrove sul PC.";
                else
                    // The other mode has other resolutions: start from the recommended one.
                    profile = profile with { Mode = mode, MaxHeight = request.MaxHeight is null ? 0 : profile.MaxHeight };
            }
            if (request.Screen is { } screen && _host.Screens.Any(m => m.DeviceName == screen))
                profile = profile with { Monitor = screen };
            if (request.MaxHeight is { } height and >= 0)
                profile = profile with { MaxHeight = height };
            if (request.Fps is { } fps && _host.FpsValues.Contains(fps))
                profile = profile with { Fps = fps };
            if (request.BitrateKbps is { } kbps && _host.BitrateValues.Contains(kbps / 1000))
                profile = profile with { BitrateMbps = kbps / 1000 };
            if (request.Codec is VideoCodecs.H264 or VideoCodecs.Hevc)
                profile = profile with { Codec = request.Codec };
            if (request.Position is { } position && MonitorPositions.All.Contains(position))
                profile = profile with { Position = position };
            if (request.Orientation is { } orientation && MonitorOrientations.All.Contains(orientation))
                profile = profile with { Orientation = orientation };

            // The scale changes the virtual monitor in place: no new stream.
            if (request.Scale is { } percent && profile.IsExtend && Target is { IsVirtual: true } virtualMonitor)
            {
                if (DisplayScale.Set(virtualMonitor.DeviceName, percent))
                    profile = profile with { Scale = percent };
                else
                    notice = $"Windows non ha accettato la scala {percent}%.";
            }

            // Shared by all receivers: the host turns them on or off (and restarts what needs it).
            if (request.Audio is { } wantAudio)
                _host.SendAudio = wantAudio;
            if (request.Mic is { } wantMic && (UsbIpSetup.IsInstalled || !wantMic))
                _host.UseTabletMic = wantMic;
            if (request.LowLatency is { } wantLowLatency && wantLowLatency != _host.LowLatency)
                _host.LowLatency = wantLowLatency;

            Profile = profile;
            if (profile != before)
            {
                _host.Settings.Remember(Receiver.Id, profile);
                _host.OnProfileChanged(this);
            }
            if (Wanted(session) == _applied)
            {
                session.SendSettings(CurrentSettings(notice));
                return;
            }
            try
            {
                await StartPictureAsync(session, CancellationToken.None);
                if (notice is not null)
                    session.SendSettings(CurrentSettings(notice));
            }
            catch (Exception ex) when (IsRecoverable(ex))
            {
                // Back to what worked, and tell the receiver why.
                Profile = before;
                _host.Settings.Remember(Receiver.Id, before);
                _host.OnProfileChanged(this);
                await StartPictureAsync(session, CancellationToken.None);
                session.SendSettings(CurrentSettings($"Non sono riuscito a cambiare: {ex.Message}"));
            }
        }
        catch (Exception ex)
        {
            App.Log($"Cambio impostazioni fallito: {ex}");
            await StopAsync($"La trasmissione si è fermata cambiando le impostazioni: {ex.Message}", error: true);
        }
        finally
        {
            _reconfiguring.Release();
        }
    }

    /// <summary>The settings changed on the PC (sound, microphone, touch): the receiver's panel shows them.</summary>
    public void SendSettings()
    {
        if (Session is { } session && State == SessionState.Streaming)
            session.SendSettings(CurrentSettings(null));
    }

    /// <summary>What is streaming and what the receiver may change, for its settings panel.</summary>
    private SettingsMessage CurrentSettings(string? notice)
    {
        var session = Session;
        List<string> modes = [StreamModes.Mirror];
        if (VirtualMonitor.IsDriverInstalled && !VirtualMonitor.IsRemoteSession)
            modes.Add(StreamModes.Extend);

        // The resolutions as this receiver would get them now; the one in use, never "automatic".
        IReadOnlyList<ResolutionChoice>? resolutions = null;
        var maxHeight = Profile.MaxHeight;
        if (session is not null)
        {
            resolutions = ResolutionsFor(session);
            var streaming = Target is { } t && Profile.IsExtend ? (t.Width & ~1, t.Height & ~1) : ((int, int)?)null;
            var inUse = resolutions.FirstOrDefault(r => r.MaxHeight == maxHeight)
                ?? (streaming is { } s ? resolutions.FirstOrDefault(r => (r.Width, r.Height) == s) : null)
                ?? resolutions.FirstOrDefault(r => r.Recommended);
            if (inUse is not null)
                maxHeight = inUse.MaxHeight;
        }

        // The virtual monitor's Windows scale, only in Estendi.
        int? scale = null;
        IReadOnlyList<int> scales = [];
        if (Profile.IsExtend && Target is { IsVirtual: true } monitor && DisplayScale.Get(monitor.DeviceName) is { } current)
        {
            scale = current.Current;
            scales = current.Available;
        }

        List<string> codecs = [VideoCodecs.H264];
        if (H264Encoder.HasHardwareHevc && session?.Receiver.Codecs?.Contains(VideoCodecs.Hevc) == true)
            codecs.Add(VideoCodecs.Hevc);

        return new SettingsMessage(
            Profile.Mode,
            ScreenToDuplicate()?.DeviceName,
            maxHeight,
            StreamFps(),
            Profile.BitrateMbps * 1000,
            new SettingsChoices(
                modes,
                _host.Screens.Select(m => new ScreenChoice(m.DeviceName, m.DisplayName)).ToList(),
                _host.Heights,
                FpsLimits().Allowed,
                _host.BitrateValues.Select(v => v * 1000).ToList(),
                resolutions,
                scales,
                codecs,
                Profile.IsExtend ? MonitorPositions.All : null,
                Profile.IsExtend ? MonitorOrientations.All : null),
            notice,
            scale,
            AudioHub.CodecFor(session) is null ? null : session is not null && _host.Audio.Has(session),
            _host.AllowTouch,
            UsbIpSetup.IsInstalled ? _host.Mic.IsRunning : null,
            _host.LowLatency,
            codecs.Contains(Profile.Codec) ? Profile.Codec : VideoCodecs.H264,
            Profile.IsExtend ? Profile.Position : null,
            Profile.IsExtend ? Profile.Orientation : null);
    }

    // ---- Input from the receiver ----

    /// <summary>"Usa il PC dal ricevitore" turned off: fingers still down, or a button held by a trackpad drag, would stay pressed.</summary>
    public void ReleaseInput()
    {
        if (Target is { } target)
            _touch?.SetTarget(target);
        _mouse?.ReleaseButtons();
    }

    private void OnTouch(TouchMessage touch)
    {
        if (!_host.AllowTouch)
            return;
        _touch?.Inject(touch);
        // The last finger lifted: the tap may have put the focus in a text field.
        if (touch.Pointers.Count > 0 && touch.Pointers.All(p => p.State == TouchStates.Up))
            CheckTextFocus();
    }

    private void OnMouse(MouseMessage mouse)
    {
        if (!_host.AllowTouch)
            return;
        _touch?.KeepCursor(); // the trackpad moved the cursor on purpose: a touch just before must not pull it back
        _mouse?.Inject(mouse);
        if (mouse.Action is MouseActions.Click or MouseActions.Up && mouse.Button is null or MouseButtons.Left)
            CheckTextFocus();
    }

    private void OnKey(KeyMessage key)
    {
        if (_host.AllowTouch)
            _host.Keyboard.Inject(key);
    }

    // ---- The receiver's keyboard opens by itself when a tap lands in a text field (feature textInput) ----

    private void CheckTextFocus()
    {
        if (Session is not { } session || Target is not { } target || !session.Receiver.Supports(Features.TextInput))
            return;
        var check = Interlocked.Increment(ref _textFocusCheck);
        _ = Task.Run(async () =>
        {
            try
            {
                await CheckTextFocusAsync(session, target, check);
            }
            catch (ObjectDisposedException)
            {
                // The stream ended meanwhile.
            }
        });
    }

    private async Task CheckTextFocusAsync(SenderSession session, MonitorInfo target, int check)
    {
        foreach (var wait in TextFocusChecksMs)
        {
            await Task.Delay(wait);
            if (check != Volatile.Read(ref _textFocusCheck)) // a newer tap took over
                return;
            if (TextFocusProbe.IsTextFieldFocused(target))
            {
                _textInputSent = true;
                session.SendTextInput(true);
                return;
            }
        }
        if (_textInputSent && check == Volatile.Read(ref _textFocusCheck))
        {
            _textInputSent = false;
            session.SendTextInput(false);
        }
    }

    private void OnStats(SenderStats s) => OnUi(() =>
    {
        var parts = new List<string> { $"{s.SentFps:0} fps", $"{s.Mbps:0.0} Mbit/s" };
        if (s.DescribeLatency() is { } latency)
            parts.Add(latency);
        if (s.CeilingKbps > 0 && s.TargetKbps < s.CeilingKbps)
            parts.Add($"qualità adattata alla rete: {s.TargetKbps / 1000.0:0.#} di {s.CeilingKbps / 1000} Mbit/s");
        if (s.RoundTripMs is { } rtt)
            parts.Add($"rete {rtt:0} ms");
        if (s.ReceiverFps is { } fps)
            parts.Add($"ricevitore {fps:0} fps");
        if (s.DroppedFrames > 0)
            parts.Add($"{s.DroppedFrames} scartati");
        Receiver.Stats = string.Join(" · ", parts);
        _host.OnStateChanged(this);
    });

    public void SetAdaptiveBitrate(bool value)
    {
        if (Session is { } session)
            session.AdaptBitrate = value;
    }

    private static string Describe(Exception ex, ReceiverItem receiver) => ex switch
    {
        System.Net.WebSockets.WebSocketException or System.Net.Sockets.SocketException or System.Net.Http.HttpRequestException =>
            $"{receiver.Name} non risponde su {receiver.Address}. Controlla che l'app Altrove sia aperta sul ricevitore e che siate sulla stessa rete.",
        TimeoutException => $"{receiver.Name} non ha risposto in tempo.",
        _ => ex.Message,
    };
}
