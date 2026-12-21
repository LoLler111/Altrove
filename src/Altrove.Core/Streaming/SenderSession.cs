using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Altrove.Core.Protocol;
using Altrove.Core.Video;

namespace Altrove.Core.Streaming;

/// <param name="TargetKbps">The bitrate asked of the encoder now (the adaptive bitrate may keep it under the user's choice).</param>
/// <param name="CeilingKbps">The user's choice of bitrate.</param>
/// <param name="SenderMs">The PC's share of the latency: from capture to the frame handed to the network.</param>
/// <param name="LatencyMs">From capture to the receiver's screen, as the receiver measured it (receivers from 0.7).</param>
/// <param name="ReceiverMs">The receiver's share: from arrival to its screen.</param>
public sealed record SenderStats(
    double SentFps,
    double Mbps,
    double? RoundTripMs,
    double? ReceiverFps,
    int DroppedFrames,
    int QueuedFrames,
    int TargetKbps = 0,
    int CeilingKbps = 0,
    double? SenderMs = null,
    double? LatencyMs = null,
    double? ReceiverMs = null)
{
    /// <summary>What is left of the latency for the network (socket buffers, Wi-Fi), when all three are known.</summary>
    public double? NetworkMs => LatencyMs is { } total && SenderMs is { } sender && ReceiverMs is { } receiver
        ? Math.Max(0, total - sender - receiver)
        : null;

    /// <summary>"latenza 28 ms (PC 11 · rete 9 · tablet 8)", or null when the receiver does not measure it.</summary>
    public string? DescribeLatency()
    {
        if (LatencyMs is not { } total)
            return null;
        var parts = new List<string>();
        if (SenderMs is { } sender)
            parts.Add($"PC {sender:0}");
        if (NetworkMs is { } network)
            parts.Add($"rete {network:0}");
        if (ReceiverMs is { } receiver)
            parts.Add($"ricevitore {receiver:0}");
        return parts.Count > 0 ? $"latenza {total:0} ms ({string.Join(" · ", parts)})" : $"latenza {total:0} ms";
    }
}

/// <summary>What the sender keeps and asks for when a receiver wants to be paired (feature <see cref="Features.Pairing"/>).</summary>
public interface IPairingHandler
{
    /// <summary>The token of an earlier pairing with this receiver, if any.</summary>
    string? TokenFor(string receiverId);

    void Remember(string receiverId, string token);

    void Forget(string receiverId);

    /// <summary>The receiver shows a PIN: ask the user for it. Null when the user gives up.</summary>
    Task<string?> AskPinAsync(string receiverName, bool wrong, CancellationToken token);
}

/// <summary>The user gave up typing the PIN the receiver showed.</summary>
public sealed class PairingCancelledException() : OperationCanceledException("Abbinamento annullato.");

/// <summary>
/// The sender's side of one connection to a receiver: handshake, then video packets with control
/// messages in between. When the network cannot keep up it drops frames up to the next IDR, so the
/// delay never builds up (docs/PROTOCOLLO.md).
/// </summary>
public sealed class SenderSession : IAsyncDisposable
{
    /// <summary>Frames waiting to be sent before the queue is thrown away: about 130 ms at 60 fps.</summary>
    internal const int MaxQueuedFrames = 8;

    /// <summary>The same with "Riduci la latenza al minimo": about 50 ms at 60 fps, frames are dropped rather than late.</summary>
    internal const int LowLatencyQueuedFrames = 3;

    /// <summary>Audio packets waiting before the oldest are dropped: about half a second of 10 ms Opus packets.</summary>
    internal const int MaxQueuedAudio = 50;

    private readonly ClientWebSocket _socket;
    private readonly MessageReader _reader;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _lock = new();
    private readonly Queue<byte[]> _video = new();
    // Text messages, and the cursor shapes (binary) that must reach the receiver before the cursor messages naming them.
    private readonly Queue<object> _control = new();
    private readonly Queue<byte[]> _audio = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private IEncodedVideoSource? _source;
    // What the receiver was last told is coming (start); a frame in another codec (HEVC fell back to H.264) gets a new one first.
    private StartMessage? _announced;
    private int _queueLimit = MaxQueuedFrames;
    // The newest pointer position not sent yet: only the latest counts, it never queues up behind a slow network.
    private string? _cursor;
    private readonly HashSet<int> _cursorShapesSent = [];
    private bool _waitingForKeyframe;
    private string? _finalMessage;
    private Task? _sendLoop, _receiveLoop, _pingLoop;
    private int _closed;

    // Statistics, reset every second.
    private int _framesSent, _droppedTotal;
    private long _bytesSent;
    private long _statsStart;
    private double? _roundTripMs, _receiverFps, _latencyMs, _receiverMs;
    private long _senderMicros, _senderSamples;
    private int _overflows;

    // Adaptive bitrate: the encoder's rate follows what the network carries, up to the user's choice.
    private volatile AdaptiveBitrate? _adaptive;
    private int _ceilingKbps;

    /// <summary>Without a word from the receiver for this long (it answers a ping every second), the connection is lost.</summary>
    internal static TimeSpan SilenceLimit = TimeSpan.FromSeconds(8);
    private long _lastHeardMs;

    private SenderSession(ClientWebSocket socket, MessageReader reader, HelloMessage receiver)
    {
        _socket = socket;
        _reader = reader;
        Receiver = receiver;
    }

    public HelloMessage Receiver { get; }

    /// <summary>The bitrate goes down when the network falls behind and back up to the chosen one when it keeps up.</summary>
    public bool AdaptBitrate
    {
        get => Volatile.Read(ref _adaptBitrate);
        set
        {
            Volatile.Write(ref _adaptBitrate, value);
            // Off: straight back to the chosen rate.
            if (!value && _adaptive is { } adaptive && adaptive.CurrentKbps != _ceilingKbps)
            {
                _adaptive = new AdaptiveBitrate(_ceilingKbps);
                _source?.SetBitrate(_ceilingKbps);
            }
        }
    }

    private bool _adaptBitrate;

    /// <summary>
    /// Set when <see cref="Closed"/> is raised: true if the receiver may come back by itself (the network dropped,
    /// the receiver went silent or to the background), so connecting again is worth a try.
    /// </summary>
    public bool CanReconnect { get; private set; }

    /// <summary>Raised on a network thread for every key message (only if the hello announced <see cref="Features.Keyboard"/>).</summary>
    public event Action<KeyMessage>? KeyReceived;

    /// <summary>Raised about once a second while streaming.</summary>
    public event Action<SenderStats>? StatsUpdated;

    /// <summary>Raised once when the connection ends; the text says why, in Italian, for the user.</summary>
    public event Action<string>? Closed;

    public static Task<SenderSession> ConnectAsync(Uri receiver, HelloMessage self, CancellationToken token) =>
        ConnectAsync(receiver, self, null, token);

    /// <summary>
    /// Opens the connection and exchanges the hellos; then, if the receiver wants it, pairs with the token
    /// <paramref name="pairing"/> remembers or with the PIN it asks the user for.
    /// </summary>
    public static async Task<SenderSession> ConnectAsync(Uri receiver, HelloMessage self, IPairingHandler? pairing, CancellationToken token)
    {
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(5);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(ConnectTimeout);
            await socket.ConnectAsync(receiver, timeout.Token);
            await SendTextAsync(socket, self.ToJson(), timeout.Token);
            var reader = new MessageReader(socket);
            HelloMessage? hello = null;
            while (hello is null)
            {
                var text = await reader.NextTextAsync(timeout.Token)
                    ?? throw new IOException("Il ricevitore ha chiuso la connessione.");
                switch (ControlMessage.Parse(text))
                {
                    case HelloMessage h:
                        hello = h;
                        break;
                    case ByeMessage bye:
                        throw new IOException($"Il ricevitore ha rifiutato la connessione ({bye.Reason}).");
                }
            }
            if (hello.Protocol != AltroveProtocol.Version)
            {
                await SendTextAsync(socket, new ByeMessage(ByeReasons.Protocol).ToJson(), timeout.Token);
                throw new IOException($"Il ricevitore usa il protocollo {hello.Protocol}, questa app il {AltroveProtocol.Version}: aggiorna l'app più vecchia.");
            }
            if (hello.Supports(Features.Pairing))
            {
                if (pairing is null)
                {
                    await SendTextAsync(socket, new ByeMessage(ByeReasons.Pairing).ToJson(), timeout.Token);
                    throw new IOException($"{hello.Name} chiede un PIN per collegarsi: usa Altrove sul PC.");
                }
                await PairAsync(socket, reader, hello, pairing, timeout, token);
            }
            return new SenderSession(socket, reader, hello);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(8);

    /// <summary>pair → paired, with a PIN typed by the user when the receiver does not know (or no longer knows) the token.</summary>
    private static async Task PairAsync(ClientWebSocket socket, MessageReader reader, HelloMessage receiver, IPairingHandler pairing,
        CancellationTokenSource timeout, CancellationToken userToken)
    {
        var saved = pairing.TokenFor(receiver.Id);
        await SendTextAsync(socket, new PairMessage(Token: saved).ToJson(), timeout.Token);
        while (true)
        {
            var text = await reader.NextTextAsync(timeout.Token)
                ?? throw new IOException($"{receiver.Name} ha chiuso la connessione durante l'abbinamento.");
            switch (ControlMessage.Parse(text))
            {
                case PairedMessage paired:
                    pairing.Remember(receiver.Id, paired.Token);
                    return;
                case PinRequiredMessage request:
                    if (saved is not null)
                    {
                        // The receiver forgot this PC (its data was cleared, or the user removed it).
                        pairing.Forget(receiver.Id);
                        saved = null;
                    }
                    // The user takes the time they need; the receiver has its own limit.
                    timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                    var pin = await pairing.AskPinAsync(receiver.Name, request.Wrong, userToken);
                    if (string.IsNullOrWhiteSpace(pin))
                    {
                        await SendTextAsync(socket, new ByeMessage(ByeReasons.User).ToJson(), CancellationToken.None);
                        throw new PairingCancelledException();
                    }
                    timeout.CancelAfter(ConnectTimeout);
                    await SendTextAsync(socket, new PairMessage(Pin: pin.Trim()).ToJson(), timeout.Token);
                    break;
                case PingMessage ping:
                    await SendTextAsync(socket, new PongMessage(ping.T).ToJson(), timeout.Token);
                    break;
                case ByeMessage bye:
                    throw new IOException(bye.Reason == ByeReasons.Pairing
                        ? $"{receiver.Name} ha rifiutato il collegamento (PIN sbagliato o rifiutato sul ricevitore)."
                        : $"{receiver.Name} ha chiuso la connessione durante l'abbinamento ({bye.Reason}).");
            }
        }
    }

    /// <summary>The stream size for this receiver: the source fitted within the receiver's decoder limits.</summary>
    public (int Width, int Height) PlanSize(int sourceWidth, int sourceHeight, int? userMaxHeight = null)
    {
        var maxWidth = Receiver.MaxWidth ?? Receiver.Display?.Width ?? 1920;
        var maxHeight = Receiver.MaxHeight ?? Receiver.Display?.Height ?? 1080;
        if (userMaxHeight is > 0)
        {
            // "720p" means at most 1280×720 for a 16:9 screen; a wider screen gets fewer lines instead.
            maxHeight = Math.Min(maxHeight, userMaxHeight.Value);
            maxWidth = Math.Min(maxWidth, (int)Math.Round(userMaxHeight.Value * 16.0 / 9));
        }
        return StreamSizing.Fit(sourceWidth, sourceHeight, maxWidth, maxHeight);
    }

    /// <summary>Raised on a network thread for every touch message (only if the hello announced <see cref="Features.Touch"/>).</summary>
    public event Action<TouchMessage>? TouchReceived;

    /// <summary>Raised on a network thread for every mouse message (only if the hello announced <see cref="Features.Mouse"/>).</summary>
    public event Action<MouseMessage>? MouseReceived;

    /// <summary>The receiver started sending its microphone in this format (feature <see cref="Features.Mic"/>).</summary>
    public event Action<MicStartMessage>? MicStarted;

    public event Action? MicStopped;

    /// <summary>One packet of the receiver's microphone (binary kind 3, header stripped), on the network thread; valid only during the call.</summary>
    public event Action<ReadOnlyMemory<byte>>? MicPacketReceived;

    private void OnBinary(ReadOnlyMemory<byte> packet)
    {
        if (packet.Length > VideoPacket.HeaderSize && packet.Span[0] == VideoPacket.KindMic)
            MicPacketReceived?.Invoke(packet[VideoPacket.HeaderSize..]);
    }

    /// <summary>Raised on a network thread when the receiver asks to change settings.</summary>
    public event Action<ConfigureMessage>? ConfigureRequested;

    /// <param name="cursorScale">
    /// Not null when the receiver draws the pointer (feature <see cref="Features.Cursor"/>): the picture comes without it, and
    /// this is how many pixels of the picture make one pixel of the PC's screen (see <see cref="StartMessage"/>).
    /// </param>
    public async Task StartAsync(IEncodedVideoSource source, EncoderSettings settings, string mode, CancellationToken token, double? cursorScale = null)
    {
        if (_sendLoop is not null)
            throw new InvalidOperationException("Already streaming.");
        _statsStart = _clock.ElapsedTicks;
        _lastHeardMs = _clock.ElapsedMilliseconds;
        _sendLoop = Task.Run(SendLoopAsync);
        _receiveLoop = Task.Run(ReceiveLoopAsync);
        _pingLoop = Task.Run(PingLoopAsync);
        await SwitchSourceAsync(source, settings, mode, token, cursorScale);
    }

    /// <summary>
    /// Streams from <paramref name="source"/> from now on, without closing the connection: the receiver gets a
    /// new start and restarts its decoder. The previous source is let go but not disposed: that is the caller's.
    /// </summary>
    public async Task SwitchSourceAsync(IEncodedVideoSource source, EncoderSettings settings, string mode, CancellationToken token, double? cursorScale = null)
    {
        if (_sendLoop is null)
            throw new InvalidOperationException("Not started.");
        DetachSource();
        // A new stream on the same network starts where the old one had settled, not at the top.
        _ceilingKbps = settings.BitrateKbps;
        _adaptive = new AdaptiveBitrate(settings.BitrateKbps, AdaptBitrate ? _adaptive?.CurrentKbps : null);
        lock (_lock)
            _queueLimit = settings.LowLatency ? LowLatencyQueuedFrames : MaxQueuedFrames;
        _source = source;
        source.FrameEncoded += OnFrame;
        source.Failed += OnSourceFailed;
        var drawsCursor = cursorScale is not null && Receiver.Supports(Features.Cursor);
        var start = new StartMessage(settings.Codec, settings.Width, settings.Height, settings.Fps, mode, settings.LowLatency ? true : null,
            drawsCursor ? true : null, drawsCursor ? Math.Round(cursorScale!.Value, 4) : null);
        lock (_lock)
        {
            _announced = start;
            _control.Enqueue(start.ToJson());
        }
        Wake();
        await source.StartAsync(settings with { BitrateKbps = _adaptive.CurrentKbps }, token);
    }

    /// <summary>True once <see cref="StartAsync"/> ran: later sources go through <see cref="SwitchSourceAsync"/>.</summary>
    public bool IsStarted => _sendLoop is not null;

    /// <summary>
    /// Stops listening to the current source, before the caller disposes it: nothing it does from now on
    /// (frames, errors while shutting down) reaches the receiver. The connection stays open.
    /// </summary>
    public void DetachSource()
    {
        if (_source is { } previous)
        {
            previous.FrameEncoded -= OnFrame;
            previous.Failed -= OnSourceFailed;
        }
        _source = null;
        lock (_lock)
        {
            // Frames of the old stream mean nothing to the new decoder; nothing is sendable before the first IDR.
            _video.Clear();
            _waitingForKeyframe = true;
        }
    }

    /// <summary>True when the receiver can play sound in <paramref name="codec"/> (its hello listed it).</summary>
    public bool ReceiverPlays(string codec) => Receiver.AudioCodecs?.Contains(codec) == true;

    /// <summary>Announces the audio format; packets sent with <see cref="SendAudio"/> follow it.</summary>
    public void StartAudio(AudioStartMessage format) => EnqueueControl(format);

    public void StopAudio()
    {
        lock (_lock)
            _audio.Clear();
        EnqueueControl(new AudioStopMessage());
    }

    /// <summary>Queues one audio packet; if the network is behind, the oldest sound goes first.</summary>
    public void SendAudio(ReadOnlySpan<byte> payload, long presentationMicros)
    {
        if (_closed != 0)
            return;
        var packet = VideoPacket.EncodeAudio(payload, presentationMicros);
        lock (_lock)
        {
            while (_audio.Count >= MaxQueuedAudio)
                _audio.Dequeue();
            _audio.Enqueue(packet);
        }
        Wake();
    }

    /// <summary>Tells the receiver what is streaming and what it may change (feature <see cref="Features.Configure"/>).</summary>
    public void SendSettings(SettingsMessage settings) => EnqueueControl(settings);

    /// <summary>Whether the receiver's last touch put the focus in a text field (feature <see cref="Features.TextInput"/>).</summary>
    public void SendTextInput(bool active)
    {
        if (Receiver.Supports(Features.TextInput))
            EnqueueControl(new TextInputMessage(active));
    }

    private void OnSourceFailed(Exception error) => _ = CloseAsync($"Errore nella cattura dello schermo: {error.Message}", ByeReasons.Error);

    private void OnFrame(EncodedFrame frame)
    {
        if (_closed != 0)
            return;
        var flags = VideoPacketFlags.None;
        if (frame.IsKeyframe)
        {
            flags |= VideoPacketFlags.Keyframe;
            if (VideoBitstream.Describe(frame.Codec, frame.Data).HasParameterSets)
                flags |= VideoPacketFlags.ParameterSets;
        }
        var packet = VideoPacket.Encode(frame.Data, frame.TimestampMicros, flags);
        var askKeyframe = false;
        lock (_lock)
        {
            if (_announced is { } announced && announced.Codec != frame.Codec)
            {
                // The encoder is another codec than announced (no HEVC encoder, or it broke): a new start before its
                // first frame, which is a keyframe, so the receiver sets up the right decoder.
                _announced = announced with { Codec = frame.Codec };
                _control.Enqueue(_announced.ToJson());
                _video.Clear();
                _waitingForKeyframe = true;
            }
            if (frame.IsKeyframe)
                _waitingForKeyframe = false;
            if (_waitingForKeyframe)
            {
                _droppedTotal++;
                return;
            }
            if (_video.Count >= _queueLimit && !frame.IsKeyframe)
            {
                // The network is behind: throw the backlog away and restart from a fresh IDR.
                _overflows++;
                _droppedTotal += _video.Count + 1;
                _video.Clear();
                _waitingForKeyframe = true;
                askKeyframe = true;
            }
            else
            {
                if (frame.IsKeyframe && _video.Count >= _queueLimit)
                {
                    _droppedTotal += _video.Count;
                    _video.Clear();
                }
                _video.Enqueue(packet);
            }
        }
        if (askKeyframe)
            _source?.RequestKeyframe();
        Wake();
    }

    /// <summary>The codec of the frames going out now, as the receiver was told in the last start.</summary>
    public string? Codec
    {
        get
        {
            lock (_lock)
                return _announced?.Codec;
        }
    }

    /// <summary>
    /// The PC's pointer (feature <see cref="Features.Cursor"/>): its shape goes out once per connection, before the first
    /// position naming it; positions not sent yet are replaced by the newest.
    /// </summary>
    public void SendCursor(CursorMessage position, CursorShape? shape)
    {
        if (_closed != 0 || !Receiver.Supports(Features.Cursor))
            return;
        lock (_lock)
        {
            if (shape is not null && _cursorShapesSent.Add(shape.Id))
                _control.Enqueue(shape.Encode());
            _cursor = position.ToJson();
        }
        Wake();
    }

    /// <summary>True when the receiver already has this shape: the caller need not render it again.</summary>
    public bool HasCursorShape(int id)
    {
        lock (_lock)
            return _cursorShapesSent.Contains(id);
    }

    /// <summary>
    /// There is something in the queues (put there before this call). One pending wake is enough: the send loop empties
    /// every queue each time. Safe from any thread at any time, also while the session is being let go: the semaphore is
    /// never disposed, because the capture, sound and pointer threads may be inside this while <see cref="DisposeAsync"/>
    /// runs, and an exception on one of them could end the whole program.
    /// </summary>
    private void Wake()
    {
        if (_wake.CurrentCount == 0)
            _wake.Release();
    }

    private void EnqueueControl(ControlMessage message)
    {
        lock (_lock)
            _control.Enqueue(message.ToJson());
        Wake();
    }

    private async Task SendLoopAsync()
    {
        var token = _stop.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await _wake.WaitAsync(token);
                while (true)
                {
                    string? text = null;
                    byte[]? packet = null;
                    var isVideo = false;
                    lock (_lock)
                    {
                        // Control first, then the pointer, then sound (small, and late sound is worse than a late frame),
                        // then video.
                        if (_control.Count > 0)
                        {
                            switch (_control.Dequeue())
                            {
                                case string message:
                                    text = message;
                                    break;
                                case byte[] binary:
                                    packet = binary;
                                    break;
                            }
                        }
                        else if (_cursor is not null)
                        {
                            text = _cursor;
                            _cursor = null;
                        }
                        else if (_audio.Count > 0)
                            packet = _audio.Dequeue();
                        else if (_video.Count > 0)
                        {
                            packet = _video.Dequeue();
                            isVideo = true;
                        }
                    }
                    if (text is not null && ReferenceEquals(text, _finalMessage))
                    {
                        await SendTextAsync(_socket, text, token);
                        await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, token);
                        return;
                    }
                    if (text is not null)
                        await SendTextAsync(_socket, text, token);
                    else if (packet is not null)
                    {
                        await _socket.SendAsync(packet, WebSocketMessageType.Binary, true, token);
                        if (isVideo)
                        {
                            Interlocked.Increment(ref _framesSent);
                            CountSenderLatency(packet);
                        }
                        Interlocked.Add(ref _bytesSent, packet.Length);
                    }
                    else
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            _ = CloseAsync("La connessione con il ricevitore si è interrotta.", null, canReconnect: true);
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var token = _stop.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var text = await _reader.NextTextAsync(token, OnBinary);
                if (text is null)
                {
                    // Closed without a goodbye: the app was killed, or the network took the connection down.
                    _ = CloseAsync("Il ricevitore ha chiuso la connessione.", null, canReconnect: true);
                    return;
                }
                Volatile.Write(ref _lastHeardMs, _clock.ElapsedMilliseconds);
                ControlMessage? message;
                try
                {
                    message = ControlMessage.Parse(text);
                }
                catch (JsonException)
                {
                    continue;
                }
                switch (message)
                {
                    case KeyframeMessage:
                        lock (_lock)
                        {
                            _video.Clear();
                            _waitingForKeyframe = true;
                        }
                        _source?.RequestKeyframe();
                        break;
                    case PingMessage ping:
                        EnqueueControl(new PongMessage(ping.T, MediaClock.NowMicros));
                        break;
                    case PongMessage pong:
                        _roundTripMs = _clock.ElapsedMilliseconds - pong.T;
                        break;
                    case StatsMessage stats:
                        _receiverFps = stats.Fps;
                        _latencyMs = stats.LatencyMs;
                        _receiverMs = stats.ReceiverMs;
                        break;
                    case TouchMessage touch:
                        TouchReceived?.Invoke(touch);
                        break;
                    case MouseMessage mouse:
                        MouseReceived?.Invoke(mouse);
                        break;
                    case ConfigureMessage configure:
                        ConfigureRequested?.Invoke(configure);
                        break;
                    case MicStartMessage micStart:
                        MicStarted?.Invoke(micStart);
                        break;
                    case MicStopMessage:
                        MicStopped?.Invoke();
                        break;
                    case KeyMessage key:
                        KeyReceived?.Invoke(key);
                        break;
                    case ByeMessage bye:
                        var (why, retry) = bye.Reason switch
                        {
                            ByeReasons.Replaced => ("Un altro dispositivo ha preso il ricevitore.", false),
                            ByeReasons.Away => ("Il ricevitore è passato in secondo piano o ha spento lo schermo.", true),
                            ByeReasons.Update => ("Il ricevitore chiede una versione più recente di Altrove sul PC.", false),
                            _ => ("Il ricevitore ha chiuso la trasmissione.", false),
                        };
                        _ = CloseAsync(why, null, retry);
                        return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            _ = CloseAsync("La connessione con il ricevitore si è interrotta.", null, canReconnect: true);
        }
    }

    private async Task PingLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                EnqueueControl(new PingMessage(_clock.ElapsedMilliseconds));
                await Task.Delay(1000, _stop.Token);
                // A Wi-Fi that drops leaves the socket open for minutes: the missing pongs tell first.
                if (_clock.ElapsedMilliseconds - Volatile.Read(ref _lastHeardMs) > SilenceLimit.TotalMilliseconds)
                {
                    _ = CloseAsync("Il ricevitore non risponde più.", null, canReconnect: true);
                    return;
                }
                ReportStatsIfDue();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>From capture (the packet's instant, on <see cref="MediaClock"/>) to the socket taking the frame.</summary>
    private void CountSenderLatency(byte[] packet)
    {
        if (packet.Length < VideoPacket.HeaderSize)
            return;
        var micros = MediaClock.NowMicros - BinaryPrimitives.ReadInt64BigEndian(packet.AsSpan(2, 8));
        // A source on another clock (tests) gives nonsense: leave it out.
        if (micros is < 0 or > 10_000_000)
            return;
        Interlocked.Add(ref _senderMicros, micros);
        Interlocked.Increment(ref _senderSamples);
    }

    private void ReportStatsIfDue()
    {
        var now = _clock.ElapsedTicks;
        var elapsed = (now - Interlocked.Read(ref _statsStart)) / (double)Stopwatch.Frequency;
        if (elapsed < 1)
            return;
        _statsStart = now;
        var frames = Interlocked.Exchange(ref _framesSent, 0);
        var bytes = Interlocked.Exchange(ref _bytesSent, 0);
        var senderSamples = Interlocked.Exchange(ref _senderSamples, 0);
        var senderMicros = Interlocked.Exchange(ref _senderMicros, 0);
        double? senderMs = senderSamples > 0 ? senderMicros / 1000.0 / senderSamples : null;
        int queued, dropped, overflows;
        lock (_lock)
        {
            queued = _video.Count;
            dropped = _droppedTotal;
            overflows = _overflows;
            _overflows = 0;
        }
        var target = _ceilingKbps;
        if (AdaptBitrate && _adaptive is { } adaptive && _source is { } source)
        {
            if (adaptive.Update(new NetworkSample(_roundTripMs, overflows, queued, frames)))
                source.SetBitrate(adaptive.CurrentKbps);
            target = adaptive.CurrentKbps;
        }
        StatsUpdated?.Invoke(new SenderStats(frames / elapsed, bytes * 8 / elapsed / 1_000_000, _roundTripMs, _receiverFps, dropped, queued,
            target, _ceilingKbps, senderMs, _latencyMs, _receiverMs));
    }

    /// <summary>Ends the session, telling the receiver why if it is still listening.</summary>
    public Task StopAsync() => CloseAsync("Trasmissione fermata.", ByeReasons.User);

    private async Task CloseAsync(string why, string? byeReason, bool canReconnect = false)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        CanReconnect = canReconnect;
        if (_source is not null)
        {
            _source.FrameEncoded -= OnFrame;
            _source.Failed -= OnSourceFailed;
        }
        if (byeReason is not null && _socket.State == WebSocketState.Open)
        {
            // The send loop owns the socket's sending side: hand it the goodbye as its last message.
            var bye = new ByeMessage(byeReason).ToJson();
            if (_sendLoop is { IsCompleted: false })
            {
                lock (_lock)
                {
                    _video.Clear();
                    _control.Clear();
                    _audio.Clear();
                    _cursor = null;
                    _finalMessage = bye;
                    _control.Enqueue(bye);
                }
                Wake();
                try
                {
                    await _sendLoop.WaitAsync(TimeSpan.FromSeconds(1));
                }
                catch (TimeoutException)
                {
                }
            }
            else
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await SendTextAsync(_socket, bye, timeout.Token);
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
                }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
                {
                }
            }
        }
        _stop.Cancel();
        Closed?.Invoke(why);
    }

    private static Task SendTextAsync(ClientWebSocket socket, string text, CancellationToken token) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, token);

    /// <summary>
    /// Reads the receiver's messages into buffers it keeps: touches, the pointer and the microphone bring a few hundred
    /// small ones a second, and a new 16 KB buffer for each was most of the garbage made during a stream.
    /// </summary>
    private sealed class MessageReader(ClientWebSocket socket)
    {
        private const int MaxMessage = 1024 * 1024;
        private readonly byte[] _buffer = new byte[16 * 1024];
        // Messages longer than the buffer, or that come in pieces.
        private readonly MemoryStream _long = new();

        /// <summary>
        /// The next text message; binary ones go to <paramref name="onBinary"/> (the receiver's microphone, valid only
        /// during the call), or are skipped. Null when the socket closes.
        /// </summary>
        public async Task<string?> NextTextAsync(CancellationToken token, Action<ReadOnlyMemory<byte>>? onBinary = null)
        {
            _long.SetLength(0);
            while (true)
            {
                var result = await socket.ReceiveAsync(_buffer.AsMemory(), token);
                if (result.MessageType == WebSocketMessageType.Close)
                    return null;
                ReadOnlyMemory<byte> message = _buffer.AsMemory(0, result.Count);
                if (!result.EndOfMessage || _long.Length > 0)
                {
                    _long.Write(message.Span);
                    if (_long.Length > MaxMessage)
                        throw new IOException("Control message too large.");
                    if (!result.EndOfMessage)
                        continue;
                    message = _long.GetBuffer().AsMemory(0, (int)_long.Length);
                }
                if (result.MessageType == WebSocketMessageType.Text)
                    return Encoding.UTF8.GetString(message.Span);
                onBinary?.Invoke(message);
                _long.SetLength(0);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync("Trasmissione fermata.", ByeReasons.User);
        foreach (var loop in new[] { _sendLoop, _receiveLoop, _pingLoop })
        {
            if (loop is null)
                continue;
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
            }
        }
        _socket.Dispose();
        _stop.Dispose();
    }
}
