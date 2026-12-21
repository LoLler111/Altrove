using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Altrove.Core.Protocol;
using Altrove.Core.Streaming;

namespace Altrove.Core.Tests;

public class SenderSessionTests
{
    private static readonly HelloMessage Sender = new(AltroveProtocol.Version, Roles.Sender, "pc", "PC-TEST", "0.1.0");

    [Fact]
    public async Task Handshake_start_and_frames_reach_the_receiver()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var session = await SenderSession.ConnectAsync(receiver.Uri, Sender, CancellationToken.None);
        Assert.Equal("Tab A", session.Receiver.Name);
        Assert.Equal((1920, 1080), session.PlanSize(2560, 1440));
        Assert.Equal((1280, 720), session.PlanSize(2560, 1440, 720));

        var source = new FakeSource();
        await session.StartAsync(source, new EncoderSettings(1920, 1080, 60, 8000), StreamModes.Mirror, CancellationToken.None);

        source.Emit(Delta(1)); // before any IDR: dropped
        source.Emit(Idr(2));
        source.Emit(Delta(3));

        var hello = Assert.IsType<HelloMessage>(await receiver.NextControlAsync());
        Assert.Equal("PC-TEST", hello.Name);
        var start = Assert.IsType<StartMessage>(await receiver.NextControlAsync(skipPings: true));
        Assert.Equal(1920, start.Width);

        var first = await receiver.NextVideoAsync();
        Assert.True(VideoPacket.TryDecode(first, out var flags, out var pts, out _));
        Assert.Equal(VideoPacketFlags.Keyframe | VideoPacketFlags.ParameterSets, flags);
        Assert.Equal(2, pts);
        Assert.True(VideoPacket.TryDecode(await receiver.NextVideoAsync(), out flags, out pts, out _));
        Assert.Equal(VideoPacketFlags.None, flags);
        Assert.Equal(3, pts);

        // A keyframe request reaches the encoder and holds deltas back until the next IDR.
        await receiver.SendAsync(new KeyframeMessage());
        await WaitUntil(() => source.KeyframeRequests > 0);
        source.Emit(Delta(4));
        source.Emit(Idr(5));
        Assert.True(VideoPacket.TryDecode(await receiver.NextVideoAsync(), out _, out pts, out _));
        Assert.Equal(5, pts);

        var closed = new TaskCompletionSource<string>();
        session.Closed += why => closed.TrySetResult(why);
        await session.StopAsync();
        var bye = Assert.IsType<ByeMessage>(await receiver.NextControlAsync(skipPings: true));
        Assert.Equal(ByeReasons.User, bye.Reason);
        Assert.Equal("Trasmissione fermata.", await closed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Low_latency_reaches_the_receiver_in_start_and_the_source_in_its_settings()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var session = await SenderSession.ConnectAsync(receiver.Uri, Sender, CancellationToken.None);
        var first = new FakeSource();
        await session.StartAsync(first, new EncoderSettings(1920, 1080, 60, 8000, LowLatency: true), StreamModes.Mirror, CancellationToken.None);
        Assert.IsType<HelloMessage>(await receiver.NextControlAsync());
        var start = Assert.IsType<StartMessage>(await receiver.NextControlAsync(skipPings: true));
        Assert.True(start.LowLatency);
        Assert.True(first.Settings?.LowLatency);

        // Back to normal: the field is left out, as for an older sender.
        await session.SwitchSourceAsync(new FakeSource(), new EncoderSettings(1920, 1080, 60, 8000), StreamModes.Mirror, CancellationToken.None);
        Assert.Null(Assert.IsType<StartMessage>(await receiver.NextControlAsync(skipPings: true)).LowLatency);
    }

    [Fact]
    public async Task Touch_configure_and_a_new_source_without_reconnecting()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var session = await SenderSession.ConnectAsync(receiver.Uri, Sender, CancellationToken.None);
        var touches = new System.Collections.Concurrent.ConcurrentQueue<TouchMessage>();
        var requests = new System.Collections.Concurrent.ConcurrentQueue<ConfigureMessage>();
        session.TouchReceived += touches.Enqueue;
        session.ConfigureRequested += requests.Enqueue;

        var first = new FakeSource();
        await session.StartAsync(first, new EncoderSettings(1920, 1080, 60, 8000), StreamModes.Mirror, CancellationToken.None);
        Assert.IsType<HelloMessage>(await receiver.NextControlAsync());
        Assert.IsType<StartMessage>(await receiver.NextControlAsync(skipPings: true));
        session.SendSettings(new SettingsMessage(StreamModes.Mirror, null, 0, 60, 8000, new SettingsChoices([StreamModes.Mirror], [], [0], [60], [8000])));
        Assert.IsType<SettingsMessage>(await receiver.NextControlAsync(skipPings: true));

        await receiver.SendAsync(new TouchMessage([new TouchPointer(3, 0.5, 0.5, TouchStates.Down)]));
        await receiver.SendAsync(new ConfigureMessage(Mode: StreamModes.Extend));
        await WaitUntil(() => !touches.IsEmpty && !requests.IsEmpty);
        Assert.Equal(3, touches.Single().Pointers.Single().Id);
        Assert.Equal(StreamModes.Extend, requests.Single().Mode);

        var second = new FakeSource();
        await session.SwitchSourceAsync(second, new EncoderSettings(1920, 1200, 60, 8000), StreamModes.Extend, CancellationToken.None);
        var start = Assert.IsType<StartMessage>(await receiver.NextControlAsync(skipPings: true));
        Assert.Equal((1920, 1200, StreamModes.Extend), (start.Width, start.Height, start.Mode));

        // The old source is no longer heard; the new one's deltas wait for its first IDR.
        first.Emit(Idr(10));
        second.Emit(Delta(11));
        second.Emit(Idr(12));
        Assert.True(VideoPacket.TryDecode(await receiver.NextVideoAsync(), out _, out var pts, out _));
        Assert.Equal(12, pts);
    }

    [Fact]
    public async Task Text_input_goes_only_to_receivers_that_announce_it()
    {
        var settings = new SettingsMessage(StreamModes.Extend, null, 0, 60, 8000, new SettingsChoices([StreamModes.Extend], [], [0], [60], [8000]));
        foreach (var announces in new[] { false, true })
        {
            await using var receiver = await FakeReceiver.StartAsync(features: announces ? [Features.TextInput] : null);
            await using var session = await SenderSession.ConnectAsync(receiver.Uri, Sender, CancellationToken.None);
            await session.StartAsync(new FakeSource(), new EncoderSettings(1920, 1200, 60, 8000), StreamModes.Extend, CancellationToken.None);
            Assert.IsType<HelloMessage>(await receiver.NextControlAsync());
            Assert.IsType<StartMessage>(await receiver.NextControlAsync(skipPings: true));
            session.SendTextInput(true);
            session.SendSettings(settings);
            var next = await receiver.NextControlAsync(skipPings: true);
            if (announces)
                Assert.True(Assert.IsType<TextInputMessage>(next).Active);
            else
                Assert.IsType<SettingsMessage>(next);
        }
    }

    [Fact]
    public async Task Receiver_with_another_protocol_is_refused()
    {
        await using var receiver = await FakeReceiver.StartAsync(protocol: 99);
        var error = await Assert.ThrowsAsync<IOException>(() => SenderSession.ConnectAsync(receiver.Uri, Sender, CancellationToken.None));
        Assert.Contains("protocollo 99", error.Message);
    }

    [Fact]
    public async Task Bye_from_the_receiver_closes_the_session()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var session = await SenderSession.ConnectAsync(receiver.Uri, Sender, CancellationToken.None);
        var closed = new TaskCompletionSource<string>();
        session.Closed += why => closed.TrySetResult(why);
        await session.StartAsync(new FakeSource(), new EncoderSettings(1280, 720, 30, 4000), StreamModes.Mirror, CancellationToken.None);
        await receiver.SendAsync(new ByeMessage(ByeReasons.Replaced));
        Assert.Contains("altro dispositivo", await closed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task A_bye_for_going_away_lets_the_sender_reconnect_and_a_user_bye_does_not()
    {
        foreach (var (reason, retry) in new[] { (ByeReasons.Away, true), (ByeReasons.User, false), (ByeReasons.Replaced, false) })
        {
            await using var receiver = await FakeReceiver.StartAsync();
            await using var session = await SenderSession.ConnectAsync(receiver.Uri, Sender, CancellationToken.None);
            var closed = new TaskCompletionSource<string>();
            session.Closed += why => closed.TrySetResult(why);
            await session.StartAsync(new FakeSource(), new EncoderSettings(1280, 720, 30, 4000), StreamModes.Mirror, CancellationToken.None);
            await receiver.SendAsync(new ByeMessage(reason));
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(retry, session.CanReconnect);
        }
    }

    [Fact]
    public async Task A_receiver_that_stops_answering_pings_counts_as_lost()
    {
        var limit = SenderSession.SilenceLimit;
        SenderSession.SilenceLimit = TimeSpan.FromSeconds(2);
        try
        {
            await using var receiver = await FakeReceiver.StartAsync();
            receiver.AnswersPings = false;
            await using var session = await SenderSession.ConnectAsync(receiver.Uri, Sender, CancellationToken.None);
            var closed = new TaskCompletionSource<string>();
            session.Closed += why => closed.TrySetResult(why);
            await session.StartAsync(new FakeSource(), new EncoderSettings(1280, 720, 30, 4000), StreamModes.Mirror, CancellationToken.None);
            Assert.Equal("Il ricevitore non risponde più.", await closed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(session.CanReconnect);
        }
        finally
        {
            SenderSession.SilenceLimit = limit;
        }
    }

    [Fact]
    public async Task Pairing_with_a_known_token_needs_no_pin()
    {
        await using var receiver = await FakeReceiver.StartAsync(pin: "123456", knownToken: "saved");
        var pairing = new FakePairing { Tokens = { ["tab"] = "saved" } };
        await using var session = await SenderSession.ConnectAsync(receiver.Uri, Sender, pairing, CancellationToken.None);
        Assert.IsType<HelloMessage>(await receiver.NextControlAsync());
        Assert.Equal("saved", Assert.IsType<PairMessage>(await receiver.NextControlAsync()).Token);
        Assert.Empty(pairing.Asked);
        Assert.Equal("saved", pairing.Tokens["tab"]);
    }

    [Fact]
    public async Task Pairing_asks_the_pin_again_when_wrong_and_keeps_the_new_token()
    {
        await using var receiver = await FakeReceiver.StartAsync(pin: "123456");
        // An old token the receiver forgot: dropped, then a wrong PIN, then the right one.
        var pairing = new FakePairing { Tokens = { ["tab"] = "forgotten" }, Pins = new(["111111", " 123456 "]) };
        await using var session = await SenderSession.ConnectAsync(receiver.Uri, Sender, pairing, CancellationToken.None);
        Assert.Equal([("Tab A", false), ("Tab A", true)], pairing.Asked);
        Assert.Equal("new-token", pairing.Tokens["tab"]);
        Assert.IsType<HelloMessage>(await receiver.NextControlAsync());
        Assert.Equal("forgotten", Assert.IsType<PairMessage>(await receiver.NextControlAsync()).Token);
        Assert.Equal("111111", Assert.IsType<PairMessage>(await receiver.NextControlAsync()).Pin);
        Assert.Equal("123456", Assert.IsType<PairMessage>(await receiver.NextControlAsync()).Pin);
    }

    [Fact]
    public async Task Giving_up_on_the_pin_cancels_and_says_goodbye()
    {
        await using var receiver = await FakeReceiver.StartAsync(pin: "123456");
        var pairing = new FakePairing();
        await Assert.ThrowsAsync<PairingCancelledException>(() => SenderSession.ConnectAsync(receiver.Uri, Sender, pairing, CancellationToken.None));
        Assert.IsType<HelloMessage>(await receiver.NextControlAsync());
        Assert.IsType<PairMessage>(await receiver.NextControlAsync());
        Assert.Equal(ByeReasons.User, Assert.IsType<ByeMessage>(await receiver.NextControlAsync()).Reason);
    }

    [Fact]
    public async Task Without_a_pairing_handler_a_receiver_that_wants_one_is_refused()
    {
        await using var receiver = await FakeReceiver.StartAsync(pin: "123456");
        var error = await Assert.ThrowsAsync<IOException>(() => SenderSession.ConnectAsync(receiver.Uri, Sender, CancellationToken.None));
        Assert.Contains("PIN", error.Message);
    }

    [Fact]
    public async Task Keys_reach_the_sender_and_the_encoder_starts_at_the_chosen_rate()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var session = await SenderSession.ConnectAsync(receiver.Uri, Sender, CancellationToken.None);
        session.AdaptBitrate = true;
        var keys = new System.Collections.Concurrent.ConcurrentQueue<KeyMessage>();
        session.KeyReceived += keys.Enqueue;
        var source = new FakeSource();
        await session.StartAsync(source, new EncoderSettings(1280, 720, 30, 9000), StreamModes.Mirror, CancellationToken.None);
        Assert.Equal(9000, source.StartKbps);
        await receiver.SendAsync(new KeyMessage(Key: "v", Modifiers: [KeyModifiers.Ctrl]));
        await WaitUntil(() => !keys.IsEmpty);
        Assert.Equal("v", keys.Single().Key);
    }

    [Fact]
    public async Task Long_messages_pieces_and_microphone_packets_are_read_whole()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var session = await SenderSession.ConnectAsync(receiver.Uri, Sender, CancellationToken.None);
        var received = new System.Collections.Concurrent.ConcurrentQueue<object>();
        session.KeyReceived += key => received.Enqueue(key.Text ?? "");
        session.MicPacketReceived += packet => received.Enqueue(packet.ToArray()); // valid only during the call
        await session.StartAsync(new FakeSource(), new EncoderSettings(1280, 720, 30, 9000), StreamModes.Mirror, CancellationToken.None);

        byte[] Mic(int length, byte fill) => [VideoPacket.KindMic, .. new byte[VideoPacket.HeaderSize - 1], .. Enumerable.Repeat(fill, length)];
        byte[] Key(string text) => Encoding.UTF8.GetBytes(new KeyMessage(Text: text).ToJson());
        var longText = new string('è', 40_000); // longer than the read buffer
        await receiver.SendRawAsync(Key(longText), WebSocketMessageType.Text);
        await receiver.SendRawAsync(Mic(3, 7), WebSocketMessageType.Binary);
        await receiver.SendRawAsync(Mic(30_000, 8), WebSocketMessageType.Binary, pieces: 3);
        await receiver.SendRawAsync(Key("ciao"), WebSocketMessageType.Text, pieces: 4);
        await receiver.SendRawAsync(Key("fine"), WebSocketMessageType.Text);

        await WaitUntil(() => received.Count == 5);
        var all = received.ToArray();
        Assert.Equal(longText, all[0]);
        Assert.Equal(new byte[] { 7, 7, 7 }, all[1]);
        Assert.Equal(Enumerable.Repeat((byte)8, 30_000).ToArray(), all[2]);
        Assert.Equal("ciao", all[3]);
        Assert.Equal("fine", all[4]);
    }

    [Fact]
    public async Task Capture_sound_and_pointer_threads_still_running_while_the_session_goes_away_do_no_harm()
    {
        await using var receiver = await FakeReceiver.StartAsync(features: [Features.Cursor, Features.TextInput]);
        var session = await SenderSession.ConnectAsync(receiver.Uri, Sender, CancellationToken.None);
        var source = new FakeSource();
        await session.StartAsync(source, new EncoderSettings(1280, 720, 60, 8000), StreamModes.Mirror, CancellationToken.None);
        using var stop = new CancellationTokenSource();
        Task Hammer(Action action) => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
                action();
        });
        var x = 0;
        Task[] threads =
        [
            Hammer(() => session.SendAudio(new byte[20], 0)),
            Hammer(() => session.SendCursor(new CursorMessage(1, Interlocked.Increment(ref x) % 100 / 100.0, 0.5, true), null)),
            Hammer(() => session.SendTextInput(true)),
            Hammer(() => source.Emit(Idr(MediaClock.NowMicros))),
        ];
        await Task.Delay(100);
        await session.DisposeAsync();
        await Task.Delay(50);
        stop.Cancel();
        await Task.WhenAll(threads); // throws what any of them threw
    }

    [Fact]
    public async Task Latency_the_receiver_pings_for_and_reports_reaches_the_stats()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var session = await SenderSession.ConnectAsync(receiver.Uri, Sender, CancellationToken.None);
        var stats = new System.Collections.Concurrent.ConcurrentQueue<SenderStats>();
        session.StatsUpdated += stats.Enqueue;
        var source = new FakeSource();
        await session.StartAsync(source, new EncoderSettings(1280, 720, 60, 8000), StreamModes.Mirror, CancellationToken.None);
        Assert.IsType<HelloMessage>(await receiver.NextControlAsync());

        // The pong carries the clock of the frames' instants, for the receiver to line its own clock up with.
        var before = MediaClock.NowMicros;
        await receiver.SendAsync(new PingMessage(77));
        PongMessage? pong = null;
        while (pong is null)
            pong = await receiver.NextControlAsync().WaitAsync(TimeSpan.FromSeconds(5)) as PongMessage;
        Assert.Equal(77, pong.T);
        Assert.InRange(pong.Now ?? 0, before, MediaClock.NowMicros);

        // A frame captured 5 ms ago: the PC's share is at least that.
        source.Emit(Idr(MediaClock.NowMicros - 5000));
        await receiver.SendAsync(new StatsMessage(60, 4, 0, LatencyMs: 30, ReceiverMs: 9));
        await WaitUntil(() => stats.Any(s => s.LatencyMs is not null && s.SenderMs is not null), seconds: 4);
        var last = stats.Last(s => s.LatencyMs is not null && s.SenderMs is not null);
        Assert.Equal(30, last.LatencyMs);
        Assert.InRange(last.SenderMs!.Value, 5, 1000);
        Assert.Equal(30 - last.SenderMs.Value - 9, last.NetworkMs!.Value, 3);
        Assert.StartsWith("latenza 30 ms (PC ", last.DescribeLatency());
    }

    [Fact]
    public async Task A_frame_in_another_codec_gets_a_new_start_before_it()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var session = await SenderSession.ConnectAsync(receiver.Uri, Sender, CancellationToken.None);
        var source = new FakeSource();
        await session.StartAsync(source, new EncoderSettings(1920, 1080, 60, 8000, Codec: VideoCodecs.Hevc), StreamModes.Mirror, CancellationToken.None);
        Assert.IsType<HelloMessage>(await receiver.NextControlAsync());
        Assert.Equal(VideoCodecs.Hevc, Assert.IsType<StartMessage>(await receiver.NextControlAsync(skipPings: true)).Codec);

        // HEVC frames as announced: no new start.
        source.Emit(HevcIdr(1));
        Assert.True(VideoPacket.TryDecode(await receiver.NextVideoAsync(), out var flags, out _, out _));
        Assert.Equal(VideoPacketFlags.Keyframe | VideoPacketFlags.ParameterSets, flags);

        // The encoder fell back to H.264: a start saying so comes before its first frame.
        source.Emit(Idr(2));
        var (_, data) = await receiver.NextNonPingAsync();
        var start = Assert.IsType<StartMessage>(ControlMessage.Parse(Encoding.UTF8.GetString(data)));
        Assert.Equal((VideoCodecs.H264, 1920, 1080), (start.Codec, start.Width, start.Height));
        Assert.True(VideoPacket.TryDecode(await receiver.NextVideoAsync(), out _, out var pts, out _));
        Assert.Equal(2, pts);
        Assert.Equal(VideoCodecs.H264, session.Codec);
    }

    [Fact]
    public async Task The_cursor_shape_goes_once_and_before_the_position_naming_it()
    {
        await using var receiver = await FakeReceiver.StartAsync(features: [Features.Cursor]);
        await using var session = await SenderSession.ConnectAsync(receiver.Uri, Sender, CancellationToken.None);
        await session.StartAsync(new FakeSource(), new EncoderSettings(1920, 1080, 60, 8000), StreamModes.Mirror, CancellationToken.None, cursorScale: 0.75);
        Assert.IsType<HelloMessage>(await receiver.NextControlAsync());
        var start = Assert.IsType<StartMessage>(await receiver.NextControlAsync(skipPings: true));
        Assert.Equal((true, 0.75), (start.Cursor, start.CursorScale));

        var shape = new CursorShape(7, 2, 1, 0, 0, 1, 0, [1, 2, 3, 255, 255, 255, 255, 0]);
        session.SendCursor(new CursorMessage(7, 0.5, 0.25, true), shape);
        var (type, data) = await receiver.NextNonPingAsync();
        Assert.Equal(WebSocketMessageType.Binary, type);
        var received = CursorShape.Decode(data)!;
        Assert.Equal((7, 2, 1), (received.Id, received.Width, received.Height));
        Assert.Equal(shape.Rgba, received.Rgba);
        (type, data) = await receiver.NextNonPingAsync();
        Assert.Equal(new CursorMessage(7, 0.5, 0.25, true), ControlMessage.Parse(Encoding.UTF8.GetString(data)));

        // Known now: the next positions with the same shape go alone.
        Assert.True(session.HasCursorShape(7));
        session.SendCursor(new CursorMessage(7, 0.6, 0.25, true), shape);
        (type, data) = await receiver.NextNonPingAsync();
        Assert.Equal(WebSocketMessageType.Text, type);
        Assert.Equal(0.6, Assert.IsType<CursorMessage>(ControlMessage.Parse(Encoding.UTF8.GetString(data))).X);
    }

    [Fact]
    public async Task No_cursor_for_a_receiver_that_does_not_draw_it()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var session = await SenderSession.ConnectAsync(receiver.Uri, Sender, CancellationToken.None);
        await session.StartAsync(new FakeSource(), new EncoderSettings(1920, 1080, 60, 8000), StreamModes.Mirror, CancellationToken.None, cursorScale: 1);
        Assert.IsType<HelloMessage>(await receiver.NextControlAsync());
        var start = Assert.IsType<StartMessage>(await receiver.NextControlAsync(skipPings: true));
        Assert.Null(start.Cursor);
        session.SendCursor(new CursorMessage(1, 0.5, 0.5, true), new CursorShape(1, 1, 1, 0, 0, 1, 0, [0, 0, 0, 255]));
        Assert.False(session.HasCursorShape(1));
    }

    private sealed class FakePairing : IPairingHandler
    {
        public Dictionary<string, string> Tokens { get; } = [];
        public Queue<string> Pins { get; init; } = new();
        public List<(string Name, bool Wrong)> Asked { get; } = [];
        public string? TokenFor(string receiverId) => Tokens.GetValueOrDefault(receiverId);
        public void Remember(string receiverId, string token) => Tokens[receiverId] = token;
        public void Forget(string receiverId) => Tokens.Remove(receiverId);

        public Task<string?> AskPinAsync(string receiverName, bool wrong, CancellationToken token)
        {
            Asked.Add((receiverName, wrong));
            return Task.FromResult(Pins.Count > 0 ? Pins.Dequeue() : null);
        }
    }

    private static EncodedFrame Idr(long pts) => new(new byte[] { 0, 0, 0, 1, 0x67, 1, 0, 0, 0, 1, 0x68, 2, 0, 0, 0, 1, 0x65, 3 }, pts, true);

    // VPS, SPS, PPS and an IDR_W_RADL slice, with HEVC's two-byte NAL headers.
    private static EncodedFrame HevcIdr(long pts) => new(new byte[] { 0, 0, 0, 1, 0x40, 1, 7, 0, 0, 0, 1, 0x42, 1, 8, 0, 0, 0, 1, 0x44, 1, 9, 0, 0, 0, 1, 0x26, 1, 3 },
        pts, true, VideoCodecs.Hevc);

    private static EncodedFrame Delta(long pts) => new(new byte[] { 0, 0, 0, 1, 0x41, 9 }, pts, false);

    private static async Task WaitUntil(Func<bool> condition, int seconds = 2)
    {
        for (var i = 0; i < seconds * 50 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition());
    }

    private sealed class FakeSource : IEncodedVideoSource
    {
        public int KeyframeRequests;
        public (int Width, int Height) SourceSize => (2560, 1440);
        public string EncoderName => "fake";
        public event Action<EncodedFrame>? FrameEncoded;
        public event Action<Exception>? Failed;
        public EncoderSettings? Settings;
        public Task StartAsync(EncoderSettings settings, CancellationToken token)
        {
            Settings = settings;
            StartKbps = settings.BitrateKbps;
            return Task.CompletedTask;
        }
        public void RequestKeyframe() => Interlocked.Increment(ref KeyframeRequests);
        public int StartKbps, BitrateKbps;
        public void SetBitrate(int kbps) => BitrateKbps = kbps;
        public void Emit(EncodedFrame frame) => FrameEncoded?.Invoke(frame);
        public ValueTask DisposeAsync()
        {
            _ = Failed;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A receiver on localhost that records what it gets.</summary>
    private sealed class FakeReceiver : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly TaskCompletionSource<WebSocket> _socket = new();
        private readonly System.Threading.Channels.Channel<(WebSocketMessageType Type, byte[] Data)> _messages =
            System.Threading.Channels.Channel.CreateUnbounded<(WebSocketMessageType, byte[])>();

        private FakeReceiver(HttpListener listener, int port)
        {
            _listener = listener;
            Uri = new Uri($"ws://localhost:{port}/");
        }

        public Uri Uri { get; }

        /// <summary>With <paramref name="pin"/> it wants pairing: <paramref name="knownToken"/> opens at once, the PIN gives "new-token".</summary>
        public static Task<FakeReceiver> StartAsync(int protocol = AltroveProtocol.Version, string? pin = null, string? knownToken = null,
            IReadOnlyList<string>? features = null)
        {
            var port = FreePort();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://localhost:{port}/");
            listener.Start();
            var receiver = new FakeReceiver(listener, port);
            _ = Task.Run(() => receiver.AcceptAsync(protocol, pin, knownToken, features));
            return Task.FromResult(receiver);
        }

        public bool AnswersPings { get; set; } = true;

        private async Task AcceptAsync(int protocol, string? pin, string? knownToken, IReadOnlyList<string>? features)
        {
            var context = await _listener.GetContextAsync();
            var ws = (await context.AcceptWebSocketAsync(null)).WebSocket;
            _socket.SetResult(ws);
            var hello = new HelloMessage(protocol, Roles.Receiver, "tab", "Tab A", "0.1.0", new DisplayInfo(1920, 1200, 60), ["h264"], 1920, 1080,
                pin is null ? features : [Features.Pairing, .. features ?? []]);
            await ws.SendAsync(Encoding.UTF8.GetBytes(hello.ToJson()), WebSocketMessageType.Text, true, CancellationToken.None);
            async Task Reply(ControlMessage message) =>
                await ws.SendAsync(Encoding.UTF8.GetBytes(message.ToJson()), WebSocketMessageType.Text, true, CancellationToken.None);
            var buffer = new byte[64 * 1024];
            try
            {
                while (true)
                {
                    using var message = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await ws.ReceiveAsync(buffer, CancellationToken.None);
                        message.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);
                    if (result.MessageType == WebSocketMessageType.Close)
                        break;
                    if (result.MessageType == WebSocketMessageType.Text)
                    {
                        switch (ControlMessage.Parse(Encoding.UTF8.GetString(message.ToArray())))
                        {
                            case PairMessage pair when pin is not null:
                                if (pair.Token is not null && pair.Token == knownToken)
                                    await Reply(new PairedMessage(knownToken));
                                else if (pair.Pin == pin)
                                    await Reply(new PairedMessage("new-token"));
                                else
                                    await Reply(new PinRequiredMessage(Wrong: pair.Pin is not null));
                                break;
                            case PingMessage ping when AnswersPings:
                                await Reply(new PongMessage(ping.T));
                                break;
                        }
                    }
                    await _messages.Writer.WriteAsync((result.MessageType, message.ToArray()));
                }
            }
            catch (Exception ex) when (ex is WebSocketException or HttpListenerException or ObjectDisposedException)
            {
            }
        }

        public async Task SendAsync(ControlMessage message)
        {
            var ws = await _socket.Task;
            await ws.SendAsync(Encoding.UTF8.GetBytes(message.ToJson()), WebSocketMessageType.Text, true, CancellationToken.None);
        }

        /// <summary>One message as it is, cut in <paramref name="pieces"/> WebSocket frames.</summary>
        public async Task SendRawAsync(byte[] data, WebSocketMessageType type, int pieces = 1)
        {
            var ws = await _socket.Task;
            for (var i = 0; i < pieces; i++)
            {
                var from = data.Length * i / pieces;
                var to = data.Length * (i + 1) / pieces;
                await ws.SendAsync(data.AsMemory(from, to - from), type, i == pieces - 1, CancellationToken.None);
            }
        }

        public async Task<ControlMessage?> NextControlAsync(bool skipPings = false)
        {
            while (true)
            {
                var (type, data) = await NextAsync(m => m.Type == WebSocketMessageType.Text);
                var message = ControlMessage.Parse(Encoding.UTF8.GetString(data));
                if (skipPings && message is PingMessage or PongMessage)
                    continue;
                _ = type;
                return message;
            }
        }

        /// <summary>The next message of any kind (shapes and positions in their order), leaving out pings and pongs.</summary>
        public async Task<(WebSocketMessageType Type, byte[] Data)> NextNonPingAsync() =>
            await NextAsync(m => m.Type != WebSocketMessageType.Text
                || ControlMessage.Parse(Encoding.UTF8.GetString(m.Data)) is not (PingMessage or PongMessage));

        public async Task<byte[]> NextVideoAsync() => (await NextAsync(m => m.Type == WebSocketMessageType.Binary)).Data;

        private readonly List<(WebSocketMessageType Type, byte[] Data)> _skipped = [];

        private async Task<(WebSocketMessageType Type, byte[] Data)> NextAsync(Func<(WebSocketMessageType Type, byte[] Data), bool> match)
        {
            var earlier = _skipped.FindIndex(m => match(m));
            if (earlier >= 0)
            {
                var found = _skipped[earlier];
                _skipped.RemoveAt(earlier);
                return found;
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                var message = await _messages.Reader.ReadAsync(timeout.Token);
                if (match(message))
                    return message;
                _skipped.Add(message);
            }
        }

        private static int FreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        public ValueTask DisposeAsync()
        {
            _listener.Close();
            return ValueTask.CompletedTask;
        }
    }
}
