using Altrove.Capture.Audio;
using Altrove.Capture.Microphone;
using Altrove.Core.Protocol;
using Altrove.Core.Streaming;

namespace Altrove.App;

/// <summary>
/// The PC's sound for every receiver that wants it: one capture of what Windows plays, each packet sent to all of
/// them. Receivers that cannot play the format of the running capture get no sound (they all play Opus).
/// </summary>
internal sealed class AudioHub : IDisposable
{
    private readonly object _lock = new();
    private readonly List<SenderSession> _sessions = [];
    private LoopbackAudio? _audio;

    /// <summary>The format this receiver plays best, or null if it plays none (older receivers).</summary>
    public static string? CodecFor(SenderSession? session) =>
        session is null ? null
        : session.ReceiverPlays(AudioCodecs.Opus) ? AudioCodecs.Opus
        : session.ReceiverPlays(AudioCodecs.Pcm) ? AudioCodecs.Pcm
        : null;

    public bool Has(SenderSession session)
    {
        lock (_lock)
            return _sessions.Contains(session);
    }

    public void Add(SenderSession session)
    {
        if (CodecFor(session) is not { } codec)
            return;
        lock (_lock)
        {
            if (_sessions.Contains(session))
                return;
            if (_audio is null)
            {
                try
                {
                    var audio = new LoopbackAudio(codec);
                    audio.PacketReady += Broadcast;
                    audio.Failed += ex => App.Log($"Audio interrotto: {ex.Message}");
                    audio.Start();
                    _audio = audio;
                    App.Log($"Audio acceso: {codec}, da «{audio.DeviceName}».");
                }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
                {
                    App.Log($"Audio non disponibile: {ex.Message}");
                    return;
                }
            }
            else if (_audio.Codec != codec && !session.ReceiverPlays(_audio.Codec))
            {
                App.Log($"Audio non mandato a {session.Receiver.Name}: non riproduce {_audio.Codec}.");
                return;
            }
            session.StartAudio(_audio.Format);
            _sessions.Add(session);
        }
    }

    /// <param name="tell">False when the connection is already gone.</param>
    public void Remove(SenderSession session, bool tell = true)
    {
        lock (_lock)
        {
            if (!_sessions.Remove(session))
                return;
            if (tell)
                session.StopAudio();
            if (_sessions.Count == 0)
                StopCapture();
        }
    }

    private void Broadcast(byte[] packet, long time)
    {
        SenderSession[] sessions;
        lock (_lock)
            sessions = [.. _sessions];
        foreach (var session in sessions)
            session.SendAudio(packet, time);
    }

    private void StopCapture()
    {
        if (_audio is null)
            return;
        _audio.Dispose();
        _audio = null;
        App.Log("Audio spento.");
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _sessions.Clear();
            StopCapture();
        }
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
