using System.Runtime;
using System.Collections.ObjectModel;
using System.Windows;
using Altrove.Capture;
using Altrove.Capture.Input;
using Altrove.Capture.Microphone;
using Altrove.Capture.VirtualDisplay;
using Altrove.Core.Discovery;
using Altrove.Core.Protocol;
using Altrove.Core.Streaming;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Altrove.App;

public sealed partial class ReceiverItem : ObservableObject
{
    public required string Id { get; init; }
    public bool IsManual { get; init; }

    // A receiver found again with another address keeps its entry (and the stream going to it).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Address), nameof(Detail))]
    private string _host = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Address), nameof(Detail))]
    private int _port;

    [ObservableProperty]
    private string _name = "";

    [ObservableProperty]
    private bool _isOnline;

    /// <summary>The stream to this receiver, if any (several receivers can stream at once).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive), nameof(Activity))]
    private SessionState _state = SessionState.Idle;

    /// <summary>What its stream is doing, or how the last one ended.</summary>
    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private string _stats = "";

    public string Address => Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
    public string Detail => IsManual ? $"{Address} · aggiunto a mano" : $"{Address} · trovato in rete";
    public bool IsActive => State != SessionState.Idle;

    public string Activity => State switch
    {
        SessionState.Connecting => "Collegamento…",
        SessionState.Streaming => "In trasmissione",
        SessionState.Reconnecting => "Riprovo a collegarmi…",
        _ => "",
    };
}

/// <summary>One pill in a row of choices (screen, resolution, frame rate, bitrate).</summary>
public sealed partial class Choice<T> : ObservableObject
{
    public required string Label { get; init; }
    public required T Value { get; init; }

    /// <summary>False for a choice the selected receiver cannot have now (e.g. 120 fps on a 60 Hz screen).</summary>
    [ObservableProperty]
    private bool _isAvailable = true;

    /// <summary>The tooltip: what the choice does, or why it is not available.</summary>
    [ObservableProperty]
    private string? _hint;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// The window: the receivers, the choices of the selected one (each receiver has its own, remembered) and the
/// choices shared by all. Each receiver streaming has its <see cref="ReceiverStream"/>; several can stream at once.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable, IStreamHost
{
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly MdnsBrowser _browser = new();
    private readonly Dictionary<string, ReceiverStream> _streams = [];
    private readonly AudioHub _audio = new();
    private readonly MicHub _mic = new();
    private readonly SemaphoreSlim _displayLock = new(1, 1);
    // With Altrove's service installed, the virtual display's device is on only while this is held (see
    // VirtualDisplayService): from the first stream in Estendi to the last one leaving it.
    private VirtualDisplayService.Lease? _virtualLease;
    // Streams between turning the device on and having their monitor: the lease must not go meanwhile.
    private int _virtualAttaching;
    private bool _loadingProfile;
    private bool _choiceQueued;
    private string _generalStatus = "Scegli un ricevitore e premi Trasmetti.";
    private bool _generalError;

    public MainViewModel()
    {
        foreach (var address in _settings.ManualAddresses)
            AddManual(address, save: false);

        // A virtual monitor left on the desktop by a crash: take it off before anything else, unless it is the
        // only screen Windows has (no monitor plugged in or turned on): that one stays, to be duplicated.
        DetachStrayVirtualMonitor();
        // And the driver back to one monitor, if Altrove last closed with more (two receivers in Estendi).
        _ = ShrinkVirtualMonitorsAsync();

        RefreshMonitors();
        // Altrove lives on in the notification area: screens plugged in, unplugged or turned on later must show up.
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        ModeChoices.Add(new Choice<string> { Label = "Duplica", Value = StreamModes.Mirror });
        ModeChoices.Add(new Choice<string> { Label = "Estendi", Value = StreamModes.Extend });
        foreach (var choice in ModeChoices)
            choice.PropertyChanged += (_, _) => OnPropertyChanged(nameof(IsExtend));

        foreach (var (label, value) in new[] { ("Automatica", 0), ("2160p", 2160), ("1440p", 1440), ("1080p", 1080), ("720p", 720) })
            ResolutionChoices.Add(new Choice<int> { Label = label, Value = value });

        // Each receiver gets up to what its screen and the PC's screen show: see ReceiverStream.FpsLimits.
        foreach (var fps in new[] { 30, 60, 90, 120 })
            FpsChoices.Add(new Choice<int> { Label = $"{fps} fps", Value = fps });

        foreach (var mbps in new[] { 6, 12, 20, 30 })
            BitrateChoices.Add(new Choice<int> { Label = $"{mbps} Mbit/s", Value = mbps });

        CodecChoices.Add(new Choice<string> { Label = "H.264", Value = VideoCodecs.H264 });
        var hevc = H264Encoder.HasHardwareHevc;
        CodecChoices.Add(new Choice<string>
        {
            Label = "HEVC (H.265)",
            Value = VideoCodecs.Hevc,
            IsAvailable = hevc,
            Hint = hevc
                ? "Più nitido a parità di bitrate. Se il ricevitore non lo decodifica, Altrove trasmette in H.264."
                : "La scheda video di questo PC non ha un encoder HEVC.",
        });

        foreach (var position in MonitorPositions.All)
            PositionChoices.Add(new Choice<string> { Label = PositionLabel(position), Value = position });
        OrientationChoices.Add(new Choice<string> { Label = "Orizzontale", Value = MonitorOrientations.Landscape });
        OrientationChoices.Add(new Choice<string> { Label = "Verticale", Value = MonitorOrientations.Portrait });

        _softwareEncoder = _settings.SoftwareEncoder;
        _allowTouch = _settings.AllowTouch;
        _sendAudio = _settings.SendAudio;
        _useTabletMic = _settings.UseTabletMic;
        _adaptiveBitrate = _settings.AdaptiveBitrate;
        _lowLatency = _settings.LowLatency;
        _receiverDrawsCursor = _settings.ReceiverDrawsCursor;
        Pairing = new PcPairing(_settings);
        _selectedReceiver = Receivers.FirstOrDefault(r => r.Id == _settings.LastReceiverId);
        ApplyLightDefaults();
        LoadProfile(_settings.ProfileFor(_selectedReceiver?.Id));

        // A choice applies to the selected receiver, at once if it is streaming.
        foreach (var choice in AllChoices())
            choice.PropertyChanged += OnChoiceChanged;
        foreach (var collection in new System.Collections.Specialized.INotifyCollectionChanged[] { ResolutionChoices, MonitorChoices })
            collection.CollectionChanged += (_, e) =>
            {
                foreach (var added in e.NewItems?.OfType<ObservableObject>() ?? [])
                    added.PropertyChanged += OnChoiceChanged;
            };

        _browser.Changed += found => Application.Current?.Dispatcher.BeginInvoke(() => Merge(found));
        _browser.Start();
        _ = ProbeManualAddressesAsync(_probing.Token);
        _ = CheckForUpdatesInBackgroundAsync();
    }

    /// <summary>
    /// Once, at the first run: a PC whose graphics card cannot encode video (old or basic integrated graphics, a VM)
    /// encodes on the processor, so new receivers start from 720p, 30 fps and 6 Mbit/s instead of the screen's size at
    /// 60. Everything can still be raised by hand.
    /// </summary>
    private void ApplyLightDefaults()
    {
        if (_settings.EncoderChecked)
            return;
        _settings.EncoderChecked = true;
        if (_settings.Profiles.Count == 0 && !H264Encoder.HasHardwareH264)
        {
            (_settings.MaxHeight, _settings.Fps, _settings.BitrateMbps) = (720, 30, 6);
            _generalStatus = "Questo PC non ha un encoder video nella scheda grafica: Altrove parte da 720p a 30 fps per non " +
                "pesare sul processore. Puoi alzarli tu.";
        }
        _settings.Save();
    }

    private IEnumerable<ObservableObject> AllChoices() => ModeChoices.Cast<ObservableObject>().Concat(MonitorChoices)
        .Concat(ResolutionChoices).Concat(FpsChoices).Concat(BitrateChoices).Concat(CodecChoices).Concat(PositionChoices).Concat(OrientationChoices);

    private static string PositionLabel(string position) => position switch
    {
        MonitorPositions.Left => "A sinistra",
        MonitorPositions.Above => "Sopra",
        MonitorPositions.Below => "Sotto",
        _ => "A destra",
    };

    // ---- Addresses typed by hand: nothing announces them, so ask them ----

    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan QuietProbeInterval = TimeSpan.FromSeconds(30);
    private readonly CancellationTokenSource _probing = new();
    private CancellationTokenSource? _probeNap;
    private bool _windowShown = true;

    /// <summary>
    /// The window is on screen (not hidden in the notification area nor minimised). While it is not and nothing streams,
    /// nobody looks at the receivers list: discovery and the dots of typed addresses slow down, to spare weaker PCs.
    /// </summary>
    public void SetWindowShown(bool shown)
    {
        if (_windowShown == shown)
            return;
        _windowShown = shown;
        UpdateQuiet();
    }

    private bool Quiet => !_windowShown && _streams.Count == 0;

    private void UpdateQuiet()
    {
        // While anything streams the GC avoids full blocking collections (background ones only): a pause of
        // several ms in the middle of the pipeline is a frame late on the receiver. Back to normal when idle.
        var latency = _streams.Count > 0 ? GCLatencyMode.SustainedLowLatency : GCLatencyMode.Interactive;
        if (GCSettings.LatencyMode != latency)
            GCSettings.LatencyMode = latency;
        _browser.Quiet = Quiet;
        if (!Quiet)
            _probeNap?.Cancel(); // the dots up to date as soon as the window shows
    }

    /// <summary>Lights the dot of a typed address while something answers on its port, like a receiver found by itself.</summary>
    private async Task ProbeManualAddressesAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            // Those streaming are online by definition; leave their connections alone.
            var items = Receivers.Where(r => r.IsManual).ToList();
            var results = await Task.WhenAll(items.Select(async item =>
                item.IsActive || await ReceiverProbe.IsReachableAsync(item.Host, item.Port, ReceiverProbe.DefaultTimeout, token)));
            for (var i = 0; i < items.Count; i++)
                items[i].IsOnline = results[i];
            using var nap = CancellationTokenSource.CreateLinkedTokenSource(token);
            _probeNap = nap;
            try
            {
                await Task.Delay(Quiet ? QuietProbeInterval : ProbeInterval, nap.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
            }
            catch (OperationCanceledException)
            {
                return;
            }
            finally
            {
                _probeNap = null;
            }
        }
    }

    // ---- The PC's screens ----

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) =>
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            // While streaming the list stays as it is: Estendi's own monitors come and go, and a change of
            // screen goes through the choices like any other. But Windows gives the screens new handles: every
            // stream picks its screen up again (a second receiver arriving or leaving froze the first one's picture).
            if (_streams.Count > 0)
            {
                foreach (var stream in _streams.Values.ToList())
                    stream.OnDesktopChanged();
                return;
            }
            // The virtual monitor is there only while Estendi streams. Windows can put it back by itself, e.g.
            // when a monitor wakes up and it restores the layout it remembers with all screens extended.
            DetachStrayVirtualMonitor();
            RefreshMonitors();
        });

    /// <summary>
    /// Once nothing streams, the virtual monitors made for more receivers go away for good: the driver goes back to
    /// one (its minimum), which stays off the desktop. Holds <see cref="_displayLock"/>, so a stream starting meanwhile
    /// waits for the reload and then makes the monitors it needs.
    /// </summary>
    private async Task ShrinkVirtualMonitorsAsync()
    {
        // With the service the device goes off instead, monitors and all; the next start writes the count it needs.
        if (_disposing || !VirtualMonitor.IsDriverInstalled || VirtualDisplayService.IsInstalled)
            return;
        await _displayLock.WaitAsync();
        try
        {
            if (_streams.Count > 0 || _disposing)
                return;
            if (!await Task.Run(VirtualMonitor.ShrinkToOne))
                return;
            App.Log("Driver dello schermo virtuale riportato a 1 schermo.");
            // Windows may put the re-created monitor on the desktop: off it goes once it shows up.
            await Task.Delay(1500);
            if (_streams.Count == 0)
                DetachStrayVirtualMonitor();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
        {
            App.Log($"Driver dello schermo virtuale non riportato a 1 schermo: {ex.Message}");
        }
        finally
        {
            _displayLock.Release();
        }
    }

    private static void DetachStrayVirtualMonitor()
    {
        try
        {
            if (VirtualMonitor.Detach())
                App.Log("Schermo virtuale staccato: c'era senza Estendi.");
        }
        catch (InvalidOperationException ex)
        {
            App.Log($"Schermo virtuale non staccato: {ex.Message}");
        }
    }

    /// <summary>
    /// Reads the screens again, keeping the chosen one if it is still there. The virtual monitors are Estendi's
    /// business, never a screen to duplicate, unless one is the only screen on the desktop: a PC with no monitor
    /// turned on shows its desktop there, and the receiver can only duplicate that.
    /// </summary>
    private void RefreshMonitors()
    {
        var all = Monitors.List();
        var monitors = all.Where(m => !m.IsVirtual).ToList();
        if (monitors.Count == 0)
            monitors = all.ToList();
        var chosen = Selected(MonitorChoices)?.DeviceName ?? _settings.ProfileFor(SelectedReceiver?.Id).Monitor ?? _settings.LastMonitor;
        if (MonitorChoices.Select(c => c.Value with { Handle = IntPtr.Zero }).SequenceEqual(monitors.Select(m => m with { Handle = IntPtr.Zero })))
        {
            // Same screens: only the handles may be stale.
            if (Selected(MonitorChoices) is null)
                SelectQuietly(MonitorChoices, MonitorChoices.FirstOrDefault(c => c.Value.DeviceName == chosen) ?? MonitorChoices.FirstOrDefault());
            return;
        }
        App.Log(monitors.Count == 0
            ? "Windows non elenca nessuno schermo."
            : $"Schermi: {string.Join("; ", monitors.Select(m => $"{m.DeviceName} {m.DisplayName}"))}.");
        App.Log("Uscite video: " + string.Join("; ", DisplaySettings.List().Where(d => d.MonitorId.Length > 0)
            .Select(d => $"{d.Name} {d.AdapterId} {d.MonitorId}{(d.AttachedToDesktop ? " (sul desktop)" : "")}"))
            + $". Schermo virtuale: {(VirtualMonitor.IsOnDesktop ? (VirtualMonitor.IsDuplicating() ? "duplica un altro schermo" : "estende il desktop") : "staccato")}"
            + $", dispositivo {VirtualDisplayService.DeviceState}, servizio {(VirtualDisplayService.InstalledRevision is { } revision ? $"revisione {revision}" : "non installato")}.");
        _loadingProfile = true;
        try
        {
            MonitorChoices.Clear();
            foreach (var monitor in monitors)
                MonitorChoices.Add(new Choice<MonitorInfo> { Label = monitor.DisplayName, Value = monitor });
            Select(MonitorChoices, MonitorChoices.FirstOrDefault(c => c.Value.DeviceName == chosen) ?? MonitorChoices.FirstOrDefault());
        }
        finally
        {
            _loadingProfile = false;
        }
    }

    // ---- The selected receiver's choices (its profile) ----

    /// <summary>The chips show this profile; changing them does not count as a change of the user's.</summary>
    private void LoadProfile(ReceiverProfile profile)
    {
        _loadingProfile = true;
        try
        {
            Select(ModeChoices, ModeChoices.FirstOrDefault(c => c.Value == profile.Mode) ?? ModeChoices[0]);
            if (MonitorChoices.FirstOrDefault(c => c.Value.DeviceName == profile.Monitor) is { } screen)
                Select(MonitorChoices, screen);
            else if (Selected(MonitorChoices) is null)
                Select(MonitorChoices, MonitorChoices.FirstOrDefault());
            SelectHeight(profile.MaxHeight);
            Select(FpsChoices, FpsChoices.FirstOrDefault(c => c.Value == profile.Fps) ?? FpsChoices.First(c => c.Value == 60));
            Select(BitrateChoices, BitrateChoices.FirstOrDefault(c => c.Value == profile.BitrateMbps) ?? BitrateChoices[1]);
            Select(CodecChoices, CodecChoices.FirstOrDefault(c => c.Value == profile.Codec && c.IsAvailable) ?? CodecChoices[0]);
            Select(PositionChoices, PositionChoices.FirstOrDefault(c => c.Value == profile.Position) ?? PositionChoices[0]);
            Select(OrientationChoices, OrientationChoices.FirstOrDefault(c => c.Value == profile.Orientation) ?? OrientationChoices[0]);
        }
        finally
        {
            _loadingProfile = false;
        }
        OnPropertyChanged(nameof(IsExtend));
    }

    /// <summary>The profile the chips show, for the selected receiver.</summary>
    private ReceiverProfile CurrentProfile()
    {
        var stored = _settings.ProfileFor(SelectedReceiver?.Id);
        return new ReceiverProfile(
            Selected(ModeChoices) ?? StreamModes.Mirror,
            Selected(MonitorChoices)?.DeviceName ?? stored.Monitor,
            Selected(ResolutionChoices),
            Selected(FpsChoices),
            Selected(BitrateChoices),
            Selected(CodecChoices) ?? VideoCodecs.H264,
            Selected(PositionChoices) ?? MonitorPositions.Right,
            stored.Scale,
            Selected(OrientationChoices) ?? MonitorOrientations.Landscape);
    }

    /// <summary>Settings can be changed while idle and while streaming, not while connecting or reconnecting.</summary>
    public bool CanChangeChoices => State is SessionState.Idle or SessionState.Streaming;

    private void OnChoiceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != "IsSelected" || _loadingProfile || _choiceQueued)
            return;
        // After the current event: one change of chip unselects one and selects another.
        _choiceQueued = true;
        Application.Current?.Dispatcher.BeginInvoke(ApplyChoices);
    }

    private void ApplyChoices()
    {
        _choiceQueued = false;
        var profile = CurrentProfile();
        if (SelectedReceiver is not { } receiver)
        {
            _settings.Remember(null, profile);
            return;
        }
        if (profile == _settings.ProfileFor(receiver.Id) && !_streams.ContainsKey(receiver.Id))
            return;
        _settings.Remember(receiver.Id, profile);
        if (_streams.TryGetValue(receiver.Id, out var stream) && stream.State == SessionState.Streaming)
            _ = stream.ApplyAsync(profile);
    }

    partial void OnSelectedReceiverChanged(ReceiverItem? value)
    {
        LoadProfile(_streams.TryGetValue(value?.Id ?? "", out var stream) ? stream.Profile : _settings.ProfileFor(value?.Id));
        RefreshView();
    }

    // ---- What the window shows: the selected receiver's stream ----

    private void RefreshView()
    {
        var item = SelectedReceiver;
        State = item?.State ?? SessionState.Idle;
        var own = item is { Status.Length: > 0 };
        Status = own ? item!.Status : _generalStatus;
        HasError = own ? item!.HasError : _generalError;
        Stats = item?.Stats ?? "";
        RefreshFpsChoices(item);
        OnPropertyChanged(nameof(TrayText));
        OnPropertyChanged(nameof(CanStopAll));
        StopAllCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// The frame rates the selected receiver can have, known once it streams (its screen's refresh rate comes with
    /// the connection); before that every chip is available, and the stream takes the highest it can up to the one chosen.
    /// </summary>
    private void RefreshFpsChoices(ReceiverItem? item)
    {
        (IReadOnlyList<int> Allowed, string? Why)? limits = item is not null && _streams.TryGetValue(item.Id, out var stream) ? stream.FpsLimits() : null;
        foreach (var chip in FpsChoices)
        {
            chip.IsAvailable = limits?.Allowed.Contains(chip.Value) ?? true;
            chip.Hint = chip.IsAvailable
                ? chip.Value > 60 ? "Più fluido, se lo schermo del ricevitore e quello del PC arrivano a questa frequenza." : null
                : limits?.Why;
        }
    }

    /// <summary>A message about the selected receiver (or about Altrove, with none selected).</summary>
    private void Say(string message, bool error = false)
    {
        if (SelectedReceiver is { } receiver)
        {
            receiver.Status = message;
            receiver.HasError = error;
        }
        else
        {
            _generalStatus = message;
            _generalError = error;
        }
        RefreshView();
    }

    private void ShowError(string message) => Say(message, error: true);

    // ---- Updates (Velopack, from the GitHub releases) ----

    private readonly UpdateService _updates = new();
    private bool _restartAfterUpdate;

    /// <summary>The window closes so the updater can replace the app and start it again.</summary>
    public event EventHandler? UpdateRestartRequested;

    public string AppVersion => $"versione {UpdateService.CurrentVersion}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUpdateReady), nameof(UpdateLabel), nameof(CanLookForUpdates))]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    private string? _updateReadyVersion;

    public bool IsUpdateReady => UpdateReadyVersion is not null;

    /// <summary>The check button shows until a new version is downloaded; then the update button takes its place.</summary>
    public bool CanLookForUpdates => !IsUpdateReady;
    public string UpdateLabel => $"Aggiorna alla {UpdateReadyVersion}";

    /// <summary>What the update in the background is doing, under the version; null when there is nothing to say.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateStatus))]
    private string? _updateStatus;

    public bool HasUpdateStatus => UpdateStatus is not null;

    // Left in the notification area for days, Altrove still looks for updates now and then.
    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(6);

    /// <summary>Downloads a newer release after start-up and then every few hours, saying each step under the version.</summary>
    private async Task CheckForUpdatesInBackgroundAsync()
    {
        if (!_updates.CanUpdate)
            return; // a build folder or the test zip: never updates itself
        while (UpdateReadyVersion is null)
        {
            await CheckForUpdatesOnceAsync();
            if (UpdateReadyVersion is null)
                await Task.Delay(UpdateCheckInterval);
        }
    }

    /// <summary>The button under the version: checks now, without waiting for the next check in the background.</summary>
    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private async Task CheckForUpdates()
    {
        if (!_updates.CanUpdate)
        {
            UpdateStatus = "Questa copia non si aggiorna da sola: installa Altrove con Altrove-win-Setup.exe da GitHub.";
            return;
        }
        await CheckForUpdatesOnceAsync();
    }

    private bool CanCheckForUpdates() => !_checkingUpdates && UpdateReadyVersion is null;

    private bool _checkingUpdates;

    private void SetCheckingUpdates(bool value) => Application.Current?.Dispatcher.Invoke(() =>
    {
        _checkingUpdates = value;
        CheckForUpdatesCommand.NotifyCanExecuteChanged();
    });

    private async Task CheckForUpdatesOnceAsync()
    {
        // The button and the check every few hours never run at the same time.
        if (_checkingUpdates)
            return;
        SetCheckingUpdates(true);
        void Say(string? text) => Application.Current?.Dispatcher.BeginInvoke(() => UpdateStatus = text);
        Say("Controllo aggiornamenti…");
        try
        {
            var newVersion = "";
            var lastPercent = -1;
            var version = await _updates.DownloadLatestAsync(
                found =>
                {
                    newVersion = found;
                    Say($"Trovata la {found}: la scarico…");
                },
                percent =>
                {
                    if (percent == lastPercent)
                        return;
                    lastPercent = percent;
                    Say($"Scarico la {newVersion}… {percent}%");
                });
            if (version is null)
            {
                Say($"È l'ultima versione (controllato alle {DateTime.Now:HH:mm}).");
                return;
            }
            await (Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                UpdateReadyVersion = version;
                UpdateStatus = $"La {version} è scaricata: si installa quando esci da Altrove.";
            }).Task ?? Task.CompletedTask);
        }
        catch (Exception ex)
        {
            App.Log($"Controllo aggiornamenti non riuscito: {ex.Message}");
            Say($"Controllo aggiornamenti non riuscito: riprovo più tardi.");
        }
        finally
        {
            SetCheckingUpdates(false);
        }
    }

    /// <summary>Windows' Miracast panel (Win+K), for a TV or a Fire TV in its screen mirroring mode.</summary>
    [RelayCommand]
    private void CastToTv()
    {
        if (!CastPanel.HasWifi())
        {
            ShowError("Questo PC non ha il Wi-Fi, che serve a Miracast. Proietta dal tablet: Altrove sul tablet → «Proietta su TV».");
            return;
        }
        try
        {
            CastPanel.Open();
        }
        catch (Exception ex)
        {
            App.Log($"Win+K non riuscito: {ex.Message}");
            ShowError("Apri «Trasmetti» con Win+K.");
        }
    }

    [RelayCommand]
    private void RestartToUpdate()
    {
        if (!IsUpdateReady)
            return;
        _restartAfterUpdate = true;
        UpdateRestartRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>On exit, after the receiver got its goodbye: the updater takes over once this process is gone.</summary>
    private void ApplyDownloadedUpdate()
    {
        try
        {
            _updates.ApplyAfterExit(_restartAfterUpdate);
        }
        catch (Exception ex)
        {
            // Velopack applies a downloaded package at the next start anyway.
            App.Log($"Aggiornamento non avviato: {ex.Message}");
        }
    }

    public ObservableCollection<ReceiverItem> Receivers { get; } = [];
    public ObservableCollection<Choice<MonitorInfo>> MonitorChoices { get; } = [];
    public ObservableCollection<Choice<string>> ModeChoices { get; } = [];
    public ObservableCollection<Choice<int>> ResolutionChoices { get; } = [];
    public ObservableCollection<Choice<int>> FpsChoices { get; } = [];
    public ObservableCollection<Choice<int>> BitrateChoices { get; } = [];
    public ObservableCollection<Choice<string>> CodecChoices { get; } = [];
    public ObservableCollection<Choice<string>> PositionChoices { get; } = [];
    public ObservableCollection<Choice<string>> OrientationChoices { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartStopCommand))]
    [NotifyPropertyChangedFor(nameof(CanRemoveSelected), nameof(ChoicesTitle))]
    private ReceiverItem? _selectedReceiver;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddAddressCommand))]
    private string _manualAddress = "";

    /// <summary>The selected receiver's stream.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartStopLabel), nameof(IsIdle), nameof(CanChangeChoices))]
    [NotifyCanExecuteChangedFor(nameof(StartStopCommand))]
    private SessionState _state = SessionState.Idle;

    [ObservableProperty]
    private string _status = "Scegli un ricevitore e premi Trasmetti.";

    [ObservableProperty]
    private string _stats = "";

    [ObservableProperty]
    private bool _hasError;

    public bool IsIdle => State == SessionState.Idle;

    /// <summary>The notification area icon's tooltip.</summary>
    public string TrayText => _streams.Count switch
    {
        0 => "Altrove",
        1 => $"Altrove – {_streams.Values.First().Receiver.Status}",
        _ => $"Altrove – in trasmissione su {string.Join(", ", _streams.Values.Select(s => s.Name))}",
    };

    /// <summary>True the first time only: then the window says once that X leaves Altrove running.</summary>
    public bool TakeTrayHint()
    {
        if (_settings.TrayHintShown)
            return false;
        _settings.TrayHintShown = true;
        _settings.Save();
        return true;
    }

    /// <summary>Estendi chosen: the screen row does not apply, a new monitor of the receiver's size is made.</summary>
    public bool IsExtend => Selected(ModeChoices) == StreamModes.Extend;
    public bool CanRemoveSelected => SelectedReceiver?.IsManual == true && !SelectedReceiver.IsActive;
    public string ChoicesTitle => SelectedReceiver is { } receiver ? $"PER {receiver.Name.ToUpperInvariant()}" : "PER IL RICEVITORE SCELTO";
    public string StartStopLabel => State switch
    {
        SessionState.Idle => "Trasmetti",
        SessionState.Connecting => "Annulla",
        SessionState.Reconnecting => "Annulla",
        _ => "Ferma",
    };

    public bool HasReceivers => Receivers.Count > 0;

    // ---- Choices shared by all receivers ----

    [ObservableProperty]
    private bool _softwareEncoder;

    partial void OnSoftwareEncoderChanged(bool value)
    {
        _settings.SoftwareEncoder = value;
        _settings.Save();
        RefreshView(); // the software encoder stops at 60 fps (ReceiverStream.FpsLimits)
        RefreshAllStreams();
    }

    /// <summary>The bitrate goes down when the network falls behind, and back up to the chosen one.</summary>
    [ObservableProperty]
    private bool _adaptiveBitrate;

    partial void OnAdaptiveBitrateChanged(bool value)
    {
        _settings.AdaptiveBitrate = value;
        _settings.Save();
        foreach (var stream in _streams.Values)
            stream.SetAdaptiveBitrate(value);
    }

    /// <summary>
    /// "Riduci la latenza al minimo": the encoder's fastest preset, a short send queue, and on the
    /// receiver Wi-Fi kept awake, a short queue and a tighter decoder loop. While streaming it restarts the streams.
    /// </summary>
    [ObservableProperty]
    private bool _lowLatency;

    partial void OnLowLatencyChanged(bool value)
    {
        _settings.LowLatency = value;
        _settings.Save();
        RefreshAllStreams();
    }

    /// <summary>
    /// A receiver that can draw the PC's pointer itself, with the exact shape Windows shows: it moves as soon as the
    /// mouse does, without waiting for the video.
    /// </summary>
    [ObservableProperty]
    private bool _receiverDrawsCursor;

    partial void OnReceiverDrawsCursorChanged(bool value)
    {
        _settings.ReceiverDrawsCursor = value;
        _settings.Save();
        RefreshAllStreams();
    }

    /// <summary>The streams start their picture again if a shared choice they use changed (after the current event).</summary>
    private void RefreshAllStreams() => Application.Current?.Dispatcher.BeginInvoke(() =>
    {
        foreach (var stream in _streams.Values.ToList())
            _ = stream.RefreshAsync();
    });

    private void SendSettingsToAll()
    {
        foreach (var stream in _streams.Values)
            stream.SendSettings();
    }

    /// <summary>The receivers may work the PC by touch (taps become clicks on the streamed screen).</summary>
    [ObservableProperty]
    private bool _allowTouch;

    partial void OnAllowTouchChanged(bool value)
    {
        _settings.AllowTouch = value;
        _settings.Save();
        foreach (var stream in _streams.Values)
        {
            if (!value)
                stream.ReleaseInput();
            stream.SendSettings();
        }
    }

    /// <summary>The PC's sound goes to the receivers too (those that can play it).</summary>
    [ObservableProperty]
    private bool _sendAudio;

    partial void OnSendAudioChanged(bool value)
    {
        _settings.SendAudio = value;
        _settings.Save();
        // While streaming, from the PC or from a receiver's panel: on or off at once.
        foreach (var stream in _streams.Values)
        {
            if (stream.Session is not { } session || stream.State != SessionState.Streaming)
                continue;
            if (value)
                _audio.Add(session);
            else
                _audio.Remove(session);
        }
        SendSettingsToAll();
    }

    // ---- The receiver's microphone as "Microfono Altrove" ----

    /// <summary>The tablet's microphone becomes a Windows microphone (needs usbip-win2, installed once).</summary>
    [ObservableProperty]
    private bool _useTabletMic;

    partial void OnUseTabletMicChanged(bool value)
    {
        _settings.UseTabletMic = value;
        _settings.Save();
        if (value && !UsbIpSetup.IsInstalled)
        {
            _ = InstallMicAsync();
            return;
        }
        ApplyMic();
        SendSettingsToAll();
    }

    /// <summary>The bridge runs while something streams with the box ticked and usbip-win2 installed.</summary>
    private void ApplyMic() => _mic.Apply(UseTabletMic && UsbIpSetup.IsInstalled && _streams.Values.Any(s => s.Session is not null));

    /// <summary>
    /// The first time: explain, then install the bundled usbip-win2 drivers through an elevated copy of Altrove
    /// (Windows asks for permission). Nothing is downloaded.
    /// </summary>
    private async Task InstallMicAsync()
    {
        var answer = MessageBox.Show(
            "Per usare il microfono del tablet nelle app del PC (Teams, Discord, Zoom…) Altrove crea un «Microfono Altrove». " +
            "Gli servono i driver di usbip-win2, un componente open source firmato da Microsoft, già compreso in Altrove.\n\n" +
            "Durante l'installazione le porte USB 3 si fermano per un attimo. Windows chiederà il permesso di amministratore. Procedo?",
            "Altrove – microfono", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            UseTabletMic = false;
            return;
        }
        var previous = Status;
        try
        {
            Status = "Installo il microfono…";
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, App.InstallMicArgument)
            {
                Verb = "runas",
                UseShellExecute = true,
            })!;
            await process.WaitForExitAsync();
            Status = previous;
            if ((process.ExitCode != 0 && process.ExitCode != App.ExitRestartNeeded) || !UsbIpSetup.IsInstalled)
            {
                UseTabletMic = false;
                ShowError("L'installazione del microfono non è riuscita.");
                return;
            }
            if (process.ExitCode == App.ExitRestartNeeded)
                MessageBox.Show("Il microfono è installato. Riavvia Windows prima di usarlo.", "Altrove – microfono");
            ApplyMic();
            SendSettingsToAll();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Status = previous;
            UseTabletMic = false;
            ShowError("Installazione annullata: senza il permesso di Windows il microfono del tablet non è disponibile.");
        }
    }

    private void Merge(IReadOnlyList<DiscoveredReceiver> found)
    {
        var ids = found.Select(f => f.Id).ToHashSet();
        // The selected one stays while it is away, unless the same device is listed again under another id
        // (first seen by address alone, then with its own id): then the selection moves to that entry.
        var moved = SelectedReceiver is { IsManual: false, IsActive: false } selected && !ids.Contains(selected.Id)
            ? found.FirstOrDefault(f => f.Host == selected.Host && f.Port == selected.Port)
            : null;
        // One streaming stays too: it is trying to reconnect, or its stream goes on while discovery missed an answer.
        foreach (var gone in Receivers.Where(r => !r.IsManual && !r.IsActive && !ids.Contains(r.Id) && (r != SelectedReceiver || moved is not null)).ToList())
            Receivers.Remove(gone);
        foreach (var item in Receivers.Where(r => !r.IsManual))
            item.IsOnline = ids.Contains(item.Id);
        foreach (var receiver in found)
        {
            var existing = Receivers.FirstOrDefault(r => !r.IsManual && r.Id == receiver.Id);
            if (existing is not null)
            {
                // Same entry even with a new address: a stream to it reconnects there.
                existing.Name = receiver.Name;
                existing.Host = receiver.Host;
                existing.Port = receiver.Port;
                if (receiver == moved)
                    SelectedReceiver = existing;
                continue;
            }
            var item = new ReceiverItem { Id = receiver.Id, Host = receiver.Host, Port = receiver.Port, Name = receiver.Name, IsOnline = true };
            Receivers.Insert(Receivers.Count(r => !r.IsManual), item);
            if (receiver == moved || (SelectedReceiver is null && receiver.Id == _settings.LastReceiverId))
                SelectedReceiver = item;
        }
        OnPropertyChanged(nameof(HasReceivers));
    }

    private bool CanAddAddress() => ReceiverAddress.TryParse(ManualAddress, out _, out _);

    [RelayCommand(CanExecute = nameof(CanAddAddress))]
    private void AddAddress()
    {
        if (AddManual(ManualAddress, save: true) is { } item)
        {
            SelectedReceiver = item;
            ManualAddress = "";
        }
    }

    private ReceiverItem? AddManual(string text, bool save)
    {
        if (!ReceiverAddress.TryParse(text, out var host, out var port))
            return null;
        var id = $"manual:{host}:{port}";
        var existing = Receivers.FirstOrDefault(r => r.Id == id);
        if (existing is not null)
            return existing;
        var item = new ReceiverItem { Id = id, Host = host, Port = port, IsManual = true, Name = host };
        Receivers.Add(item);
        if (save)
        {
            _settings.ManualAddresses.Add(item.Address);
            _settings.Save();
        }
        OnPropertyChanged(nameof(HasReceivers));
        return item;
    }

    [RelayCommand]
    private void RemoveSelected()
    {
        if (SelectedReceiver is not { IsManual: true, IsActive: false } item)
            return;
        Receivers.Remove(item);
        _settings.ManualAddresses.RemoveAll(a => a == item.Address);
        _settings.Save();
        SelectedReceiver = null;
        OnPropertyChanged(nameof(HasReceivers));
    }

    private bool CanStartStop() => SelectedReceiver is not null;

    public PcPairing Pairing { get; }

    /// <summary>The button acts on the selected receiver: starts its stream, or cancels or stops it.</summary>
    [RelayCommand(CanExecute = nameof(CanStartStop))]
    private async Task StartStop()
    {
        if (SelectedReceiver is not { } receiver)
            return;
        if (_streams.TryGetValue(receiver.Id, out var running))
        {
            await running.CancelOrStopAsync();
            return;
        }

        RefreshMonitors();
        var profile = CurrentProfile();
        // Estendi makes its own screen; only Duplica needs one of the PC's.
        if (!profile.IsExtend && MonitorChoices.Count == 0)
        {
            ShowError("Windows non vede nessuno schermo da duplicare: controlla che il monitor del PC sia acceso e collegato, oppure scegli Estendi.");
            return;
        }
        _settings.Remember(receiver.Id, profile);
        if (profile.IsExtend && !await EnsureVirtualDisplayDriverAsync())
            return;
        if (_streams.ContainsKey(receiver.Id))
            return; // started meanwhile (the driver's installation waits for the user)

        _generalStatus = "";
        _generalError = false;
        var stream = new ReceiverStream(this, receiver, profile);
        _streams[receiver.Id] = stream;
        UpdateQuiet();
        receiver.HasError = false;
        RefreshView();
        await stream.StartAsync();
        ApplyMic();
    }

    public bool CanStopAll => _streams.Count > 1;

    /// <summary>Stops every stream (two tablets as two monitors, say).</summary>
    [RelayCommand(CanExecute = nameof(CanStopAll))]
    private async Task StopAll()
    {
        foreach (var stream in _streams.Values.ToList())
            await stream.StopAsync("Trasmissione fermata.");
    }

    // ---- IStreamHost: what the streams share ----

    AppSettings IStreamHost.Settings => _settings;
    AudioHub IStreamHost.Audio => _audio;
    MicHub IStreamHost.Mic => _mic;
    public KeyboardInjector Keyboard { get; } = new();
    SemaphoreSlim IStreamHost.DisplayLock => _displayLock;
    IReadOnlyList<MonitorInfo> IStreamHost.Screens => MonitorChoices.Select(c => c.Value).ToList();
    IReadOnlyList<int> IStreamHost.Heights => ResolutionChoices.Select(c => c.Value).ToList();
    IReadOnlyList<int> IStreamHost.FpsValues => FpsChoices.Select(c => c.Value).ToList();
    IReadOnlyList<int> IStreamHost.BitrateValues => BitrateChoices.Select(c => c.Value).ToList();

    ReceiverItem? IStreamHost.FindReceiver(string id) => Receivers.FirstOrDefault(r => r.Id == id);

    void IStreamHost.OnStateChanged(ReceiverStream stream)
    {
        if (stream.Receiver == SelectedReceiver)
            RefreshView();
        else
            OnPropertyChanged(nameof(TrayText));
        OnPropertyChanged(nameof(CanRemoveSelected));
    }

    void IStreamHost.OnProfileChanged(ReceiverStream stream)
    {
        if (stream.Receiver == SelectedReceiver)
            LoadProfile(stream.Profile);
    }

    void IStreamHost.OnEnded(ReceiverStream stream)
    {
        if (_streams.TryGetValue(stream.Receiver.Id, out var current) && current == stream)
            _streams.Remove(stream.Receiver.Id);
        UpdateQuiet();
        ApplyMic();
        RefreshView();
        OnPropertyChanged(nameof(CanRemoveSelected));
        if (_streams.Count == 0)
        {
            RefreshMonitors();
            _ = ShrinkVirtualMonitorsAsync();
        }
        TurnOffVirtualDisplayIfUnused();
    }

    /// <summary>
    /// A virtual monitor for a stream in Estendi, next to the primary screen on the side its profile says. When the
    /// driver needs a reload (another monitor, a new mode), the other receivers in Estendi lose theirs for a moment:
    /// their picture stops, and starts again on their monitor once it is back.
    /// </summary>
    async Task<MonitorInfo> IStreamHost.AttachVirtualAsync(ReceiverStream stream, DisplayMode mode, CancellationToken token)
    {
        var others = _streams.Values.Where(s => s != stream && s.IsActive && s.VirtualDevice is not null && s.VirtualMode is not null).ToList();
        var count = others.Count + 1;
        var modes = others.SelectMany(s => s.OfferedModes).Concat(stream.OfferedModes).Append(mode).ToList();
        var suspended = false;
        var attached = false;
        _virtualAttaching++;
        try
        {
            await TurnOnVirtualDisplayAsync(count, modes, token);
            if (VirtualMonitor.NeedsReload(count, modes))
            {
                suspended = true;
                foreach (var other in others)
                    await other.SuspendForReloadAsync();
                VirtualMonitor.Prepare(count, modes);
                App.Log($"Driver dello schermo virtuale ricaricato: {count} schermi.");
            }

            var taken = others.Select(s => s.VirtualDevice!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var target = await VirtualMonitor.AttachAsync(mode, stream.Profile.Position, taken, stream.VirtualDevice, token);
            stream.VirtualDevice = target.DeviceName;
            attached = true;
            return target;
        }
        finally
        {
            // Back on the desktop, each where it was, with its picture: also when the newcomer's monitor did not come
            // (otherwise the receivers already streaming stayed frozen), and with a token of their own, since the
            // newcomer's connection may be the one being cancelled.
            if (suspended)
            {
                await RestoreAfterReloadAsync(stream, others);
                // The monitor the reload made for the newcomer must not stay on the desktop without a stream.
                if (!attached)
                    ((IStreamHost)this).DetachUnusedVirtual();
            }
            _virtualAttaching--;
            if (!attached)
                TurnOffVirtualDisplayIfUnused();
        }
    }

    /// <summary>
    /// With Altrove's service: the driver's device on, if it is not already for another stream. While it is off the
    /// settings get exactly the monitors and modes needed, read by the driver as it starts (no reload after). If the
    /// service went away meanwhile (updated, restarted), it turned the device off: asked again.
    /// </summary>
    private async Task TurnOnVirtualDisplayAsync(int count, IReadOnlyList<DisplayMode> modes, CancellationToken token)
    {
        if (_virtualLease is { IsAlive: true } || !VirtualDisplayService.IsInstalled)
            return;
        _virtualLease?.Dispose();
        _virtualLease = null;
        if (VirtualDisplayService.IsDeviceOff)
            await Task.Run(() => VirtualMonitor.PrepareOff(count, modes), token);
        _virtualLease = await VirtualDisplayService.AcquireAsync(token);
        App.Log($"Schermo virtuale acceso dal servizio (revisione {_virtualLease.Revision}).");
    }

    /// <summary>No stream has a virtual monitor any more: the service turns the device off, monitors and all.</summary>
    private void TurnOffVirtualDisplayIfUnused()
    {
        if (_virtualLease is null || _virtualAttaching > 0 || _streams.Values.Any(s => s.VirtualDevice is not null))
            return;
        _virtualLease.Dispose();
        _virtualLease = null;
        App.Log("Schermo virtuale lasciato al servizio, che lo spegne.");
    }

    private async Task RestoreAfterReloadAsync(ReceiverStream newcomer, IReadOnlyList<ReceiverStream> others)
    {
        foreach (var other in others)
        {
            if (!other.IsActive || other.VirtualMode is not { } mode)
                continue;
            try
            {
                var inUse = _streams.Values.Where(s => s != other && s.VirtualDevice is not null)
                    .Select(s => s.VirtualDevice!).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var monitor = await VirtualMonitor.AttachAsync(mode, other.Profile.Position, inUse, other.VirtualDevice, CancellationToken.None);
                other.VirtualDevice = monitor.DeviceName;
                await other.ResumeAfterReloadAsync(monitor, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // Whatever went wrong with this one, the next receivers still get their monitor back.
                App.Log($"Schermo virtuale di {other.Name} non ripristinato: {ex}");
                await other.StopAsync($"Lo schermo virtuale di {other.Name} non è tornato dopo l'arrivo di {newcomer.Name}: {ex.Message}", error: true);
            }
        }
    }

    void IStreamHost.ReleaseVirtual(ReceiverStream stream)
    {
        if (stream.VirtualDevice is not { } device)
            return;
        stream.VirtualDevice = null;
        if (!_streams.Values.Any(s => s != stream && string.Equals(s.VirtualDevice, device, StringComparison.OrdinalIgnoreCase)))
            VirtualMonitor.Detach(device);
        TurnOffVirtualDisplayIfUnused();
    }

    void IStreamHost.DetachUnusedVirtual()
    {
        var inUse = _streams.Values.Where(s => s.VirtualDevice is not null)
            .Select(s => s.VirtualDevice!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            VirtualMonitor.DetachExcept(inUse);
        }
        catch (InvalidOperationException ex)
        {
            App.Log($"Schermo virtuale non staccato: {ex.Message}");
        }
        TurnOffVirtualDisplayIfUnused();
    }

    Task<bool> IStreamHost.EnsureVirtualDisplayDriverAsync() => EnsureVirtualDisplayDriverAsync();

    // ---- Chips ----

    private static void Select<T>(IEnumerable<Choice<T>> choices, Choice<T>? chosen)
    {
        foreach (var choice in choices)
            choice.IsSelected = ReferenceEquals(choice, chosen);
    }

    private void SelectQuietly<T>(IEnumerable<Choice<T>> choices, Choice<T>? chosen)
    {
        _loadingProfile = true;
        try
        {
            Select(choices, chosen);
        }
        finally
        {
            _loadingProfile = false;
        }
    }

    private static T? Selected<T>(IEnumerable<Choice<T>> choices) => choices.FirstOrDefault(c => c.IsSelected) is { } c ? c.Value : default;

    /// <summary>Selects the resolution chip for <paramref name="height"/>, adding one if a receiver picked a height the PC does not list.</summary>
    private void SelectHeight(int height)
    {
        var chip = ResolutionChoices.FirstOrDefault(c => c.Value == height);
        if (chip is null)
        {
            chip = new Choice<int> { Label = $"{height}p", Value = height };
            var index = ResolutionChoices.Skip(1).TakeWhile(c => c.Value > height).Count() + 1;
            ResolutionChoices.Insert(index, chip);
        }
        Select(ResolutionChoices, chip);
    }

    /// <summary>
    /// The first time Estendi is used: explain, then install the driver through an elevated copy of
    /// Altrove (Windows asks for permission). False if the user declines or it fails.
    /// </summary>
    private async Task<bool> EnsureVirtualDisplayDriverAsync()
    {
        if (VirtualMonitor.IsDriverInstalled)
            return await EnsureVirtualDisplayServiceAsync();
        var answer = MessageBox.Show(
            "Per estendere lo schermo Altrove installa un driver video, Virtual Display Driver (open source e firmato), " +
            "che aggiunge a Windows un monitor virtuale, e un suo piccolo servizio che lo accende solo mentre trasmetti.\n\n" +
            "Windows chiederà il permesso di amministratore. Procedo?",
            "Altrove – schermo virtuale", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return false;

        Status = "Installo lo schermo virtuale…";
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, App.InstallVirtualDisplayArgument)
            {
                Verb = "runas",
                UseShellExecute = true,
            })!;
            await process.WaitForExitAsync();
            if (process.ExitCode != 0 || !VirtualMonitor.IsDriverInstalled)
            {
                ShowError("L'installazione dello schermo virtuale non è riuscita.");
                return false;
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            ShowError("Installazione annullata: senza il permesso di Windows Estendi non è disponibile.");
            return false;
        }
        // The new driver puts its monitor on the desktop at once: off it goes until a stream needs it (the service, if
        // it came too, turns the whole device off anyway).
        await Task.Delay(1500);
        try
        {
            VirtualMonitor.Detach();
        }
        catch (InvalidOperationException)
        {
        }
        if (VirtualDisplayService.IsBundled && !VirtualDisplayService.IsCurrent)
            App.Log("Driver installato, servizio dello schermo virtuale no: Altrove lo stacca come prima.");
        return true;
    }

    /// <summary>
    /// The driver is there; the service may not be (Altrove installed before it existed, or declined) or may be older than
    /// the one this copy carries. Asks once to install or update it (administrator's permission); declined, Estendi goes
    /// on as before, the monitor taken off the desktop instead of turned off. Unless the device is off: then only the
    /// service can turn it on (it was installed once and removed, or a copy of Altrove without it is used).
    /// </summary>
    private async Task<bool> EnsureVirtualDisplayServiceAsync()
    {
        if (!VirtualDisplayService.IsBundled)
            return true; // a build without it (dotnet build): Estendi as before
        var installed = VirtualDisplayService.IsInstalled;
        if (VirtualDisplayService.IsCurrent && VirtualDisplayService.IsRunning)
            return true;
        var off = VirtualDisplayService.IsDeviceOff;
        var stopped = installed && !VirtualDisplayService.IsRunning;
        if (!off && !stopped && _settings.DisplayServiceDeclined >= Core.VirtualDisplay.DisplayServiceProtocol.Revision)
            return true;

        var text = stopped
            ? "Il servizio di Altrove per lo schermo virtuale non è avviato. Altrove lo reinstalla e lo avvia."
            : installed
                ? "Questa versione di Altrove porta un aggiornamento del suo servizio per lo schermo virtuale."
                : off
                    ? "Lo schermo virtuale è spento e lo può accendere solo il servizio di Altrove, che ora non c'è: Altrove lo installa."
                    : "Da questa versione Altrove spegne del tutto lo schermo virtuale quando non trasmetti in Estendi, invece di " +
                      "staccarlo soltanto: così non resta acceso se Altrove si chiude male o se spegni il PC durante una trasmissione. " +
                      "Serve un piccolo servizio di Windows, installato una volta sola (vale anche per la versione portable).";
        var answer = MessageBox.Show(text + "\n\nWindows chiederà il permesso di amministratore. Procedo?",
            "Altrove – schermo virtuale", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return DeclineVirtualDisplayService(off);

        Status = "Installo il servizio dello schermo virtuale…";
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, App.InstallDisplayServiceArgument)
            {
                Verb = "runas",
                UseShellExecute = true,
            })!;
            await process.WaitForExitAsync();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return DeclineVirtualDisplayService(off);
        }
        if (VirtualDisplayService.IsCurrent && VirtualDisplayService.IsRunning)
        {
            App.Log("Servizio dello schermo virtuale installato.");
            Status = "";
            return true;
        }
        if (off)
        {
            ShowError("Il servizio dello schermo virtuale non si è installato: senza, Estendi non è disponibile. Dettagli in altrove.log.");
            return false;
        }
        App.Log("Servizio dello schermo virtuale non installato: Estendi come prima.");
        Status = "";
        return true;
    }

    private bool DeclineVirtualDisplayService(bool off)
    {
        if (off)
        {
            ShowError("Senza il servizio di Altrove lo schermo virtuale resta spento: Estendi non è disponibile.");
            return false;
        }
        // Not asked again until the service changes; Estendi takes the monitor off the desktop as before.
        _settings.DisplayServiceDeclined = Core.VirtualDisplay.DisplayServiceProtocol.Revision;
        _settings.Save();
        return true;
    }

    // Exiting: no driver reload on the way out (the next start does it).
    private bool _disposing;

    /// <summary>
    /// Windows logs off or shuts down: the window does not get to close, so <see cref="DisposeAsync"/> never runs. The
    /// virtual monitor comes off the desktop now, or Windows remembers it there and puts it back at the next start.
    /// With the service the device also goes off when this process ends.
    /// </summary>
    public void OnSessionEnding()
    {
        if (_streams.Values.Any(s => s.VirtualDevice is not null))
            App.Log("Windows si chiude durante una trasmissione in Estendi: stacco lo schermo virtuale.");
        DetachStrayVirtualMonitor();
    }

    public async ValueTask DisposeAsync()
    {
        _disposing = true;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _browser.Dispose();
        _probing.Cancel();
        // Each receiver gets its goodbye.
        foreach (var stream in _streams.Values.ToList())
            await stream.StopAsync(null);
        // A monitor attached by a stream that was still starting has no stream to take it off: off they all go.
        DetachStrayVirtualMonitor();
        _virtualLease?.Dispose();
        _virtualLease = null;
        _audio.Dispose();
        _mic.Dispose();
        ApplyDownloadedUpdate();
    }
}

public enum SessionState
{
    Idle,
    Connecting,
    Streaming,
    /// <summary>The connection dropped: trying again on its own for a while.</summary>
    Reconnecting,
}
