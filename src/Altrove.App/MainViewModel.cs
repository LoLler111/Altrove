using System.Collections.ObjectModel;
using System.Windows;
using Altrove.Capture;
using Altrove.Capture.Audio;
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
    public required string Host { get; init; }
    public required int Port { get; init; }
    public bool IsManual { get; init; }

    [ObservableProperty]
    private string _name = "";

    [ObservableProperty]
    private bool _isOnline;

    public string Address => Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
    public string Detail => IsManual ? $"{Address} · aggiunto a mano" : $"{Address} · trovato in rete";
}

/// <summary>One pill in a row of choices (screen, resolution, frame rate, bitrate).</summary>
public sealed partial class Choice<T> : ObservableObject
{
    public required string Label { get; init; }
    public required T Value { get; init; }
    public bool IsAvailable { get; init; } = true;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly MdnsBrowser _browser = new();
    private SenderSession? _session;
    private ScreenVideoSource? _source;

    public MainViewModel()
    {
        foreach (var address in _settings.ManualAddresses)
            AddManual(address, save: false);

        // A virtual monitor left on the desktop by a crash: take it off before anything else, unless it is the
        // only screen Windows has (no monitor plugged in or turned on): that one stays, to be duplicated.
        DetachStrayVirtualMonitor();

        RefreshMonitors();
        // Altrove lives on in the notification area: screens plugged in, unplugged or turned on later must show up.
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        ModeChoices.Add(new Choice<string> { Label = "Duplica", Value = StreamModes.Mirror });
        ModeChoices.Add(new Choice<string> { Label = "Estendi", Value = StreamModes.Extend });
        Select(ModeChoices, ModeChoices.FirstOrDefault(c => c.Value == _settings.Mode) ?? ModeChoices[0]);
        foreach (var choice in ModeChoices)
            choice.PropertyChanged += (_, _) => OnPropertyChanged(nameof(IsExtend));

        foreach (var (label, value) in new[] { ("Automatica", 0), ("2160p", 2160), ("1440p", 1440), ("1080p", 1080), ("720p", 720) })
            ResolutionChoices.Add(new Choice<int> { Label = label, Value = value });
        SelectHeight(_settings.MaxHeight);

        foreach (var fps in new[] { 60, 30 })
            FpsChoices.Add(new Choice<int> { Label = $"{fps} fps", Value = fps });
        Select(FpsChoices, FpsChoices.FirstOrDefault(c => c.Value == _settings.Fps) ?? FpsChoices[0]);

        foreach (var mbps in new[] { 6, 12, 20, 30 })
            BitrateChoices.Add(new Choice<int> { Label = $"{mbps} Mbit/s", Value = mbps });
        Select(BitrateChoices, BitrateChoices.FirstOrDefault(c => c.Value == _settings.BitrateMbps) ?? BitrateChoices[1]);

        _softwareEncoder = _settings.SoftwareEncoder;
        _allowTouch = _settings.AllowTouch;
        _sendAudio = _settings.SendAudio;
        _useTabletMic = _settings.UseTabletMic;
        _adaptiveBitrate = _settings.AdaptiveBitrate;
        _lowLatency = _settings.LowLatency;
        _pairing = new PcPairing(_settings);
        SelectedReceiver = Receivers.FirstOrDefault(r => r.Id == _settings.LastReceiverId);

        // While streaming, a choice made on the PC applies at once, like one from the receiver's panel.
        foreach (var choice in ModeChoices.Cast<ObservableObject>().Concat(ResolutionChoices).Concat(FpsChoices).Concat(BitrateChoices))
            choice.PropertyChanged += OnChoiceChanged;
        foreach (var collection in new System.Collections.Specialized.INotifyCollectionChanged[] { ResolutionChoices, MonitorChoices })
            collection.CollectionChanged += (_, e) =>
            {
                foreach (var added in e.NewItems?.OfType<ObservableObject>() ?? [])
                    added.PropertyChanged += OnChoiceChanged;
            };
        foreach (var choice in MonitorChoices)
            choice.PropertyChanged += OnChoiceChanged;

        _browser.Changed += found => Application.Current?.Dispatcher.BeginInvoke(() => Merge(found));
        _browser.Start();
        _ = ProbeManualAddressesAsync(_probing.Token);
        _ = CheckForUpdatesInBackgroundAsync();
    }

    // ---- Addresses typed by hand: nothing announces them, so ask them ----

    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(5);
    private readonly CancellationTokenSource _probing = new();

    /// <summary>Lights the dot of a typed address while something answers on its port, like a receiver found by itself.</summary>
    private async Task ProbeManualAddressesAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            // The one streaming is online by definition; leave its connection alone.
            var items = Receivers.Where(r => r.IsManual).ToList();
            var streamingTo = State != SessionState.Idle ? SelectedReceiver : null;
            var results = await Task.WhenAll(items.Select(async item =>
                item == streamingTo || await ReceiverProbe.IsReachableAsync(item.Host, item.Port, ReceiverProbe.DefaultTimeout, token)));
            for (var i = 0; i < items.Count; i++)
                items[i].IsOnline = results[i];
            try
            {
                await Task.Delay(ProbeInterval, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    // ---- The PC's screens ----

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) =>
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            // While streaming the list stays as it is: Estendi's own monitor comes and goes, and a change of
            // screen goes through the choices like any other.
            if (State != SessionState.Idle)
                return;
            // The virtual monitor is there only while Estendi streams. Windows can put it back by itself, e.g.
            // when a monitor wakes up and it restores the layout it remembers with all screens extended.
            DetachStrayVirtualMonitor();
            RefreshMonitors();
        });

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
    /// Reads the screens again, keeping the chosen one if it is still there. The virtual monitor is Estendi's
    /// business, never a screen to duplicate, unless it is the only one on the desktop: a PC with no monitor
    /// turned on shows its desktop there, and the receiver can only duplicate that.
    /// </summary>
    private void RefreshMonitors()
    {
        var all = Monitors.List();
        var monitors = all.Where(m => !m.IsVirtual).ToList();
        if (monitors.Count == 0)
            monitors = all.ToList();
        var chosen = Selected(MonitorChoices)?.DeviceName ?? _settings.LastMonitor;
        if (MonitorChoices.Select(c => c.Value with { Handle = IntPtr.Zero }).SequenceEqual(monitors.Select(m => m with { Handle = IntPtr.Zero })))
        {
            // Same screens: only the handles may be stale.
            if (Selected(MonitorChoices) is null)
                Select(MonitorChoices, MonitorChoices.FirstOrDefault(c => c.Value.DeviceName == chosen) ?? MonitorChoices.FirstOrDefault());
            return;
        }
        App.Log(monitors.Count == 0
            ? "Windows non elenca nessuno schermo."
            : $"Schermi: {string.Join("; ", monitors.Select(m => $"{m.DeviceName} {m.DisplayName}"))}.");
        App.Log("Uscite video: " + string.Join("; ", DisplaySettings.List().Where(d => d.MonitorId.Length > 0)
            .Select(d => $"{d.Name} {d.AdapterId} {d.MonitorId}{(d.AttachedToDesktop ? " (sul desktop)" : "")}"))
            + $". Schermo virtuale: {(VirtualMonitor.IsOnDesktop ? (VirtualMonitor.IsDuplicating() ? "duplica un altro schermo" : "estende il desktop") : "staccato")}.");
        MonitorChoices.Clear();
        foreach (var monitor in monitors)
            MonitorChoices.Add(new Choice<MonitorInfo> { Label = monitor.DisplayName, Value = monitor });
        Select(MonitorChoices, MonitorChoices.FirstOrDefault(c => c.Value.DeviceName == chosen) ?? MonitorChoices.FirstOrDefault());
    }

    // ---- Choices changed on the PC during a stream ----

    /// <summary>The choices the running stream was started with.</summary>
    private (string? Mode, string? Monitor, int Height, int Fps, int Mbps, bool Software, bool LowLatency)? _applied;

    private (string? Mode, string? Monitor, int Height, int Fps, int Mbps, bool Software, bool LowLatency) CurrentChoices() =>
        (Selected(ModeChoices), Selected(MonitorChoices)?.DeviceName, Selected(ResolutionChoices), Selected(FpsChoices), Selected(BitrateChoices), SoftwareEncoder, LowLatency);

    /// <summary>Settings can be changed while idle and while streaming, not while connecting or reconnecting.</summary>
    public bool CanChangeChoices => State is SessionState.Idle or SessionState.Streaming;

    private void OnChoiceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == "IsSelected")
            QueueLocalChange();
    }

    // After the current event: one change of chip unselects one and selects another.
    private void QueueLocalChange()
    {
        if (State == SessionState.Streaming)
            Application.Current?.Dispatcher.BeginInvoke(() => _ = ApplyLocalChangesAsync());
    }

    private async Task ApplyLocalChangesAsync()
    {
        await _reconfiguring.WaitAsync();
        try
        {
            if (_session is not { } session || State != SessionState.Streaming || _applied is not { } applied || CurrentChoices() == applied)
                return;
            if (IsExtend && !await EnsureVirtualDisplayDriverAsync())
            {
                RestoreChoices(applied);
                return;
            }
            SaveChoices();
            try
            {
                await StartStreamAsync(session, CancellationToken.None);
            }
            catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException
                or SharpGen.Runtime.SharpGenException or System.Runtime.InteropServices.COMException)
            {
                RestoreChoices(applied);
                SaveChoices();
                await StartStreamAsync(session, CancellationToken.None);
                ShowError($"Non sono riuscito a cambiare: {ex.Message}");
            }
        }
        catch (Exception ex)
        {
            App.Log($"Cambio impostazioni dal PC fallito: {ex}");
            await StopAsync(null);
            ShowError($"La trasmissione si è fermata cambiando le impostazioni: {ex.Message}");
        }
        finally
        {
            _reconfiguring.Release();
        }
    }

    private void RestoreChoices((string? Mode, string? Monitor, int Height, int Fps, int Mbps, bool Software, bool LowLatency) choices)
    {
        Select(ModeChoices, ModeChoices.FirstOrDefault(c => c.Value == choices.Mode));
        Select(MonitorChoices, MonitorChoices.FirstOrDefault(c => c.Value.DeviceName == choices.Monitor));
        SelectHeight(choices.Height);
        Select(FpsChoices, FpsChoices.FirstOrDefault(c => c.Value == choices.Fps));
        Select(BitrateChoices, BitrateChoices.FirstOrDefault(c => c.Value == choices.Mbps));
        SoftwareEncoder = choices.Software;
        LowLatency = choices.LowLatency;
    }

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

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartStopCommand))]
    [NotifyPropertyChangedFor(nameof(CanRemoveSelected))]
    private ReceiverItem? _selectedReceiver;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddAddressCommand))]
    private string _manualAddress = "";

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

    [ObservableProperty]
    private bool _softwareEncoder;

    public bool IsIdle => State == SessionState.Idle;

    /// <summary>The notification area icon's tooltip.</summary>
    public string TrayText => State == SessionState.Idle ? "Altrove" : $"Altrove – {Status}";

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
    public bool CanRemoveSelected => SelectedReceiver?.IsManual == true;
    public string StartStopLabel => State switch
    {
        SessionState.Idle => "Trasmetti",
        SessionState.Connecting => "Annulla",
        _ => "Ferma",
    };

    public bool HasReceivers => Receivers.Count > 0;

    partial void OnSoftwareEncoderChanged(bool value)
    {
        _settings.SoftwareEncoder = value;
        _settings.Save();
        QueueLocalChange();
    }

    /// <summary>The bitrate goes down when the network falls behind, and back up to the chosen one.</summary>
    [ObservableProperty]
    private bool _adaptiveBitrate;

    partial void OnAdaptiveBitrateChanged(bool value)
    {
        _settings.AdaptiveBitrate = value;
        _settings.Save();
        if (_session is { } session)
            session.AdaptBitrate = value;
    }

    /// <summary>
    /// "Riduci la latenza al minimo": the encoder's fastest preset, a short send queue, and on the
    /// receiver Wi-Fi kept awake, a short queue and a tighter decoder loop. While streaming it restarts the stream.
    /// </summary>
    [ObservableProperty]
    private bool _lowLatency;

    partial void OnLowLatencyChanged(bool value)
    {
        _settings.LowLatency = value;
        _settings.Save();
        QueueLocalChange();
    }

    /// <summary>The receiver may work the PC by touch (taps become clicks on the streamed screen).</summary>
    [ObservableProperty]
    private bool _allowTouch;

    /// <summary>The PC's sound goes to the receiver too (if it can play it).</summary>
    [ObservableProperty]
    private bool _sendAudio;

    partial void OnSendAudioChanged(bool value)
    {
        _settings.SendAudio = value;
        _settings.Save();
        // While streaming, from the PC or from the receiver's panel: on or off at once.
        if (_session is { } session && State == SessionState.Streaming)
        {
            if (value)
                StartAudio(session);
            else
                StopAudio(session);
            session.SendSettings(CurrentSettings(null));
        }
    }

    private LoopbackAudio? _audio;

    // ---- The receiver's microphone as "Microfono Altrove" ----

    /// <summary>The tablet's microphone becomes a Windows microphone (needs usbip-win2, installed once).</summary>
    [ObservableProperty]
    private bool _useTabletMic;

    private MicBridge? _mic;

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
        if (_session is { } session && State == SessionState.Streaming)
            session.SendSettings(CurrentSettings(null));
    }

    /// <summary>The bridge runs while streaming with the box ticked and usbip-win2 installed.</summary>
    private void ApplyMic()
    {
        var wanted = UseTabletMic && UsbIpSetup.IsInstalled && _session is not null;
        if (wanted && _mic is null)
        {
            try
            {
                _mic = new MicBridge();
                App.Log("Microfono Altrove acceso.");
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                App.Log($"Microfono Altrove non avviato: {ex.Message}");
            }
        }
        else if (!wanted && _mic is not null)
        {
            App.Log($"Microfono Altrove spento: ricevuti {_mic.PacketsReceived} pacchetti di voce, {_mic.SecondsDecoded:0.0} s decodificati.");
            _mic.Dispose();
            _mic = null;
        }
    }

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
            if (_session is { } session && State == SessionState.Streaming)
                session.SendSettings(CurrentSettings(null));
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Status = previous;
            UseTabletMic = false;
            ShowError("Installazione annullata: senza il permesso di Windows il microfono del tablet non è disponibile.");
        }
    }

    /// <summary>The format this receiver plays best, or null if it plays none (older receivers).</summary>
    private static string? AudioCodecFor(SenderSession? session) =>
        session is null ? null
        : session.ReceiverPlays(AudioCodecs.Opus) ? AudioCodecs.Opus
        : session.ReceiverPlays(AudioCodecs.Pcm) ? AudioCodecs.Pcm
        : null;

    private void StartAudio(SenderSession session)
    {
        if (_audio is not null || AudioCodecFor(session) is not { } codec)
            return;
        try
        {
            var audio = new LoopbackAudio(codec);
            session.StartAudio(audio.Format);
            audio.PacketReady += (packet, time) => session.SendAudio(packet, time);
            audio.Failed += ex => App.Log($"Audio interrotto: {ex.Message}");
            audio.Start();
            _audio = audio;
            App.Log($"Audio acceso: {codec}, da «{audio.DeviceName}».");
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            App.Log($"Audio non disponibile: {ex.Message}");
        }
    }

    private void StopAudio(SenderSession session)
    {
        App.Log($"Audio spento (era {(_audio is null ? "già spento" : "acceso")}).");
        _audio?.Dispose();
        _audio = null;
        session.StopAudio();
    }

    partial void OnAllowTouchChanged(bool value)
    {
        _settings.AllowTouch = value;
        _settings.Save();
        if (!value && _streamTarget is { } target)
        {
            // Fingers still down, or a button held by a trackpad drag, would stay pressed.
            _touch?.SetTarget(target);
            _mouse?.ReleaseButtons();
        }
        if (_session is { } session && State == SessionState.Streaming)
            session.SendSettings(CurrentSettings(null));
    }

    private static void Select<T>(IEnumerable<Choice<T>> choices, Choice<T>? chosen)
    {
        foreach (var choice in choices)
            choice.IsSelected = ReferenceEquals(choice, chosen);
    }

    private static T? Selected<T>(IEnumerable<Choice<T>> choices) => choices.FirstOrDefault(c => c.IsSelected) is { } c ? c.Value : default;

    private void Merge(IReadOnlyList<DiscoveredReceiver> found)
    {
        var ids = found.Select(f => f.Id).ToHashSet();
        // The selected one stays while it is away, unless the same device is listed again under another id
        // (first seen by address alone, then with its own id): then the selection moves to that entry.
        var moved = SelectedReceiver is { IsManual: false } selected && !ids.Contains(selected.Id)
            ? found.FirstOrDefault(f => f.Host == selected.Host && f.Port == selected.Port)
            : null;
        foreach (var gone in Receivers.Where(r => !r.IsManual && !ids.Contains(r.Id) && (r != SelectedReceiver || moved is not null)).ToList())
            Receivers.Remove(gone);
        foreach (var item in Receivers.Where(r => !r.IsManual))
            item.IsOnline = ids.Contains(item.Id);
        foreach (var receiver in found)
        {
            var existing = Receivers.FirstOrDefault(r => !r.IsManual && r.Id == receiver.Id);
            if (existing is not null && existing.Host == receiver.Host && existing.Port == receiver.Port)
            {
                existing.Name = receiver.Name;
                if (receiver == moved)
                    SelectedReceiver = existing;
                continue;
            }
            var index = existing is null ? Receivers.Count(r => !r.IsManual) : Receivers.IndexOf(existing);
            var item = new ReceiverItem { Id = receiver.Id, Host = receiver.Host, Port = receiver.Port, Name = receiver.Name, IsOnline = true };
            if (existing is not null)
            {
                var wasSelected = existing == SelectedReceiver;
                Receivers[index] = item;
                if (wasSelected)
                    SelectedReceiver = item;
            }
            else
                Receivers.Insert(index, item);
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
        if (SelectedReceiver is not { IsManual: true } item)
            return;
        Receivers.Remove(item);
        _settings.ManualAddresses.RemoveAll(a => a == item.Address);
        _settings.Save();
        SelectedReceiver = null;
        OnPropertyChanged(nameof(HasReceivers));
    }

    private bool CanStartStop() => State != SessionState.Idle || SelectedReceiver is not null;

    private CancellationTokenSource? _connecting;
    private readonly PcPairing _pairing;

    [RelayCommand(CanExecute = nameof(CanStartStop))]
    private async Task StartStop()
    {
        switch (State)
        {
            case SessionState.Connecting:
            case SessionState.Reconnecting:
                _connecting?.Cancel();
                return;
            case SessionState.Streaming:
                await StopAsync("Trasmissione fermata.");
                return;
        }

        var receiver = SelectedReceiver!;
        RefreshMonitors();
        // Estendi makes its own screen; only Duplica needs one of the PC's.
        if (!IsExtend && Selected(MonitorChoices) is null)
        {
            ShowError("Windows non vede nessuno schermo da duplicare: controlla che il monitor del PC sia acceso e collegato, oppure scegli Estendi.");
            return;
        }
        SaveChoices();
        if (IsExtend && !await EnsureVirtualDisplayDriverAsync())
            return;

        State = SessionState.Connecting;
        HasError = false;
        Stats = "";
        Status = $"Collegamento a {receiver.Name}…";
        _connecting = new CancellationTokenSource();
        try
        {
            await ConnectAndStreamAsync(receiver, _connecting.Token);
            State = SessionState.Streaming;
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
            await StopAsync(null);
            ShowError($"{receiver.Name} non ha risposto in tempo. Controlla che l'app Altrove sia aperta sul ricevitore.");
        }
        catch (Exception ex)
        {
            await StopAsync(null);
            ShowError(Describe(ex, receiver));
        }
    }

    /// <summary>
    /// Connects (pairing if the receiver wants it) and starts picture, input, sound and microphone: everything a
    /// stream needs, the first time and after a lost connection.
    /// </summary>
    private async Task ConnectAndStreamAsync(ReceiverItem receiver, CancellationToken token)
    {
        // Estendi may start with no screen to duplicate: the injectors get the virtual monitor before any input.
        var monitor = Selected(MonitorChoices) ?? new MonitorInfo(IntPtr.Zero, "", 0, 0, 1, 1, true, 1);
        List<string> features = [Features.Configure, Features.Scale, Features.Audio, Features.Mic, Features.Pairing];
        // Always offered: the PC's check box can turn them on and off during the stream.
        features.AddRange([Features.Touch, Features.Mouse, Features.Keyboard]);
        var self = new HelloMessage(AltroveProtocol.Version, Roles.Sender, _settings.DeviceId, Environment.MachineName,
            typeof(MainViewModel).Assembly.GetName().Version?.ToString(3), Features: features);
        var session = await SenderSession.ConnectAsync(ReceiverAddress.ToUri(receiver.Host, receiver.Port), self, _pairing, token);
        _session = session;
        _textInputSent = false;
        _receiverName = receiver.Name = session.Receiver.Name is { Length: > 0 } name ? name : receiver.Name;
        session.AdaptBitrate = AdaptiveBitrate;
        session.StatsUpdated += OnStats;
        session.Closed += why => Application.Current?.Dispatcher.BeginInvoke(() => _ = OnSessionClosedAsync(session, why));
        session.ConfigureRequested += request => Application.Current?.Dispatcher.BeginInvoke(() => _ = ConfigureAsync(request));
        try
        {
            _touch = new TouchInjector(monitor);
            session.TouchReceived += OnTouch;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            _touch = null; // Windows too old for synthetic touch: stream without it
        }
        _mouse = new MouseInjector(monitor);
        session.MouseReceived += OnMouse;
        _keyboard = new KeyboardInjector();
        session.KeyReceived += OnKey;

        await StartStreamAsync(session, token);
        // The receiver's microphone goes to "Microfono Altrove" whenever a bridge is running.
        session.MicStarted += format => _mic?.Begin(format);
        session.MicStopped += () => _mic?.End();
        session.MicPacketReceived += packet => _mic?.Push(packet);
        if (SendAudio)
            StartAudio(session);
        ApplyMic();
        session.SendSettings(CurrentSettings(null)); // the first settings went out before sound and microphone were on
    }

    // ---- A lost connection: try again for a while, with the same choices ----

    private static readonly TimeSpan ReconnectFor = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ReconnectEvery = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ReconnectProbeTimeout = TimeSpan.FromSeconds(4);

    private async Task OnSessionClosedAsync(SenderSession session, string why)
    {
        // Our own StopAsync closes sessions too: those are already let go.
        if (!ReferenceEquals(_session, session))
            return;
        if (session.CanReconnect && State == SessionState.Streaming && SelectedReceiver is { } receiver)
            await ReconnectAsync(receiver, why);
        else
            await StopAsync(why);
    }

    /// <summary>
    /// The receiver dropped off the network, went to the background or turned its screen off: keep trying for
    /// <see cref="ReconnectFor"/>. The virtual monitor stays, so the windows on it stay where they are.
    /// </summary>
    private async Task ReconnectAsync(ReceiverItem lost, string why)
    {
        var name = _receiverName;
        App.Log($"Connessione persa con {name}: {why} Riprovo per {ReconnectFor.TotalSeconds:0} s.");
        await ReleaseStreamAsync(keepVirtualMonitor: true);
        State = SessionState.Reconnecting;
        HasError = false;
        Stats = "";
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
                Status = $"{why} Riprovo a collegarmi a {name}… (ancora {left} s)";
                // The receiver may come back with another address: the one discovery knows now.
                var receiver = Receivers.FirstOrDefault(r => r.Id == lost.Id) ?? lost;
                // More patience than the dots in the list: a tablet waking up answers slowly, and Windows takes about
                // 2 s to give up on "localhost" over IPv6 before trying IPv4 (the emulator behind adb forward).
                if (await ReceiverProbe.IsReachableAsync(receiver.Host, receiver.Port, ReconnectProbeTimeout, token))
                {
                    attempts++;
                    try
                    {
                        await ConnectAndStreamAsync(receiver, token);
                        State = SessionState.Streaming;
                        App.Log($"Ricollegato a {name} al tentativo {attempts}.");
                        return;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                    {
                        App.Log($"Nuovo collegamento a {name} non riuscito: {ex.Message}");
                        await ReleaseStreamAsync(keepVirtualMonitor: true);
                        if (ex is PairingCancelledException)
                            throw;
                    }
                }
                await Task.Delay(ReconnectEvery, token);
            }
            await StopAsync(null);
            ShowError($"{name} non è tornato entro {ReconnectFor.TotalMinutes:0} minuti: trasmissione fermata.");
        }
        catch (OperationCanceledException)
        {
            await StopAsync("Trasmissione fermata.");
        }
        catch (Exception ex)
        {
            App.Log($"Riconnessione fallita: {ex}");
            await StopAsync(null);
            ShowError($"Non sono riuscito a ricollegarmi a {name}: {ex.Message}");
        }
    }

    private string _receiverName = "";
    private KeyboardInjector? _keyboard;
    private TouchInjector? _touch;
    private readonly SemaphoreSlim _reconfiguring = new(1, 1);

    private MouseInjector? _mouse;
    private MonitorInfo? _streamTarget;

    private void OnTouch(TouchMessage touch)
    {
        if (!AllowTouch)
            return;
        _touch?.Inject(touch);
        // The last finger lifted: the tap may have put the focus in a text field.
        if (touch.Pointers.Count > 0 && touch.Pointers.All(p => p.State == TouchStates.Up))
            CheckTextFocus();
    }

    private void OnMouse(MouseMessage mouse)
    {
        if (!AllowTouch)
            return;
        _touch?.KeepCursor(); // the trackpad moved the cursor on purpose: a touch just before must not pull it back
        _mouse?.Inject(mouse);
        if (mouse.Action is MouseActions.Click or MouseActions.Up && mouse.Button is null or MouseButtons.Left)
            CheckTextFocus();
    }

    // ---- The receiver's keyboard opens by itself when a tap lands in a text field (feature textInput) ----

    // Apps move the focus a moment after the click; slow ones get a second look.
    private static readonly int[] TextFocusChecksMs = [250, 500];
    private int _textFocusCheck;
    private volatile bool _textInputSent;

    private void CheckTextFocus()
    {
        if (_session is not { } session || _streamTarget is not { } target || !session.Receiver.Supports(Features.TextInput))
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

    private void OnKey(KeyMessage key)
    {
        if (AllowTouch)
            _keyboard?.Inject(key);
    }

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
        if (IsExtend)
            return Altrove.Core.Video.ResolutionPlanner.Extend(w, h, maxW, maxH);
        var (screenWidth, screenHeight) = Selected(MonitorChoices) is { } screen ? (screen.Width, screen.Height) : (w, h);
        return Altrove.Core.Video.ResolutionPlanner.Mirror(screenWidth, screenHeight, maxW, maxH, w, h);
    }

    /// <summary>
    /// Starts streaming with the choices as they are now, or switches the running stream to them: the old
    /// source goes first, then the virtual monitor is attached, resized or detached, then the new source starts.
    /// </summary>
    private async Task StartStreamAsync(SenderSession session, CancellationToken token)
    {
        var extend = IsExtend;
        var maxHeight = Selected(ResolutionChoices);
        var fps = Selected(FpsChoices);
        var previous = _source;
        _source = null;
        if (previous is not null)
        {
            session.DetachSource();
            await previous.DisposeAsync();
        }

        MonitorInfo target;
        int width, height;
        if (extend)
        {
            // A new monitor exactly the receiver's shape, streamed 1:1: no scaling, no black bars.
            Status = $"Creo lo schermo virtuale per {_receiverName}…";
            var (w, h, maxW, maxH) = ReceiverLimits(session);
            var size = Altrove.Core.Video.ResolutionPlanner.ExtendSize(w, h, maxW, maxH, maxHeight);
            _virtualAttached = true;
            // Every size and rate this receiver can pick, so the driver already offers the next change of resolution.
            var sizes = ResolutionChoices.Select(c => Altrove.Core.Video.ResolutionPlanner.ExtendSize(w, h, maxW, maxH, c.Value))
                .Concat(Altrove.Core.Video.ResolutionPlanner.Extend(w, h, maxW, maxH).Select(r => (r.Width, r.Height)));
            var alsoOffer = sizes.SelectMany(s => FpsChoices.Select(f => new DisplayMode(s.Width, s.Height, f.Value)));
            target = await VirtualMonitor.AttachAsync(new DisplayMode(size.Width, size.Height, fps), token, alsoOffer);
            (width, height) = (target.Width & ~1, target.Height & ~1);
            if (_settings.ExtendScale > 0 && !DisplayScale.Set(target.DeviceName, _settings.ExtendScale))
                App.Log($"Scala {_settings.ExtendScale}% non applicata a {target.DeviceName}.");
        }
        else
        {
            var chosen = Selected(MonitorChoices)
                ?? throw new InvalidOperationException("Windows non vede nessuno schermo da duplicare.");
            // Duplica never has the virtual monitor on the desktop, whoever put it there.
            _virtualAttached = false;
            VirtualMonitor.Detach();
            // Monitor handles do not survive a change of the desktop layout: look the screen up again.
            target = Monitors.List().FirstOrDefault(m => m.DeviceName.Equals(chosen.DeviceName, StringComparison.OrdinalIgnoreCase)) ?? chosen;
            var (w, h, maxW, maxH) = ReceiverLimits(session);
            (width, height) = Altrove.Core.Video.ResolutionPlanner.MirrorSize(target.Width, target.Height, maxW, maxH, w, h, maxHeight);
        }

        var settings = new EncoderSettings(width, height, fps, Selected(BitrateChoices) * 1000, LowLatency);
        var source = new ScreenVideoSource(target, SoftwareEncoder);
        _source = source;
        string Describe() => extend
            ? $"{_receiverName} è un nuovo schermo a destra degli altri: {width}×{height}, {fps} fps · {source.EncoderName}"
            : $"In trasmissione su {_receiverName}: {width}×{height}, {fps} fps · {source.EncoderName}";
        source.Failed += ex => App.Log($"Video fermato: {ex}");
        source.Recovered += recovery =>
        {
            App.Log($"Video: «{recovery.Before}» non funziona, passo a «{recovery.After}». Errore: {recovery.Error}");
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (_source == source && State == SessionState.Streaming)
                    Status = Describe();
            });
        };
        var streamMode = extend ? StreamModes.Extend : StreamModes.Mirror;
        if (session.IsStarted)
            await session.SwitchSourceAsync(source, settings, streamMode, token);
        else
            await session.StartAsync(source, settings, streamMode, token);
        App.Log($"Video: {width}×{height}, {fps} fps con {source.EncoderName}.");
        _touch?.SetTarget(target);
        // Mirror: the cursor goes on the streamed screen, the one the receiver shows. Extend: it stays on the PC's
        // screens, and the receiver's trackpad brings it over with its first gesture.
        _mouse?.SetTarget(target, bringCursor: !extend);
        _streamTarget = target;
        _applied = CurrentChoices();
        session.SendSettings(CurrentSettings(null));
        Status = Describe();
    }

    /// <summary>What is streaming and what the receiver may change, for its settings panel.</summary>
    private SettingsMessage CurrentSettings(string? notice)
    {
        List<string> modes = [StreamModes.Mirror];
        if (VirtualMonitor.IsDriverInstalled && !VirtualMonitor.IsRemoteSession)
            modes.Add(StreamModes.Extend);

        // The resolutions as this receiver would get them now; the one in use, never "automatic".
        IReadOnlyList<ResolutionChoice>? resolutions = null;
        var maxHeight = Selected(ResolutionChoices);
        if (_session is { } session)
        {
            resolutions = ResolutionsFor(session);
            var streaming = _streamTarget is { } t && IsExtend ? (t.Width & ~1, t.Height & ~1) : ((int, int)?)null;
            var inUse = resolutions.FirstOrDefault(r => r.MaxHeight == maxHeight)
                ?? (streaming is { } s ? resolutions.FirstOrDefault(r => (r.Width, r.Height) == s) : null)
                ?? resolutions.FirstOrDefault(r => r.Recommended);
            if (inUse is not null)
                maxHeight = inUse.MaxHeight;
        }

        // The virtual monitor's Windows scale, only in Estendi.
        int? scale = null;
        IReadOnlyList<int> scales = [];
        if (IsExtend && _streamTarget is { IsVirtual: true } monitor && DisplayScale.Get(monitor.DeviceName) is { } current)
        {
            scale = current.Current;
            scales = current.Available;
        }

        return new SettingsMessage(
            Selected(ModeChoices) ?? StreamModes.Mirror,
            Selected(MonitorChoices)?.DeviceName,
            maxHeight,
            Selected(FpsChoices),
            Selected(BitrateChoices) * 1000,
            new SettingsChoices(
                modes,
                MonitorChoices.Select(c => new ScreenChoice(c.Value.DeviceName, c.Label)).ToList(),
                ResolutionChoices.Select(c => c.Value).ToList(),
                FpsChoices.Select(c => c.Value).ToList(),
                BitrateChoices.Select(c => c.Value * 1000).ToList(),
                resolutions,
                scales),
            notice,
            scale,
            AudioCodecFor(_session) is null ? null : _audio is not null,
            AllowTouch,
            UsbIpSetup.IsInstalled ? _mic is not null : null,
            LowLatency);
    }

    /// <summary>The receiver asked for other settings: apply them to the running stream, or put the old ones back.</summary>
    private async Task ConfigureAsync(ConfigureMessage request)
    {
        // A receiver may ask as soon as the first settings reach it, while sound and microphone are still starting:
        // wait for the stream instead of dropping the request (the receiver would wait for an answer that never comes).
        for (var i = 0; i < 100 && State is SessionState.Connecting or SessionState.Reconnecting && _session is not null; i++)
            await Task.Delay(100);
        await _reconfiguring.WaitAsync();
        try
        {
            if (_session is not { } session || State != SessionState.Streaming)
                return;
            var before = (Mode: Selected(ModeChoices), Monitor: Selected(MonitorChoices), Height: Selected(ResolutionChoices),
                Fps: Selected(FpsChoices), Mbps: Selected(BitrateChoices), LowLatency);

            string? notice = null;
            if (request.Mode is { } mode && mode != before.Mode)
            {
                if (mode == StreamModes.Extend && !CurrentSettings(null).Choices.Modes.Contains(StreamModes.Extend))
                    notice = "Sul PC lo schermo virtuale non è disponibile: attivalo una volta scegliendo Estendi in Altrove sul PC.";
                else
                {
                    Select(ModeChoices, ModeChoices.FirstOrDefault(c => c.Value == mode));
                    // The other mode has other resolutions: start from the recommended one.
                    if (request.MaxHeight is null)
                        SelectHeight(0);
                }
            }
            if (request.Screen is { } screen)
                Select(MonitorChoices, MonitorChoices.FirstOrDefault(c => c.Value.DeviceName == screen) ?? MonitorChoices.FirstOrDefault(c => c.IsSelected));
            if (request.MaxHeight is { } height and >= 0)
                SelectHeight(height);

            // The scale changes the virtual monitor in place: no new stream.
            if (request.Scale is { } percent && IsExtend && _streamTarget is { IsVirtual: true } virtualMonitor)
            {
                if (DisplayScale.Set(virtualMonitor.DeviceName, percent))
                {
                    _settings.ExtendScale = percent;
                    _settings.Save();
                }
                else
                    notice = $"Windows non ha accettato la scala {percent}%.";
            }
            if (request.Fps is { } fps)
                Select(FpsChoices, FpsChoices.FirstOrDefault(c => c.Value == fps) ?? FpsChoices.First(c => c.IsSelected));
            if (request.BitrateKbps is { } kbps)
                Select(BitrateChoices, BitrateChoices.FirstOrDefault(c => c.Value * 1000 == kbps) ?? BitrateChoices.First(c => c.IsSelected));

            if (request.LowLatency is { } wantLowLatency)
                LowLatency = wantLowLatency; // OnLowLatencyChanged saves it; the restart below applies it

            var after = (Mode: Selected(ModeChoices), Monitor: Selected(MonitorChoices), Height: Selected(ResolutionChoices),
                Fps: Selected(FpsChoices), Mbps: Selected(BitrateChoices), LowLatency);
            // Sound on or off changes nothing else.
            if (request.Audio is { } wantAudio)
                SendAudio = wantAudio; // OnSendAudioChanged turns it on or off
            if (request.Mic is { } wantMic && (UsbIpSetup.IsInstalled || !wantMic))
                UseTabletMic = wantMic; // OnUseTabletMicChanged too

            if (after == before)
            {
                session.SendSettings(CurrentSettings(notice));
                return;
            }
            SaveChoices();
            try
            {
                await StartStreamAsync(session, CancellationToken.None);
            }
            catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException
                or SharpGen.Runtime.SharpGenException or System.Runtime.InteropServices.COMException)
            {
                // Back to what worked, and tell the receiver why.
                Select(ModeChoices, ModeChoices.FirstOrDefault(c => c.Value == before.Mode));
                Select(MonitorChoices, MonitorChoices.FirstOrDefault(c => c.Value == before.Monitor));
                SelectHeight(before.Height);
                Select(FpsChoices, FpsChoices.FirstOrDefault(c => c.Value == before.Fps));
                Select(BitrateChoices, BitrateChoices.FirstOrDefault(c => c.Value == before.Mbps));
                LowLatency = before.LowLatency;
                SaveChoices();
                await StartStreamAsync(session, CancellationToken.None);
                session.SendSettings(CurrentSettings($"Non sono riuscito a cambiare: {ex.Message}"));
            }
        }
        catch (Exception ex)
        {
            App.Log($"Cambio impostazioni fallito: {ex}");
            await StopAsync(null);
            ShowError($"La trasmissione si è fermata cambiando le impostazioni: {ex.Message}");
        }
        finally
        {
            _reconfiguring.Release();
        }
    }

    private static string Describe(Exception ex, ReceiverItem receiver) => ex switch
    {
        System.Net.WebSockets.WebSocketException or System.Net.Sockets.SocketException or System.Net.Http.HttpRequestException =>
            $"{receiver.Name} non risponde su {receiver.Address}. Controlla che l'app Altrove sia aperta sul ricevitore e che siate sulla stessa rete.",
        TimeoutException => $"{receiver.Name} non ha risposto in tempo.",
        _ => ex.Message,
    };

    private void ShowError(string message)
    {
        HasError = true;
        Status = message;
    }

    private void OnStats(SenderStats s) => Application.Current?.Dispatcher.BeginInvoke(() =>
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
        Stats = string.Join(" · ", parts);
    });

    private async Task StopAsync(string? why)
    {
        _connecting?.Cancel(); // a reconnection in progress, if any
        if (await ReleaseStreamAsync(keepVirtualMonitor: false) is { } detachError)
            why = detachError;
        _connecting?.Dispose();
        _connecting = null;
        State = SessionState.Idle;
        Stats = "";
        if (why is not null)
        {
            HasError = false;
            Status = why;
        }
    }

    /// <summary>Lets go of the session and everything streaming through it. Returns why the virtual monitor stayed, if it did.</summary>
    private async Task<string?> ReleaseStreamAsync(bool keepVirtualMonitor)
    {
        var session = _session;
        var source = _source;
        _session = null;
        _source = null;
        if (session is not null)
        {
            session.StatsUpdated -= OnStats;
            session.TouchReceived -= OnTouch;
            session.MouseReceived -= OnMouse;
            session.KeyReceived -= OnKey;
            await session.DisposeAsync();
        }
        _touch?.Dispose();
        _touch = null;
        _mouse = null;
        _keyboard = null;
        if (_mic is not null)
            App.Log($"Microfono Altrove spento: ricevuti {_mic.PacketsReceived} pacchetti di voce, {_mic.SecondsDecoded:0.0} s decodificati.");
        _mic?.Dispose();
        _mic = null;
        _applied = null;
        _audio?.Dispose();
        _audio = null;
        _streamTarget = null;
        if (source is not null)
            await source.DisposeAsync();
        // Not only the one this stream attached: the virtual monitor is there only while Estendi streams.
        if (!keepVirtualMonitor && (_virtualAttached || VirtualMonitor.IsOnDesktop))
        {
            _virtualAttached = false;
            try
            {
                VirtualMonitor.Detach();
            }
            catch (InvalidOperationException ex)
            {
                return $"Non sono riuscito a staccare lo schermo virtuale: {ex.Message}";
            }
        }
        return null;
    }

    private void SaveChoices()
    {
        if (SelectedReceiver is { } receiver)
            _settings.LastReceiverId = receiver.Id;
        if (Selected(MonitorChoices) is { } monitor)
            _settings.LastMonitor = monitor.DeviceName;
        _settings.MaxHeight = Selected(ResolutionChoices);
        _settings.Fps = Selected(FpsChoices);
        _settings.BitrateMbps = Selected(BitrateChoices);
        _settings.Mode = Selected(ModeChoices) ?? StreamModes.Mirror;
        _settings.Save();
    }

    private bool _virtualAttached;

    /// <summary>
    /// The first time Estendi is used: explain, then install the driver through an elevated copy of
    /// Altrove (Windows asks for permission). False if the user declines or it fails.
    /// </summary>
    private async Task<bool> EnsureVirtualDisplayDriverAsync()
    {
        if (VirtualMonitor.IsDriverInstalled)
            return true;
        var answer = MessageBox.Show(
            "Per estendere lo schermo Altrove installa un driver video, Virtual Display Driver (open source e firmato), " +
            "che aggiunge a Windows un monitor virtuale. Il monitor esiste solo mentre trasmetti.\n\n" +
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
        // The new driver puts its monitor on the desktop at once: off it goes until a stream needs it.
        await Task.Delay(1500);
        try
        {
            VirtualMonitor.Detach();
        }
        catch (InvalidOperationException)
        {
        }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _browser.Dispose();
        _probing.Cancel();
        await StopAsync(null);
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
