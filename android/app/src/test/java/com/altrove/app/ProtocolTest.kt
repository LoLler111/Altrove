package com.altrove.app

import android.view.MotionEvent
import com.altrove.app.protocol.AudioStart
import com.altrove.app.protocol.AudioStop
import com.altrove.app.protocol.Configure
import com.altrove.app.protocol.Cursor
import com.altrove.app.protocol.CursorShape
import com.altrove.app.protocol.Hevc
import com.altrove.app.protocol.MonitorOrientations
import com.altrove.app.protocol.MonitorPositions
import com.altrove.app.protocol.VideoCodecs
import com.altrove.app.protocol.DisplayInfo
import com.altrove.app.protocol.Features
import com.altrove.app.protocol.H264
import com.altrove.app.protocol.Hello
import com.altrove.app.protocol.Keyframe
import com.altrove.app.protocol.Messages
import com.altrove.app.protocol.MicStart
import com.altrove.app.protocol.MicStop
import com.altrove.app.protocol.Mouse
import com.altrove.app.protocol.ResolutionChoice
import com.altrove.app.protocol.Ping
import com.altrove.app.protocol.Pong
import com.altrove.app.protocol.Start
import com.altrove.app.protocol.ScreenChoice
import com.altrove.app.protocol.Stats
import com.altrove.app.protocol.StreamSettings
import com.altrove.app.protocol.Touch
import com.altrove.app.protocol.TouchPointer
import com.altrove.app.protocol.TouchStates
import com.altrove.app.protocol.VideoPacket
import com.altrove.app.receiver.TouchMapper
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test
import java.nio.ByteBuffer

/** The same messages the Windows tests use (tests/Altrove.Core.Tests/ProtocolTests.cs). */
class ProtocolTest {
    @Test
    fun parses_what_the_windows_sender_writes() {
        val hello = Messages.parse("""{"type":"hello","protocol":1,"role":"sender","id":"pc","name":"PC-FISSO","app":"0.1.0"}""")
        assertEquals(Hello(1, "sender", "pc", "PC-FISSO", "0.1.0"), hello)
        val start = Messages.parse("""{"type":"start","codec":"h264","width":1280,"height":720,"fps":60,"mode":"mirror"}""")
        assertEquals(Start("h264", 1280, 720, 60, "mirror"), start)
        assertEquals(Ping(42), Messages.parse("""{"t":42,"type":"ping"}"""))
        assertEquals(Keyframe, Messages.parse("""{"type":"keyframe"}"""))
    }

    @Test
    fun latency_fields_match_the_windows_side() {
        // The same messages as ProtocolTests.Latency_fields_match_the_android_side on the PC.
        assertEquals(Pong(42, 123456789012), Messages.parse("""{"type":"pong","t":42,"now":123456789012}"""))
        assertEquals(Pong(42), Messages.parse("""{"type":"pong","t":42}"""))
        assertEquals(
            """{"type":"stats","fps":60.0,"decodeMs":4.0,"dropped":0,"latencyMs":28.5,"receiverMs":9.0}""",
            Messages.encode(Stats(60.0, 4.0, 0, 28.5, 9.0)),
        )
    }

    @Test
    fun low_latency_rides_on_start_settings_and_configure() {
        // The same messages as ProtocolTests.Low_latency_rides_on_start_settings_and_configure on the PC.
        val start = Messages.parse("""{"type":"start","codec":"h264","width":1280,"height":720,"fps":60,"mode":"mirror","lowLatency":true}""")
        assertEquals(Start("h264", 1280, 720, 60, "mirror", lowLatency = true), start)
        assertNull((Messages.parse("""{"type":"start","codec":"h264","width":1280,"height":720,"fps":60,"mode":"mirror"}""") as Start).lowLatency)
        assertEquals("""{"type":"configure","lowLatency":true}""", Messages.encode(Configure(lowLatency = true)))
        val settings = Messages.parse(
            """{"type":"settings","mode":"mirror","maxHeight":1080,"fps":60,"bitrateKbps":12000,""" +
                """"choices":{"modes":["mirror"],"screens":[],"maxHeights":[0],"fps":[60],"bitratesKbps":[12000]},"lowLatency":false}""",
        ) as StreamSettings
        assertEquals(false, settings.lowLatency)
    }

    @Test
    fun unknown_types_and_garbage_are_null() {
        assertNull(Messages.parse("""{"type":"future","x":1}"""))
        assertNull(Messages.parse("not json"))
        assertNull(Messages.parse("""{"no":"type"}"""))
        assertNull(Messages.parse("""{"type":"start","width":"wide"}"""))
    }

    @Test
    fun writes_what_the_windows_sender_reads() {
        val hello = Hello(1, "receiver", "tab", "Tab A", "0.1.0", DisplayInfo(1920, 1200, 60.0), listOf("h264"), 1920, 1080)
        val json = Messages.encode(hello)
        assertTrue(json, json.startsWith("""{"type":"hello""""))
        assertTrue(json, json.contains(""""display":{"width":1920,"height":1200,"refreshRate":60.0}"""))
        assertEquals("""{"type":"keyframe"}""", Messages.encode(Keyframe))
        assertEquals("""{"type":"stats","fps":59.0,"dropped":0}""", Messages.encode(Stats(59.0, dropped = 0)))
    }

    @Test
    fun video_packet_header() {
        val bytes = byteArrayOf(1, 3, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0x65)
        val packet = VideoPacket.parse(ByteBuffer.wrap(bytes))!!
        assertTrue(packet.isKeyframe)
        assertTrue(packet.hasParameterSets)
        assertEquals(256L, packet.presentationMicros)
        assertEquals(5, packet.length)
        assertNull(VideoPacket.parse(ByteBuffer.wrap(byteArrayOf(2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1))))
        // Read in place, without a copy.
        assertSame(bytes, packet.data)
        assertEquals(10, packet.offset)
    }

    @Test
    fun video_packet_in_the_middle_of_a_buffer_or_read_only() {
        val bytes = byteArrayOf(9, 9, 1, 1, 0, 0, 0, 0, 0, 0, 0, 7, 0, 0, 0, 1, 0x65, 9)
        val middle = ByteBuffer.wrap(bytes, 2, 15).slice()
        val packet = VideoPacket.parse(middle)!!
        assertEquals(7L, packet.presentationMicros)
        assertEquals(5, packet.length)
        assertEquals(listOf<Byte>(0, 0, 0, 1, 0x65), packet.data.copyOfRange(packet.offset, packet.offset + packet.length).toList())
        val readOnly = VideoPacket.parse(ByteBuffer.wrap(bytes, 2, 15).asReadOnlyBuffer())!!
        assertEquals(7L, readOnly.presentationMicros)
        assertEquals(listOf<Byte>(0, 0, 0, 1, 0x65), readOnly.data.copyOfRange(readOnly.offset, readOnly.offset + readOnly.length).toList())
    }

    @Test
    fun finds_sps_and_pps() {
        val data = byteArrayOf(0, 0, 0, 1, 0x67, 0xAA.toByte(), 0, 0, 1, 0x68, 0xBB.toByte(), 0, 0, 0, 1, 0x65, 0x11)
        assertEquals(3, H264.nalUnits(data).size)
        val (sps, pps) = H264.parameterSets(data, 0, data.size)!!
        assertArrayEquals(byteArrayOf(0, 0, 0, 1, 0x67, 0xAA.toByte()), sps)
        assertArrayEquals(byteArrayOf(0, 0, 0, 1, 0x68, 0xBB.toByte()), pps)
        assertNull(H264.parameterSets(byteArrayOf(0, 0, 1, 0x65, 1), 0, 5))
    }

    // The same JSON as tests/Altrove.Core.Tests/ProtocolTests.cs.

    @Test
    fun hello_features() {
        val hello = Messages.parse("""{"type":"hello","protocol":1,"role":"sender","id":"pc","name":"PC-FISSO","features":["touch","configure"]}""") as Hello
        assertTrue(hello.supports(Features.TOUCH))
        assertTrue(hello.supports(Features.CONFIGURE))
        assertFalse(Hello(1, "sender", "pc", "PC").supports(Features.TOUCH))
    }

    @Test
    fun touch_is_written_as_the_windows_sender_reads_it() {
        val touch = Touch(listOf(TouchPointer(0, 0.25, 0.5, TouchStates.DOWN), TouchPointer(1, 1.0, 0.0, TouchStates.MOVE)))
        assertEquals(
            """{"type":"touch","pointers":[{"id":0,"x":0.25,"y":0.5,"state":"down"},{"id":1,"x":1.0,"y":0.0,"state":"move"}]}""",
            Messages.encode(touch),
        )
    }

    @Test
    fun configure_carries_only_what_changes() {
        assertEquals("""{"type":"configure","fps":30}""", Messages.encode(Configure(fps = 30)))
        assertEquals(Configure(mode = "extend", maxHeight = 720), Messages.parse("""{"type":"configure","mode":"extend","maxHeight":720}"""))
    }

    @Test
    fun parses_the_settings_the_windows_sender_writes() {
        val json = """{"type":"settings","mode":"mirror","screen":"\\\\.\\DISPLAY1","maxHeight":0,"fps":60,"bitrateKbps":12000,""" +
            """"choices":{"modes":["mirror","extend"],"screens":[{"id":"\\\\.\\DISPLAY1","name":"Schermo 1"}],""" +
            """"maxHeights":[0,1080,720],"fps":[60,30],"bitratesKbps":[6000,12000]}}"""
        val settings = Messages.parse(json) as StreamSettings
        assertEquals("\\\\.\\DISPLAY1", settings.screen)
        assertEquals(listOf(ScreenChoice("\\\\.\\DISPLAY1", "Schermo 1")), settings.choices.screens)
        assertEquals(listOf(0, 1080, 720), settings.choices.maxHeights)
        assertNull(settings.notice)
    }

    @Test
    fun motion_events_become_touch_messages() {
        // Second finger down while the first stays: both listed, only the new one "down".
        val two = TouchMapper.message(MotionEvent.ACTION_POINTER_DOWN, 1, intArrayOf(0, 1), floatArrayOf(100f, 1999f), floatArrayOf(50f, 600f), 2000, 1200)!!
        assertEquals(listOf(TouchPointer(0, 0.05, 0.0417, TouchStates.MOVE), TouchPointer(1, 0.9995, 0.5, TouchStates.DOWN)), two.pointers)
        val up = TouchMapper.message(MotionEvent.ACTION_POINTER_UP, 0, intArrayOf(0, 1), floatArrayOf(-5f, 2100f), floatArrayOf(0f, 0f), 2000, 1200)!!
        assertEquals(listOf(TouchStates.UP, TouchStates.MOVE), up.pointers.map { it.state })
        assertEquals(listOf(0.0, 1.0), up.pointers.map { it.x }) // clamped to the picture
        assertEquals(TouchStates.CANCEL, TouchMapper.message(MotionEvent.ACTION_CANCEL, 0, intArrayOf(3), floatArrayOf(1f), floatArrayOf(1f), 10, 10)!!.pointers[0].state)
        assertNull(TouchMapper.message(MotionEvent.ACTION_HOVER_MOVE, 0, intArrayOf(0), floatArrayOf(1f), floatArrayOf(1f), 10, 10))
        assertNull(TouchMapper.message(MotionEvent.ACTION_DOWN, 0, intArrayOf(0), floatArrayOf(1f), floatArrayOf(1f), 0, 10))
    }

    @Test
    fun mouse_and_resolutions_match_the_windows_side() {
        assertEquals("""{"type":"mouse","action":"move","dx":0.0125,"dy":-0.004}""", Messages.encode(Mouse("move", dx = 0.0125, dy = -0.004)))
        assertEquals("""{"type":"mouse","action":"click","button":"right"}""", Messages.encode(Mouse("click", button = "right")))
        val settings = Messages.parse(
            """{"type":"settings","mode":"extend","maxHeight":1200,"fps":60,"bitrateKbps":12000,"scale":125,""" +
                """"choices":{"modes":["mirror","extend"],"screens":[],"maxHeights":[0],"fps":[60],"bitratesKbps":[12000],""" +
                """"resolutions":[{"maxHeight":1600,"width":2560,"height":1600,"recommended":false},{"maxHeight":1200,"width":1920,"height":1200,"recommended":true}],""" +
                """"scales":[100,125,150]}}""",
        ) as StreamSettings
        assertEquals(125, settings.scale)
        assertEquals(ResolutionChoice(1200, 1920, 1200, true), settings.choices.resolutions!![1])
        assertEquals(listOf(100, 125, 150), settings.choices.scales)
        assertEquals("""{"type":"configure","scale":150}""", Messages.encode(Configure(scale = 150)))
    }

    @Test
    fun audio_messages_match_the_windows_side() {
        assertEquals(AudioStart("opus", 48000, 2, 10), Messages.parse("""{"type":"audioStart","codec":"opus","sampleRate":48000,"channels":2,"frameMs":10}"""))
        assertEquals(AudioStop, Messages.parse("""{"type":"audioStop"}"""))
        val hello = Messages.encode(Hello(1, "receiver", "tab", "Tab A", audioCodecs = listOf("opus", "pcm")))
        assertTrue(hello, hello.contains(""""audioCodecs":["opus","pcm"]"""))
        val head = com.altrove.app.receiver.AudioPlayer.opusHead(2, 48000)
        val bytes = ByteArray(head.remaining()).also { head.get(it) }
        assertArrayEquals(byteArrayOf(0x4F, 0x70, 0x75, 0x73, 0x48, 0x65, 0x61, 0x64, 1, 2, 0, 0, 0x80.toByte(), 0xBB.toByte(), 0, 0, 0, 0, 0), bytes)
    }

    @Test
    fun microphone_messages_match_the_windows_side() {
        assertEquals("""{"type":"micStart","codec":"opus","sampleRate":48000,"channels":1,"frameMs":20}""", Messages.encode(MicStart("opus", 48000, 1, 20)))
        assertEquals("""{"type":"micStop"}""", Messages.encode(MicStop))
        assertEquals("""{"type":"configure","mic":true}""", Messages.encode(Configure(mic = true)))
        assertArrayEquals(byteArrayOf(3, 0, 0, 0, 0, 0, 0, 0, 1, 0, 9, 8), com.altrove.app.receiver.MicCapture.packet(byteArrayOf(9, 8), 0, 2, 256))
    }

    @Test
    fun pairing_messages_match_the_windows_side() {
        assertEquals(com.altrove.app.protocol.PairRequest(token = "t0k"), Messages.parse("""{"type":"pair","token":"t0k"}"""))
        assertEquals(com.altrove.app.protocol.PairRequest(pin = "482913"), Messages.parse("""{"type":"pair","pin":"482913"}"""))
        assertEquals(com.altrove.app.protocol.PairRequest(), Messages.parse("""{"type":"pair"}"""))
        assertEquals("""{"type":"pinRequired"}""", Messages.encode(com.altrove.app.protocol.PinRequired()))
        assertEquals("""{"type":"pinRequired","wrong":true}""", Messages.encode(com.altrove.app.protocol.PinRequired(wrong = true)))
        assertEquals("""{"type":"paired","token":"t0k"}""", Messages.encode(com.altrove.app.protocol.Paired("t0k")))
        val hello = Messages.encode(Hello(1, "receiver", "tab", "Tab A", features = listOf(Features.PAIRING)))
        assertTrue(hello, hello.contains(""""features":["pairing"]"""))
        assertEquals("""{"type":"bye","reason":"away"}""", Messages.encode(com.altrove.app.protocol.Bye(com.altrove.app.protocol.ByeReasons.AWAY)))
    }

    @Test
    fun key_messages_match_the_windows_side() {
        assertEquals("""{"type":"key","text":"ciao è"}""", Messages.encode(com.altrove.app.protocol.Key(text = "ciao è")))
        assertEquals("""{"type":"key","key":"c","modifiers":["ctrl"]}""", Messages.encode(com.altrove.app.protocol.Key(key = "c", modifiers = listOf("ctrl"))))
        assertEquals("""{"type":"key","key":"backspace"}""", Messages.encode(com.altrove.app.protocol.Key(key = "backspace")))
        assertEquals(com.altrove.app.protocol.Key(key = "pageUp"), Messages.parse("""{"type":"key","key":"pageUp"}"""))
    }

    @Test
    fun text_input_matches_the_windows_side() {
        assertEquals(com.altrove.app.protocol.TextInput(true), Messages.parse("""{"type":"textInput","active":true}"""))
        assertEquals("""{"type":"textInput","active":false}""", Messages.encode(com.altrove.app.protocol.TextInput(false)))
        val hello = Messages.encode(Hello(1, "receiver", "tab", "Tab A", features = listOf(Features.TEXT_INPUT)))
        assertTrue(hello, hello.contains(""""features":["textInput"]"""))
    }

    @Test
    fun codec_cursor_and_position_match_the_windows_side() {
        // The same messages as ProtocolTests.Codec_cursor_and_position_fields_round_trip_and_stay_out_when_unset on the PC.
        assertEquals(
            Start(VideoCodecs.HEVC, 1920, 1200, 60, "extend", cursor = true, cursorScale = 1.0),
            Messages.parse("""{"type":"start","codec":"hevc","width":1920,"height":1200,"fps":60,"mode":"extend","cursor":true,"cursorScale":1}"""),
        )
        assertEquals("""{"type":"configure","codec":"hevc","position":"left"}""", Messages.encode(Configure(codec = VideoCodecs.HEVC, position = MonitorPositions.LEFT)))
        assertEquals(Cursor(3, 0.25, 0.5, true), Messages.parse("""{"type":"cursor","shape":3,"x":0.25,"y":0.5,"visible":true}"""))
        val settings = Messages.parse(
            """{"type":"settings","mode":"extend","maxHeight":1200,"fps":60,"bitrateKbps":12000,"codec":"hevc","position":"above",""" +
                """"choices":{"modes":["extend"],"screens":[],"maxHeights":[0],"fps":[60],"bitratesKbps":[12000],"codecs":["h264","hevc"],"positions":["right","left","above","below"]}}""",
        ) as StreamSettings
        assertEquals(VideoCodecs.HEVC, settings.codec)
        assertEquals(MonitorPositions.ABOVE, settings.position)
        assertEquals(listOf("right", "left", "above", "below"), settings.choices.positions)
        assertEquals(listOf("h264", "hevc"), settings.choices.codecs)
    }

    @Test
    fun orientation_matches_the_windows_side() {
        // The same messages as ProtocolTests.Orientation_fields_round_trip_and_stay_out_when_unset on the PC.
        assertEquals("""{"type":"configure","orientation":"portrait"}""", Messages.encode(Configure(orientation = MonitorOrientations.PORTRAIT)))
        assertFalse(Messages.encode(Configure(position = MonitorPositions.LEFT)).contains("orientation"))
        val settings = Messages.parse(
            """{"type":"settings","mode":"extend","maxHeight":1080,"fps":60,"bitrateKbps":12000,"orientation":"portrait",""" +
                """"choices":{"modes":["extend"],"screens":[],"maxHeights":[0],"fps":[60],"bitratesKbps":[12000],"orientations":["landscape","portrait"]}}""",
        ) as StreamSettings
        assertEquals(MonitorOrientations.PORTRAIT, settings.orientation)
        assertEquals(listOf("landscape", "portrait"), settings.choices.orientations)
    }

    @Test
    fun cursor_shape_written_by_the_windows_sender() {
        // CursorShape(5, 2, 1, hotspot 1,0, one frame): a red-ish opaque pixel and an inverting one, as .NET's ZLibStream wrote it.
        val hex = "040000000000000000050002000100010000000100007801E31291FB0F040C000F8A0439"
        val bytes = ByteArray(hex.length / 2) { hex.substring(it * 2, it * 2 + 2).toInt(16).toByte() }
        val shape = CursorShape.parse(bytes)!!
        assertEquals(listOf(5, 2, 1, 1, 0, 1), listOf(shape.id, shape.width, shape.height, shape.hotX, shape.hotY, shape.frames))
        assertArrayEquals(byteArrayOf(10, 20, 30, -1, -1, -1, -1, 0), shape.rgba)
        assertArrayEquals(intArrayOf(0xFF0A141E.toInt(), 0), shape.argb(0))
        assertArrayEquals(intArrayOf(0, -1), shape.invertMask(0))
        assertNull(CursorShape.parse(bytes.copyOf(14)))
        assertNull(CursorShape.parse(byteArrayOf(1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)))
    }

    @Test
    fun hevc_parameter_sets_go_together_into_csd0() {
        val keyframe = byteArrayOf(0, 0, 0, 1, 0x40, 1, 7, 0, 0, 0, 1, 0x42, 1, 8, 0, 0, 0, 1, 0x44, 1, 9, 0, 0, 0, 1, 0x26, 1, 3)
        assertArrayEquals(keyframe.copyOf(21), Hevc.parameterSets(keyframe, 0, keyframe.size))
        assertNull(Hevc.parameterSets(keyframe, 7, keyframe.size - 7)) // without the VPS
    }
}
