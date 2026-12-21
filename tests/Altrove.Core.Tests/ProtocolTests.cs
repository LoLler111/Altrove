using System.Text.Json;
using Altrove.Core.Discovery;
using Altrove.Core.Protocol;
using Altrove.Core.Video;

namespace Altrove.Core.Tests;

public class ProtocolTests
{
    [Fact]
    public void Hello_round_trips_with_type_first()
    {
        var hello = new HelloMessage(1, Roles.Receiver, "abc", "Tab A", "0.1.0", new DisplayInfo(1920, 1200, 60), ["h264"], 1920, 1080);
        var json = hello.ToJson();
        Assert.StartsWith("{\"type\":\"hello\"", json);
        Assert.Contains("\"maxWidth\":1920", json);
        var parsed = Assert.IsType<HelloMessage>(ControlMessage.Parse(json));
        Assert.Equal(hello.Name, parsed.Name);
        Assert.Equal(hello.Display, parsed.Display);
        Assert.Equal(["h264"], parsed.Codecs!);
    }

    [Fact]
    public void Parse_accepts_type_anywhere_and_ignores_unknown_fields()
    {
        var parsed = ControlMessage.Parse("{\"fps\":59.5,\"future\":{\"x\":1},\"type\":\"stats\",\"dropped\":2}");
        var stats = Assert.IsType<StatsMessage>(parsed);
        Assert.Equal(59.5, stats.Fps);
        Assert.Equal(2, stats.Dropped);
    }

    [Fact]
    public void Parse_returns_null_for_unknown_types_and_throws_for_garbage()
    {
        Assert.Null(ControlMessage.Parse("{\"type\":\"future\",\"x\":1}"));
        Assert.ThrowsAny<JsonException>(() => ControlMessage.Parse("[1,2]"));
        Assert.ThrowsAny<JsonException>(() => ControlMessage.Parse("{\"no\":\"type\"}"));
    }

    [Fact]
    public void Messages_without_fields_serialize_to_just_the_type()
    {
        Assert.Equal("{\"type\":\"keyframe\"}", new KeyframeMessage().ToJson());
        Assert.Equal("{\"type\":\"stop\"}", new StopMessage().ToJson());
        Assert.Equal("{\"type\":\"start\",\"codec\":\"h264\",\"width\":1280,\"height\":720,\"fps\":60,\"mode\":\"mirror\"}",
            new StartMessage("h264", 1280, 720, 60, StreamModes.Mirror).ToJson());
    }

    [Fact]
    public void Video_packet_header_is_big_endian()
    {
        var packet = VideoPacket.Encode([0, 0, 0, 1, 0x65], 0x0102030405060708, VideoPacketFlags.Keyframe | VideoPacketFlags.ParameterSets);
        Assert.Equal(new byte[] { 1, 3, 1, 2, 3, 4, 5, 6, 7, 8, 0, 0, 0, 1, 0x65 }, packet);
        Assert.True(VideoPacket.TryDecode(packet, out var flags, out var pts, out var unit));
        Assert.Equal(VideoPacketFlags.Keyframe | VideoPacketFlags.ParameterSets, flags);
        Assert.Equal(0x0102030405060708, pts);
        Assert.Equal(5, unit.Length);
        Assert.False(VideoPacket.TryDecode(new byte[5], out _, out _, out _));
    }

    [Fact]
    public void Video_packet_header_goes_in_place_when_there_is_room()
    {
        var unit = VideoPacket.WithHeadroom([0, 0, 0, 1, 0x65]);
        var packet = VideoPacket.Encode(unit, 0x0102030405060708, VideoPacketFlags.Keyframe);
        Assert.Equal(new byte[] { 1, 1, 1, 2, 3, 4, 5, 6, 7, 8, 0, 0, 0, 1, 0x65 }, packet);
        Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(unit, out var segment));
        Assert.Same(segment.Array, packet); // no copy
        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x65 }, unit.ToArray()); // the frame itself is untouched

        // A frame without the room (or a slice of a bigger array) is copied as before.
        byte[] bare = [9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 0, 0, 0, 1, 0x65, 7];
        var copied = VideoPacket.Encode(bare.AsMemory(10, 5), 3, VideoPacketFlags.None);
        Assert.NotSame(bare, copied);
        Assert.Equal(new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0, 1, 0x65 }, copied);

        // The parameter-set cache keeps the room when it puts SPS/PPS in front of an IDR.
        var cache = new ParameterSetCache();
        cache.Complete(new byte[] { 0, 0, 0, 1, 0x67, 1, 0, 0, 0, 1, 0x68, 2, 0, 0, 0, 1, 0x65, 4 });
        var completed = cache.Complete(VideoPacket.WithHeadroom([0, 0, 0, 1, 0x65, 5]));
        var completedPacket = VideoPacket.Encode(completed, 0, VideoPacketFlags.Keyframe);
        Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(completed, out var completedSegment));
        Assert.Same(completedSegment.Array, completedPacket);
        Assert.Equal(completed.ToArray(), completedPacket[VideoPacket.HeaderSize..]);
    }

    [Fact]
    public void H264_finds_nal_units_with_both_start_code_lengths()
    {
        byte[] data = [0, 0, 0, 1, 0x67, 0xAA, 0, 0, 1, 0x68, 0xBB, 0, 0, 0, 1, 0x65, 0x88, 0x80];
        var nals = H264.NalUnits(data).Select(n => n.ToArray()).ToList();
        Assert.Equal(3, nals.Count);
        Assert.Equal(new byte[] { 0x67, 0xAA }, nals[0]);
        Assert.Equal(new byte[] { 0x68, 0xBB }, nals[1]);
        Assert.Equal(new byte[] { 0x65, 0x88, 0x80 }, nals[2]);
        Assert.Equal((true, true), H264.Describe(data));
        Assert.Equal((false, false), H264.Describe(new byte[] { 0, 0, 1, 0x41, 1 }));
        Assert.Equal(data.Length + 1, H264.ToAnnexB(H264.NalUnits(data)).Length);
    }

    [Fact]
    public void Frames_are_labelled_by_what_comes_before_their_picture_data()
    {
        // Access unit delimiter and SEI in front, several slices, sizes around the 16 and 32 bytes read at a time.
        for (var padding = 0; padding < 70; padding++)
        {
            byte[] sei = [0, 0, 1, 0x06, .. Enumerable.Repeat((byte)0x55, padding)];
            byte[] idr = [0, 0, 0, 1, 0x09, 0x10, .. sei, 0, 0, 0, 1, 0x67, 1, 0, 0, 1, 0x68, 2, .. sei, 0, 0, 1, 0x65, 3, 0, 0, 1, 0x65, 4];
            Assert.Equal((true, true), H264.Describe(idr));
            byte[] delta = [0, 0, 0, 1, 0x09, 0x10, .. sei, 0, 0, 1, 0x41, 3, 0, 0, 1, 0x41, 4];
            Assert.Equal((false, false), H264.Describe(delta));
            Assert.Equal(6, H264.NalUnits(idr).Count(n => n.Length > 0) - 1);

            var cache = new ParameterSetCache();
            Assert.Equal(idr, cache.Complete(idr).ToArray());
            Assert.Equal(delta, cache.Complete(delta).ToArray());
            byte[] bare = [.. sei, 0, 0, 1, 0x65, 5];
            Assert.Equal((byte[])[0, 0, 0, 1, 0x67, 1, 0, 0, 0, 1, 0x68, 2, .. bare], cache.Complete(bare).ToArray());
        }
        Assert.Equal((false, false), H264.Describe(Array.Empty<byte>()));
        Assert.Equal((false, false), H264.Describe(new byte[] { 0, 0, 1 }));
    }

    [Fact]
    public void Filler_bytes_count_only_filler_nal_units()
    {
        byte[] data = [0, 0, 0, 1, 0x41, 1, 2, 0, 0, 0, 1, 0x0C, 0xFF, 0xFF, 0xFF, 0x80];
        Assert.Equal(9, H264.FillerBytes(data));
        Assert.Equal(0, H264.FillerBytes(new byte[] { 0, 0, 0, 1, 0x65, 1 }));
    }

    [Fact]
    public void Idr_without_parameter_sets_gets_the_last_ones()
    {
        var cache = new ParameterSetCache();
        byte[] first = [0, 0, 0, 1, 0x67, 1, 0, 0, 0, 1, 0x68, 2, 0, 0, 0, 1, 0x65, 3];
        Assert.Equal(first, cache.Complete(first).ToArray());
        byte[] delta = [0, 0, 0, 1, 0x41, 4];
        Assert.Equal(delta, cache.Complete(delta).ToArray());
        byte[] bareIdr = [0, 0, 0, 1, 0x65, 5];
        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x67, 1, 0, 0, 0, 1, 0x68, 2, 0, 0, 0, 1, 0x65, 5 }, cache.Complete(bareIdr).ToArray());
        Assert.Equal(bareIdr, new ParameterSetCache().Complete(bareIdr).ToArray()); // nothing cached yet
    }

    [Fact]
    public void Codec_cursor_and_position_fields_round_trip_and_stay_out_when_unset()
    {
        var start = new StartMessage(VideoCodecs.Hevc, 1920, 1200, 60, StreamModes.Extend, Cursor: true, CursorScale: 1);
        Assert.Equal(start, ControlMessage.Parse(start.ToJson()));
        Assert.DoesNotContain("cursor", new StartMessage("h264", 1, 1, 60, StreamModes.Mirror).ToJson());

        var configure = new ConfigureMessage(Codec: VideoCodecs.Hevc, Position: MonitorPositions.Left);
        Assert.Equal("{\"type\":\"configure\",\"codec\":\"hevc\",\"position\":\"left\"}", configure.ToJson());
        Assert.Equal(configure, ControlMessage.Parse(configure.ToJson()));

        var choices = new SettingsChoices([StreamModes.Extend], [], [0], [60], [12000], Codecs: [VideoCodecs.H264, VideoCodecs.Hevc],
            Positions: MonitorPositions.All);
        var settings = Assert.IsType<SettingsMessage>(ControlMessage.Parse(
            new SettingsMessage(StreamModes.Extend, null, 1200, 60, 12000, choices, Codec: VideoCodecs.Hevc, Position: MonitorPositions.Above).ToJson()));
        Assert.Equal((VideoCodecs.Hevc, MonitorPositions.Above), (settings.Codec, settings.Position));
        Assert.Equal(["right", "left", "above", "below"], settings.Choices.Positions!);

        var cursor = new CursorMessage(3, 0.25, 0.5, true);
        Assert.Equal("{\"type\":\"cursor\",\"shape\":3,\"x\":0.25,\"y\":0.5,\"visible\":true}", cursor.ToJson());
        Assert.Equal(cursor, ControlMessage.Parse(cursor.ToJson()));
    }

    [Fact]
    public void Orientation_fields_round_trip_and_stay_out_when_unset()
    {
        var configure = new ConfigureMessage(Orientation: MonitorOrientations.Portrait);
        Assert.Equal("{\"type\":\"configure\",\"orientation\":\"portrait\"}", configure.ToJson());
        Assert.Equal(configure, ControlMessage.Parse(configure.ToJson()));
        Assert.DoesNotContain("orientation", new ConfigureMessage(Position: MonitorPositions.Left).ToJson());

        var choices = new SettingsChoices([StreamModes.Extend], [], [0], [60], [12000], Orientations: MonitorOrientations.All);
        var json = new SettingsMessage(StreamModes.Extend, null, 1080, 60, 12000, choices, Orientation: MonitorOrientations.Portrait).ToJson();
        Assert.Contains("\"orientation\":\"portrait\"", json);
        Assert.Contains("\"orientations\":[\"landscape\",\"portrait\"]", json);
        var settings = Assert.IsType<SettingsMessage>(ControlMessage.Parse(json));
        Assert.Equal(MonitorOrientations.Portrait, settings.Orientation);
        Assert.Equal(["landscape", "portrait"], settings.Choices.Orientations!);
    }

    [Fact]
    public void Hevc_labels_keyframes_and_parameter_sets_by_its_two_byte_headers()
    {
        // VPS (32), SPS (33), PPS (34), IDR_W_RADL (19): the type is bits 1–6 of the first header byte.
        byte[] keyframe = [0, 0, 0, 1, 0x40, 1, 7, 0, 0, 0, 1, 0x42, 1, 8, 0, 0, 0, 1, 0x44, 1, 9, 0, 0, 0, 1, 0x26, 1, 3];
        Assert.Equal((true, true), Hevc.Describe(keyframe));
        Assert.Equal((true, true), VideoBitstream.Describe(VideoCodecs.Hevc, keyframe));
        Assert.Equal((false, false), Hevc.Describe(new byte[] { 0, 0, 0, 1, 0x02, 1, 5 })); // TRAIL_R
        Assert.Equal((true, false), Hevc.Describe(new byte[] { 0, 0, 0, 1, 0x2A, 1, 5 })); // CRA counts as a keyframe
        // As H.264 the same bytes mean something else: the codec decides.
        Assert.NotEqual(VideoBitstream.Describe(VideoCodecs.H264, keyframe), VideoBitstream.Describe(VideoCodecs.Hevc, keyframe));
        Assert.Equal(7, Hevc.FillerBytes(new byte[] { 0, 0, 0, 1, 0x4C, 1, 0xFF, 0, 0, 0, 1, 0x02, 1 }));
    }

    [Fact]
    public void Hevc_keyframe_without_parameter_sets_gets_vps_sps_and_pps()
    {
        var cache = new ParameterSetCache(VideoCodecs.Hevc);
        byte[] first = [0, 0, 0, 1, 0x40, 1, 7, 0, 0, 0, 1, 0x42, 1, 8, 0, 0, 0, 1, 0x44, 1, 9, 0, 0, 0, 1, 0x26, 1, 3];
        Assert.Equal(first, cache.Complete(first).ToArray());
        byte[] delta = [0, 0, 0, 1, 0x02, 1, 4];
        Assert.Equal(delta, cache.Complete(delta).ToArray());
        byte[] bare = [0, 0, 0, 1, 0x28, 1, 5]; // IDR_N_LP
        Assert.Equal(first[..21].Concat(bare).ToArray(), cache.Complete(bare).ToArray());
    }

    [Theory]
    [InlineData(1920, 1080, 1920, 1080, 1920, 1080)]
    [InlineData(2560, 1440, 1920, 1200, 1920, 1080)]
    [InlineData(1920, 1080, 1280, 800, 1280, 720)]
    [InlineData(1280, 720, 1920, 1080, 1280, 720)]   // never scaled up
    [InlineData(3440, 1440, 1920, 1080, 1920, 802)]  // ultrawide, even height
    [InlineData(1920, 1080, 1200, 1920, 1920, 1080)] // portrait limits are turned to match
    [InlineData(1366, 768, 1000, 1000, 1000, 562)]
    public void Stream_fits_inside_the_receiver(int sw, int sh, int mw, int mh, int ew, int eh)
    {
        Assert.Equal((ew, eh), StreamSizing.Fit(sw, sh, mw, mh));
    }

    [Theory]
    [InlineData("192.168.1.20", "192.168.1.20", 47800)]
    [InlineData(" 192.168.1.20:5000 ", "192.168.1.20", 5000)]
    [InlineData("ws://10.0.0.2:47801/", "10.0.0.2", 47801)]
    [InlineData("tablet.local", "tablet.local", 47800)]
    [InlineData("tablet.local:1234", "tablet.local", 1234)]
    [InlineData("[fe80::1]:47800", "fe80::1", 47800)]
    public void Receiver_address_parses(string text, string host, int port)
    {
        Assert.True(ReceiverAddress.TryParse(text, out var h, out var p));
        Assert.Equal(host, h);
        Assert.Equal(port, p);
    }

    [Theory]
    [InlineData("")]
    [InlineData("192.168.1.20:0")]
    [InlineData("192.168.1.20:99999")]
    [InlineData("host:abc")]
    [InlineData("not a host")]
    public void Receiver_address_rejects(string text)
    {
        Assert.False(ReceiverAddress.TryParse(text, out _, out _));
    }

    [Fact]
    public void Receiver_uri_brackets_ipv6()
    {
        Assert.Equal("ws://[fe80::1]:47800/", ReceiverAddress.ToUri("fe80::1", 47800).ToString());
        Assert.Equal("ws://10.0.0.2:47800/", ReceiverAddress.ToUri("10.0.0.2", 47800).ToString());
    }

    // The same JSON as android/app/src/test/.../ProtocolTest.kt.

    [Fact]
    public void Hello_features()
    {
        var hello = Assert.IsType<HelloMessage>(ControlMessage.Parse(
            "{\"type\":\"hello\",\"protocol\":1,\"role\":\"sender\",\"id\":\"pc\",\"name\":\"PC-FISSO\",\"features\":[\"touch\",\"configure\"]}"));
        Assert.True(hello.Supports(Features.Touch));
        Assert.True(hello.Supports(Features.Configure));
        Assert.False(new HelloMessage(1, Roles.Sender, "pc", "PC").Supports(Features.Touch));
    }

    [Fact]
    public void Touch_parses_what_the_receiver_writes()
    {
        var touch = Assert.IsType<TouchMessage>(ControlMessage.Parse(
            "{\"type\":\"touch\",\"pointers\":[{\"id\":0,\"x\":0.25,\"y\":0.5,\"state\":\"down\"},{\"id\":1,\"x\":1.0,\"y\":0.0,\"state\":\"move\"}]}"));
        Assert.Equal(new TouchPointer(0, 0.25, 0.5, TouchStates.Down), touch.Pointers[0]);
        Assert.Equal(new TouchPointer(1, 1, 0, TouchStates.Move), touch.Pointers[1]);
    }

    [Fact]
    public void Configure_carries_only_what_changes()
    {
        var configure = Assert.IsType<ConfigureMessage>(ControlMessage.Parse("{\"type\":\"configure\",\"mode\":\"extend\",\"maxHeight\":720}"));
        Assert.Equal(new ConfigureMessage(Mode: StreamModes.Extend, MaxHeight: 720), configure);
        Assert.Equal("{\"type\":\"configure\",\"fps\":30}", new ConfigureMessage(Fps: 30).ToJson());
    }

    [Fact]
    public void Settings_round_trip()
    {
        var settings = new SettingsMessage(StreamModes.Mirror, "\\\\.\\DISPLAY1", 0, 60, 12000,
            new SettingsChoices([StreamModes.Mirror, StreamModes.Extend], [new ScreenChoice("\\\\.\\DISPLAY1", "Schermo 1")], [0, 1080, 720], [60, 30], [6000, 12000]));
        var json = settings.ToJson();
        Assert.Equal(
            "{\"type\":\"settings\",\"mode\":\"mirror\",\"screen\":\"\\\\\\\\.\\\\DISPLAY1\",\"maxHeight\":0,\"fps\":60,\"bitrateKbps\":12000," +
            "\"choices\":{\"modes\":[\"mirror\",\"extend\"],\"screens\":[{\"id\":\"\\\\\\\\.\\\\DISPLAY1\",\"name\":\"Schermo 1\"}]," +
            "\"maxHeights\":[0,1080,720],\"fps\":[60,30],\"bitratesKbps\":[6000,12000]}}", json);
        var parsed = Assert.IsType<SettingsMessage>(ControlMessage.Parse(json));
        Assert.Equal(settings.Screen, parsed.Screen);
        Assert.Equal(settings.Choices.Screens, parsed.Choices.Screens);
        Assert.Equal(settings.Choices.BitratesKbps, parsed.Choices.BitratesKbps);
    }

    [Fact]
    public void Latency_fields_match_the_android_side()
    {
        Assert.Equal("{\"type\":\"pong\",\"t\":42}", new PongMessage(42).ToJson());
        Assert.Equal(new PongMessage(42, 123456789012), ControlMessage.Parse("{\"type\":\"pong\",\"t\":42,\"now\":123456789012}"));
        var stats = Assert.IsType<StatsMessage>(ControlMessage.Parse(
            "{\"type\":\"stats\",\"fps\":60.0,\"decodeMs\":4.0,\"dropped\":0,\"latencyMs\":28.5,\"receiverMs\":9.0}"));
        Assert.Equal(new StatsMessage(60, 4, 0, 28.5, 9), stats);
        Assert.Null(Assert.IsType<StatsMessage>(ControlMessage.Parse("{\"type\":\"stats\",\"fps\":60}")).LatencyMs);
    }

    [Fact]
    public void Low_latency_rides_on_start_settings_and_configure()
    {
        // Absent when off, so receivers before 0.7 see the same start as ever.
        Assert.DoesNotContain("lowLatency", new StartMessage("h264", 1280, 720, 60, StreamModes.Mirror).ToJson());
        Assert.Equal("{\"type\":\"start\",\"codec\":\"h264\",\"width\":1280,\"height\":720,\"fps\":60,\"mode\":\"mirror\",\"lowLatency\":true}",
            new StartMessage("h264", 1280, 720, 60, StreamModes.Mirror, true).ToJson());
        var start = Assert.IsType<StartMessage>(ControlMessage.Parse(
            "{\"type\":\"start\",\"codec\":\"h264\",\"width\":1280,\"height\":720,\"fps\":60,\"mode\":\"mirror\"}"));
        Assert.Null(start.LowLatency);
        Assert.Equal(new ConfigureMessage(LowLatency: true), ControlMessage.Parse("{\"type\":\"configure\",\"lowLatency\":true}"));
        var settings = new SettingsMessage(StreamModes.Mirror, null, 1080, 60, 12000,
            new SettingsChoices([StreamModes.Mirror], [], [0], [60], [12000]), LowLatency: false);
        Assert.EndsWith("\"lowLatency\":false}", settings.ToJson());
        Assert.False(Assert.IsType<SettingsMessage>(ControlMessage.Parse(settings.ToJson())).LowLatency);
    }

    [Fact]
    public void Mouse_and_resolutions_match_the_android_side()
    {
        var move = Assert.IsType<MouseMessage>(ControlMessage.Parse("{\"type\":\"mouse\",\"action\":\"move\",\"dx\":0.0125,\"dy\":-0.004}"));
        Assert.Equal(new MouseMessage(MouseActions.Move, 0.0125, -0.004), move);
        Assert.Equal(new MouseMessage(MouseActions.Click, Button: MouseButtons.Right),
            ControlMessage.Parse("{\"type\":\"mouse\",\"action\":\"click\",\"button\":\"right\"}"));
        Assert.Equal(150, Assert.IsType<ConfigureMessage>(ControlMessage.Parse("{\"type\":\"configure\",\"scale\":150}")).Scale);
        var json = new SettingsMessage(StreamModes.Extend, null, 1200, 60, 12000,
            new SettingsChoices([StreamModes.Mirror], [], [0], [60], [12000], [new ResolutionChoice(1200, 1920, 1200, true)], [100, 125]), Scale: 125).ToJson();
        Assert.Contains("\"resolutions\":[{\"maxHeight\":1200,\"width\":1920,\"height\":1200,\"recommended\":true}]", json);
        Assert.Contains("\"scales\":[100,125]", json);
        Assert.EndsWith("\"scale\":125}", json);
    }

    [Fact]
    public void Audio_messages_and_packets_match_the_android_side()
    {
        Assert.Equal("{\"type\":\"audioStart\",\"codec\":\"opus\",\"sampleRate\":48000,\"channels\":2,\"frameMs\":10}",
            new AudioStartMessage(AudioCodecs.Opus, 48000, 2, 10).ToJson());
        Assert.Equal("{\"type\":\"audioStop\"}", new AudioStopMessage().ToJson());
        var hello = Assert.IsType<HelloMessage>(ControlMessage.Parse(
            "{\"type\":\"hello\",\"protocol\":1,\"role\":\"receiver\",\"id\":\"tab\",\"name\":\"Tab A\",\"audioCodecs\":[\"opus\",\"pcm\"]}"));
        Assert.Equal(["opus", "pcm"], hello.AudioCodecs!);
        Assert.Equal(new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 1, 0, 9, 8 }, VideoPacket.EncodeAudio([9, 8], 256));
        Assert.False(VideoPacket.TryDecode(VideoPacket.EncodeAudio([9, 8], 256), out _, out _, out _)); // not video
    }

    [Fact]
    public void Microphone_messages_match_the_android_side()
    {
        Assert.Equal(new MicStartMessage("opus", 48000, 1, 20),
            ControlMessage.Parse("{\"type\":\"micStart\",\"codec\":\"opus\",\"sampleRate\":48000,\"channels\":1,\"frameMs\":20}"));
        Assert.IsType<MicStopMessage>(ControlMessage.Parse("{\"type\":\"micStop\"}"));
        Assert.True(Assert.IsType<ConfigureMessage>(ControlMessage.Parse("{\"type\":\"configure\",\"mic\":true}")).Mic);
    }

    [Fact]
    public void Pairing_messages_match_the_android_side()
    {
        Assert.Equal("{\"type\":\"pair\",\"token\":\"t0k\"}", new PairMessage(Token: "t0k").ToJson());
        Assert.Equal("{\"type\":\"pair\",\"pin\":\"482913\"}", new PairMessage(Pin: "482913").ToJson());
        Assert.Equal("{\"type\":\"pair\"}", new PairMessage().ToJson());
        Assert.False(Assert.IsType<PinRequiredMessage>(ControlMessage.Parse("{\"type\":\"pinRequired\"}")).Wrong);
        Assert.True(Assert.IsType<PinRequiredMessage>(ControlMessage.Parse("{\"type\":\"pinRequired\",\"wrong\":true}")).Wrong);
        Assert.Equal("t0k", Assert.IsType<PairedMessage>(ControlMessage.Parse("{\"type\":\"paired\",\"token\":\"t0k\"}")).Token);
        var hello = Assert.IsType<HelloMessage>(ControlMessage.Parse(
            "{\"type\":\"hello\",\"protocol\":1,\"role\":\"receiver\",\"id\":\"tab\",\"name\":\"Tab A\",\"features\":[\"pairing\"]}"));
        Assert.True(hello.Supports(Features.Pairing));
        Assert.Equal(ByeReasons.Away, Assert.IsType<ByeMessage>(ControlMessage.Parse("{\"type\":\"bye\",\"reason\":\"away\"}")).Reason);
    }

    [Fact]
    public void Key_messages_match_the_android_side()
    {
        Assert.Equal(new KeyMessage(Text: "ciao è"), ControlMessage.Parse("{\"type\":\"key\",\"text\":\"ciao è\"}"));
        var shortcut = Assert.IsType<KeyMessage>(ControlMessage.Parse("{\"type\":\"key\",\"key\":\"c\",\"modifiers\":[\"ctrl\"]}"));
        Assert.Equal(("c", "ctrl"), (shortcut.Key, shortcut.Modifiers!.Single()));
        Assert.Equal(KeyNames.Backspace, Assert.IsType<KeyMessage>(ControlMessage.Parse("{\"type\":\"key\",\"key\":\"backspace\"}")).Key);
        Assert.Equal("{\"type\":\"key\",\"key\":\"pageUp\"}", new KeyMessage(Key: KeyNames.PageUp).ToJson());
    }

    [Fact]
    public void Text_input_matches_the_android_side()
    {
        Assert.Equal("{\"type\":\"textInput\",\"active\":true}", new TextInputMessage(true).ToJson());
        Assert.Equal(new TextInputMessage(false), ControlMessage.Parse("{\"type\":\"textInput\",\"active\":false}"));
        var hello = Assert.IsType<HelloMessage>(ControlMessage.Parse(
            "{\"type\":\"hello\",\"protocol\":1,\"role\":\"receiver\",\"id\":\"tab\",\"name\":\"Tab A\",\"features\":[\"textInput\"]}"));
        Assert.True(hello.Supports(Features.TextInput));
    }
}
