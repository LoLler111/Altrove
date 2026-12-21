using Altrove.Capture.Audio;
using Altrove.Capture.Microphone;
using Altrove.Core.Protocol;
using Altrove.Core.Streaming;

namespace Altrove.App;

/// <summary>
/// The PC's sound for every receiver that wants it: one capture of what Windows plays, each packet sent to all of
/// them. Receivers that cannot play the format of the running capture get no sound (they all play Opus).
/// When Windows' output changes or goes away (headphones plugged in or out) the capture starts again on the new one.
/// </summary>
/// <remarks>
/// A capture is never disposed while holding the lock: that waits for its thread, which may be in
/// <see cref="Broadcast"/>. Broadcast takes no lock at all, for the same reason.
/// </remarks>
internal sealed class AudioHub : IDisposable
{
    private static readonly TimeSpan RestartDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(2);

    private readonly object _lock = new();
    // Replaced, never changed: the capture thread reads it without the lock.
    private volatile SenderSession[] _sessions = [];
    private LoopbackAudio? _audio;
    // The format the sessions were told: a capture that starts again keeps it.
    private string _codec = AudioCodecs.Opus;

    /// <summary>The format this receiver plays best, or null if it plays none (older receivers).</summary>
    public static string? CodecFor(SenderSession? session) =>
        session is null ? null
        : session.ReceiverPlays(AudioCodecs.Opus) ? AudioCodecs.Opus
        : session.ReceiverPlays(AudioCodecs.Pcm) ? AudioCodecs.Pcm
        : null;

    public bool Has(SenderSession session) => _sessions.Contains(session);

    public void Add(SenderSession session)
    {
        if (CodecFor(session) is not { } codec)
            return;
        lock (_lock)
        {
            if (_sessions.Contains(session))
                return;
            if (_sessions.Length == 0)
            {
                if (TryStart(codec) is { } error)
                {
                    App.Log($"Audio non disponibile: {error}");
                    return;
                }
            }
            else if (_codec != codec && !session.ReceiverPlays(_codec))
            {
                App.Log($"Audio non mandato a {session.Receiver.Name}: non riproduce {_codec}.");
                return;
            }
            session.StartAudio(LoopbackAudio.FormatOf(_codec));
            _sessions = [.. _sessions, session];
        }
    }

    /// <summary>Starts a capture; returns why it could not. Caller holds <see cref="_lock"/>.</summary>
    private string? TryStart(string codec)
    {
        LoopbackAudio? audio = null;
        try
        {
            audio = new LoopbackAudio(codec);
            var started = audio;
            audio.PacketReady += Broadcast;
            audio.Failed += ex => OnLost(started, ex.Message);
            audio.OutputChanged += () => OnLost(started, "l'uscita predefinita di Windows è cambiata");
            audio.Start();
            _audio = audio;
            _codec = codec;
            App.Log($"Audio acceso: {codec}, da «{audio.DeviceName}».");
            return null;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            audio?.Dispose(); // its thread never started: nothing to wait for
            return ex.Message;
        }
    }

    // On the capture's thread or one of Windows': disposing the capture there would wait for itself.
    private void OnLost(LoopbackAudio audio, string why) => _ = Task.Run(() => RestartAsync(audio, why));

    /// <summary>The capture stopped by itself: another one takes its place as soon as Windows has an output, while someone listens.</summary>
    private async Task RestartAsync(LoopbackAudio lost, string why)
    {
        lock (_lock)
        {
            // Turned off, or already being replaced (Windows reports one change several times).
            if (!ReferenceEquals(_audio, lost))
                return;
            _audio = null;
        }
        lost.Dispose();
        App.Log($"Audio interrotto: {why}. Lo riavvio.");
        string? reported = null;
        for (var wait = RestartDelay; ; wait = RetryInterval)
        {
            await Task.Delay(wait);
            lock (_lock)
            {
                if (_sessions.Length == 0 || _audio is not null)
                    return;
                if (TryStart(_codec) is not { } error)
                    return;
                if (error != reported)
                    App.Log($"Audio non ancora disponibile: {error}");
                reported = error;
            }
        }
    }

    /// <param name="tell">False when the connection is already gone.</param>
    public void Remove(SenderSession session, bool tell = true)
    {
        LoopbackAudio? stopped = null;
        lock (_lock)
        {
            if (!_sessions.Contains(session))
                return;
            _sessions = _sessions.Where(s => s != session).ToArray();
            if (tell)
                session.StopAudio();
            if (_sessions.Length == 0)
                (stopped, _audio) = (_audio, null);
        }
        Stop(stopped);
    }

    private void Broadcast(byte[] packet, long time)
    {
        foreach (var session in _sessions)
            session.SendAudio(packet, time);
    }

    private static void Stop(LoopbackAudio? audio)
    {
        if (audio is null)
            return;
        audio.Dispose();
        App.Log("Audio spento.");
    }

    public void Dispose()
    {
        LoopbackAudio? stopped;
        lock (_lock)
        {
            _sessions = [];
            (stopped, _audio) = (_audio, null);
        }
        Stop(stopped);
    }
}

/// <summary>
/// "Microfono Altrove": one microphone in Windows, fed by one receiver at a time, the first that starts sending its
/// voice; another one is heard once that one stops.
/// </summary>
internal sealed class MicHub : IDisposable
{
    private readonly object _lock = new();
    private MicBridge? _bridge;
    private SenderSession? _owner;

    public bool IsRunning
    {
        get
        {
            lock (_lock)
                return _bridge is not null;
        }
    }

    /// <summary>The bridge runs while <paramref name="wanted"/>: box ticked, usbip-win2 installed, something streaming.</summary>
    public void Apply(bool wanted)
    {
        lock (_lock)
        {
            if (wanted && _bridge is null)
            {
                try
                {
                    _bridge = new MicBridge();
                    App.Log("Microfono Altrove acceso.");
                }
                catch (System.Net.Sockets.SocketException ex)
                {
                    App.Log($"Microfono Altrove non avviato: {ex.Message}");
                }
            }
            else if (!wanted && _bridge is not null)
                StopBridge();
        }
    }

    /// <summary>Wires a receiver's voice to the bridge.</summary>
    public void Connect(SenderSession session)
    {
        session.MicStarted += format => Begin(session, format);
        session.MicStopped += () => End(session);
        session.MicPacketReceived += packet => Push(session, packet);
    }

    private void Begin(SenderSession session, MicStartMessage format)
    {
        lock (_lock)
        {
            if (_owner is not null && _owner != session)
            {
                App.Log($"Voce di {session.Receiver.Name} ignorata: il microfono è già di {_owner.Receiver.Name}.");
                return;
            }
            _owner = session;
            _bridge?.Begin(format);
        }
    }

    /// <summary>The receiver stopped its voice, or its connection ended.</summary>
    public void End(SenderSession session)
    {
        lock (_lock)
        {
            if (_owner != session)
                return;
            _owner = null;
            _bridge?.End();
        }
    }

    private void Push(SenderSession session, ReadOnlyMemory<byte> packet)
    {
        lock (_lock)
        {
            if (_owner == session)
                _bridge?.Push(packet);
        }
    }

    private void StopBridge()
    {
        App.Log($"Microfono Altrove spento: ricevuti {_bridge!.PacketsReceived} pacchetti di voce, {_bridge.SecondsDecoded:0.0} s decodificati.");
        _bridge.Dispose();
        _bridge = null;
        _owner = null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_bridge is not null)
                StopBridge();
        }
    }
}
