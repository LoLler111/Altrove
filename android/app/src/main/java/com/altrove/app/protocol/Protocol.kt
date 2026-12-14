package com.altrove.app.protocol

import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonPrimitive
import java.nio.ByteBuffer
import java.nio.ByteOrder

/** Shared with the Windows app: docs/PROTOCOLLO.md. */
object AltroveProtocol {
    const val VERSION = 1
    const val DEFAULT_PORT = 47800
    const val SERVICE_TYPE = "_altrove._tcp"
}

@Serializable
data class DisplayInfo(val width: Int, val height: Int, val refreshRate: Double)

@Serializable
sealed class ControlMessage

@Serializable
@SerialName("hello")
data class Hello(
    val protocol: Int,
    val role: String,
    val id: String,
    val name: String,
    val app: String? = null,
    val display: DisplayInfo? = null,
    val codecs: List<String>? = null,
    val maxWidth: Int? = null,
    val maxHeight: Int? = null,
    val features: List<String>? = null,
    val audioCodecs: List<String>? = null,
) : ControlMessage() {
    fun supports(feature: String) = features?.contains(feature) == true
}

/**
 * A stream follows. [lowLatency] true: keep the Wi-Fi awake and the queue short (absent = false).
 * [cursor] true (from 0.8): the PC's pointer is not in the picture, this device draws it from [Cursor] messages, at
 * [cursorScale] pixels of the picture per pixel of its shapes.
 */
@Serializable
@SerialName("start")
data class Start(
    val codec: String,
    val width: Int,
    val height: Int,
    val fps: Int,
    val mode: String,
    val lowLatency: Boolean? = null,
    val cursor: Boolean? = null,
    val cursorScale: Double? = null,
) : ControlMessage()

@Serializable
@SerialName("stop")
data object Stop : ControlMessage()

@Serializable
@SerialName("keyframe")
data object Keyframe : ControlMessage()

@Serializable
@SerialName("ping")
data class Ping(val t: Long) : ControlMessage()

/** [now] (from 0.7, sender only): the sender's clock of the video packets' instants, in microseconds, when it answered. */
@Serializable
@SerialName("pong")
data class Pong(val t: Long, val now: Long? = null) : ControlMessage()

@Serializable
@SerialName("stats")
data class Stats(
    val fps: Double,
    val decodeMs: Double? = null,
    val dropped: Int? = null,
    /** From 0.7: capture on the PC → this screen, estimated with [ClockSync][com.altrove.app.receiver.ClockSync]. */
    val latencyMs: Double? = null,
    /** From 0.7: this device's share, from the packet's arrival to the screen. */
    val receiverMs: Double? = null,
) : ControlMessage()

@Serializable
@SerialName("bye")
data class Bye(val reason: String) : ControlMessage()

/** Optional abilities a peer lists in its hello (docs/PROTOCOLLO.md, "features"). */
object Features {
    /** The sender accepts touch messages. */
    const val TOUCH = "touch"

    /** The sender sends settings and accepts configure. */
    const val CONFIGURE = "configure"

    /** The sender accepts mouse messages (this receiver as a trackpad). */
    const val MOUSE = "mouse"

    /** In extend mode the virtual monitor's scale can be chosen. */
    const val SCALE = "scale"

    /** The sender streams the PC's sound and accepts configure.audio. */
    const val AUDIO = "audio"

    /** The sender takes this device's microphone and makes it a Windows microphone. */
    const val MIC = "mic"

    /** This receiver: a sender must pair (pair → paired) first. A sender: it knows how to. */
    const val PAIRING = "pairing"

    /** The sender accepts [Key] messages: this device types on the PC. */
    const val KEYBOARD = "keyboard"

    /** This receiver accepts [TextInput]: it opens its keyboard when a touch on the PC lands in a text field. */
    const val TEXT_INPUT = "textInput"

    /** This receiver draws the PC's pointer from [Cursor] messages and [CursorShape]s (from 0.8). */
    const val CURSOR = "cursor"
}

object VideoCodecs {
    const val H264 = "h264"

    /** H.265, from 0.8: offered when this device has a hardware decoder for it. */
    const val HEVC = "hevc"
}

/** Where the PC puts the virtual monitor of Estendi, next to its own screens (from 0.8). */
object MonitorPositions {
    const val RIGHT = "right"
    const val LEFT = "left"
    const val ABOVE = "above"
    const val BELOW = "below"
}

/**
 * Estendi's virtual monitor lying or standing (from 0.8.7): a choice of the stream, not of how this device is held.
 * A portrait monitor on a tablet held in landscape shows with black bars, and fills it once the tablet is turned.
 */
object MonitorOrientations {
    const val LANDSCAPE = "landscape"
    const val PORTRAIT = "portrait"
}

/**
 * The PC's pointer moved, changed or hid: [shape] names a [CursorShape] sent before, [x]/[y] are where its hotspot is
 * on the picture (0 to 1, outside when it is on another screen of the PC), [visible] false when Windows hides it.
 */
@Serializable
@SerialName("cursor")
data class Cursor(val shape: Int, val x: Double, val y: Double, val visible: Boolean) : ControlMessage()

object ByeReasons {
    const val USER = "user"
    const val REPLACED = "replaced"
    const val PROTOCOL = "protocol"
    const val ERROR = "error"

    /** This app went to the background or the screen turned off: the PC may connect again when it is back. */
    const val AWAY = "away"

    /** Pairing failed or was refused here. */
    const val PAIRING = "pairing"

    /** The sender is too old for pairing. */
    const val UPDATE = "update"
}

/** Sender → receiver after the hellos: the token of an earlier pairing, or the PIN shown here. */
@Serializable
@SerialName("pair")
data class PairRequest(val token: String? = null, val pin: String? = null) : ControlMessage()

/** Receiver → sender: a PIN is on this screen for the user to type on the PC; [wrong] after a wrong one. */
@Serializable
@SerialName("pinRequired")
data class PinRequired(val wrong: Boolean = false) : ControlMessage()

/** Receiver → sender: paired; the PC keeps [token] to connect next time without a PIN. */
@Serializable
@SerialName("paired")
data class Paired(val token: String) : ControlMessage()

object KeyNames {
    const val ENTER = "enter"
    const val BACKSPACE = "backspace"
    const val DELETE = "delete"
    const val TAB = "tab"
    const val ESCAPE = "escape"
    const val SPACE = "space"
    const val LEFT = "left"
    const val RIGHT = "right"
    const val UP = "up"
    const val DOWN = "down"
    const val HOME = "home"
    const val END = "end"
    const val PAGE_UP = "pageUp"
    const val PAGE_DOWN = "pageDown"
    const val WIN = "win"
}

object KeyModifiers {
    const val CTRL = "ctrl"
    const val ALT = "alt"
    const val SHIFT = "shift"
    const val WIN = "win"
}

/** This device's keyboard on the PC: [text] typed as it is, or one [key] (a [KeyNames] name, a letter or a digit) with [modifiers] held. */
@Serializable
@SerialName("key")
data class Key(val text: String? = null, val key: String? = null, val modifiers: List<String>? = null) : ControlMessage()

/** After a touch or a trackpad click from here: [active] when it put the PC's focus in a text field, false when not. */
@Serializable
@SerialName("textInput")
data class TextInput(val active: Boolean) : ControlMessage()

object TouchStates {
    const val DOWN = "down"
    const val MOVE = "move"
    const val UP = "up"
    const val CANCEL = "cancel"
}

object StreamModes {
    const val MIRROR = "mirror"
    const val EXTEND = "extend"
}

@Serializable
data class ScreenChoice(val id: String, val name: String)

/** What the receiver may ask for in [Configure]. */
@Serializable
data class SettingsChoices(
    val modes: List<String>,
    val screens: List<ScreenChoice>,
    val maxHeights: List<Int>,
    val fps: List<Int>,
    val bitratesKbps: List<Int>,
    val resolutions: List<ResolutionChoice>? = null,
    val scales: List<Int>? = null,
    /** From 0.8: the codecs the PC can send this device; null from older PCs. */
    val codecs: List<String>? = null,
    /** From 0.8, only in extend: where the virtual monitor can go ([MonitorPositions]). */
    val positions: List<String>? = null,
    /** From 0.8.7, only in extend: [MonitorOrientations] the virtual monitor can have. */
    val orientations: List<String>? = null,
)

/** A resolution the sender offers: [maxHeight] is what to ask for, [width]×[height] what arrives. */
@Serializable
data class ResolutionChoice(val maxHeight: Int, val width: Int, val height: Int, val recommended: Boolean = false)

/** What the sender is streaming and what can be changed; [maxHeight] 0 means automatic. */
@Serializable
@SerialName("settings")
data class StreamSettings(
    val mode: String,
    val screen: String? = null,
    val maxHeight: Int,
    val fps: Int,
    val bitrateKbps: Int,
    val choices: SettingsChoices,
    val notice: String? = null,
    val scale: Int? = null,
    val audio: Boolean? = null,
    val touch: Boolean? = null,
    val mic: Boolean? = null,
    /** "Riduci la latenza al minimo"; null from senders before 0.7, which do not have it. */
    val lowLatency: Boolean? = null,
    /** From 0.8: the codec in use. */
    val codec: String? = null,
    /** From 0.8, in extend: where the virtual monitor is. */
    val position: String? = null,
    /** From 0.8.7, in extend: whether the virtual monitor lies or stands ([MonitorOrientations]). */
    val orientation: String? = null,
) : ControlMessage()

/** A request to change some settings; null fields stay as they are. */
@Serializable
@SerialName("configure")
data class Configure(
    val mode: String? = null,
    val screen: String? = null,
    val maxHeight: Int? = null,
    val fps: Int? = null,
    val bitrateKbps: Int? = null,
    val scale: Int? = null,
    val audio: Boolean? = null,
    val mic: Boolean? = null,
    val lowLatency: Boolean? = null,
    val codec: String? = null,
    val position: String? = null,
    val orientation: String? = null,
) : ControlMessage()

/** One finger, at a position on the streamed image from 0 to 1. */
@Serializable
data class TouchPointer(val id: Int, val x: Double, val y: Double, val state: String)

/** Every finger on the screen right now, sent at each change. */
@Serializable
@SerialName("touch")
data class Touch(val pointers: List<TouchPointer>) : ControlMessage()

object AudioCodecs {
    const val OPUS = "opus"
    const val PCM = "pcm"
}

/** Audio packets (binary kind 2) in this format follow, until [AudioStop] or another [AudioStart]. */
@Serializable
@SerialName("audioStart")
data class AudioStart(val codec: String, val sampleRate: Int, val channels: Int, val frameMs: Int) : ControlMessage()

@Serializable
@SerialName("audioStop")
data object AudioStop : ControlMessage()

/** This device's microphone: binary packets of kind 3 in this format follow, until [MicStop]. */
@Serializable
@SerialName("micStart")
data class MicStart(val codec: String, val sampleRate: Int, val channels: Int, val frameMs: Int) : ControlMessage()

@Serializable
@SerialName("micStop")
data object MicStop : ControlMessage()

object MouseActions {
    const val MOVE = "move"
    const val DOWN = "down"
    const val UP = "up"
    const val CLICK = "click"
    const val SCROLL = "scroll"
}

object MouseButtons {
    const val LEFT = "left"
    const val RIGHT = "right"
}

/** This receiver as a trackpad: a relative move (fractions of the image), a button, or the wheel (notches). */
@Serializable
@SerialName("mouse")
data class Mouse(val action: String, val dx: Double? = null, val dy: Double? = null, val button: String? = null) : ControlMessage()

object Messages {
    private val known = setOf("hello", "start", "stop", "keyframe", "ping", "pong", "stats", "bye", "settings", "configure", "touch", "mouse", "audioStart", "audioStop", "micStart", "micStop", "pair", "pinRequired", "paired", "key", "textInput", "cursor")

    val json = Json {
        classDiscriminator = "type"
        ignoreUnknownKeys = true
        explicitNulls = false
    }

    fun encode(message: ControlMessage): String = json.encodeToString(ControlMessage.serializer(), message)

    /** Null for message types this version does not know (a newer sender) or for text that is not a message. */
    fun parse(text: String): ControlMessage? = try {
        val type = (json.parseToJsonElement(text) as? JsonObject)?.get("type")?.jsonPrimitive?.contentOrNull
        if (type in known) json.decodeFromString(ControlMessage.serializer(), text) else null
    } catch (e: SerializationException) {
        null
    } catch (e: IllegalArgumentException) {
        null
    }
}

/** One binary message: 10-byte header (kind, flags, presentation time in µs) and an Annex B access unit. */
class VideoPacket(val flags: Int, val presentationMicros: Long, val data: ByteArray, val offset: Int, val length: Int) {
    val isKeyframe get() = flags and FLAG_KEYFRAME != 0
    val hasParameterSets get() = flags and FLAG_PARAMETER_SETS != 0

    companion object {
        const val KIND_VIDEO = 1
        const val KIND_AUDIO = 2
        const val KIND_MIC = 3
        const val KIND_CURSOR = 4
        const val HEADER_SIZE = 10
        const val FLAG_KEYFRAME = 1
        const val FLAG_PARAMETER_SETS = 2

        /**
         * The packet in [buffer], which it must not reuse afterwards: a heap buffer is read in place, not copied
         * (Java-WebSocket allocates a new one for every message, and a frame copied again is a second large array
         * per frame for the garbage collector).
         */
        fun parse(buffer: ByteBuffer): VideoPacket? {
            val length = buffer.remaining()
            if (length < HEADER_SIZE) return null
            val start = buffer.position()
            if (buffer.get(start).toInt() != KIND_VIDEO) return null
            val flags = buffer.get(start + 1).toInt() and 0xFF
            val pts = buffer.duplicate().order(ByteOrder.BIG_ENDIAN).getLong(start + 2)
            if (buffer.hasArray() && !buffer.isReadOnly) {
                val offset = buffer.arrayOffset() + start
                return VideoPacket(flags, pts, buffer.array(), offset + HEADER_SIZE, length - HEADER_SIZE)
            }
            val bytes = ByteArray(length - HEADER_SIZE)
            buffer.duplicate().apply { position(start + HEADER_SIZE) }.get(bytes)
            return VideoPacket(flags, pts, bytes, 0, bytes.size)
        }
    }
}

/**
 * One shape of the PC's pointer (binary kind 4): [frames] pictures of [width]×[height] one under the other in [rgba]
 * (R, G, B, A, straight alpha), [frameMs] apart. White with alpha 0 inverts what is under it.
 */
class CursorShape(
    val id: Int,
    val width: Int,
    val height: Int,
    val hotX: Int,
    val hotY: Int,
    val frames: Int,
    val frameMs: Int,
    val rgba: ByteArray,
) {
    /** ARGB ints of one frame, for a Bitmap; inverting pixels are left transparent here and drawn by [invertMask]. */
    fun argb(frame: Int): IntArray {
        val size = width * height
        val out = IntArray(size)
        val base = frame.coerceIn(0, frames - 1) * size * 4
        for (i in 0 until size) {
            val o = base + i * 4
            val r = rgba[o].toInt() and 0xFF
            val g = rgba[o + 1].toInt() and 0xFF
            val b = rgba[o + 2].toInt() and 0xFF
            val a = rgba[o + 3].toInt() and 0xFF
            out[i] = if (a == 0) 0 else (a shl 24) or (r shl 16) or (g shl 8) or b
        }
        return out
    }

    /** Opaque white where the pixel inverts the screen, transparent elsewhere: drawn with a difference blend. */
    fun invertMask(frame: Int): IntArray? {
        val size = width * height
        val base = frame.coerceIn(0, frames - 1) * size * 4
        var any = false
        val out = IntArray(size) { i ->
            val o = base + i * 4
            if (isInvert(o)) {
                any = true
                -1 // 0xFFFFFFFF
            } else 0
        }
        return if (any) out else null
    }

    private fun isInvert(o: Int) =
        rgba[o + 3].toInt() == 0 && rgba[o].toInt() and 0xFF == 255 && rgba[o + 1].toInt() and 0xFF == 255 && rgba[o + 2].toInt() and 0xFF == 255

    companion object {
        private const val INFO_SIZE = 12

        /** The shape in a binary message of kind 4; null for anything else or a damaged one. */
        fun parse(bytes: ByteArray): CursorShape? {
            if (bytes.size < VideoPacket.HEADER_SIZE + INFO_SIZE || bytes[0].toInt() != VideoPacket.KIND_CURSOR) return null
            val header = ByteBuffer.wrap(bytes).order(ByteOrder.BIG_ENDIAN)
            val id = header.getLong(2).toInt()
            fun u16(at: Int) = header.getShort(VideoPacket.HEADER_SIZE + at).toInt() and 0xFFFF
            val width = u16(0)
            val height = u16(2)
            val frames = u16(8).coerceAtLeast(1)
            val rgba = ByteArray(width * height * frames * 4)
            val inflater = java.util.zip.Inflater()
            return try {
                inflater.setInput(bytes, VideoPacket.HEADER_SIZE + INFO_SIZE, bytes.size - VideoPacket.HEADER_SIZE - INFO_SIZE)
                var done = 0
                while (done < rgba.size) {
                    val n = inflater.inflate(rgba, done, rgba.size - done)
                    if (n == 0 && (inflater.finished() || inflater.needsInput() || inflater.needsDictionary())) break
                    done += n
                }
                if (done < rgba.size) null else CursorShape(id, width, height, u16(4), u16(6), frames, u16(10), rgba)
            } catch (e: java.util.zip.DataFormatException) {
                null
            } finally {
                inflater.end()
            }
        }
    }
}

/** HEVC (H.265): two-byte NAL headers, VPS/SPS/PPS that go together into csd-0. Start codes as in [H264]. */
object Hevc {
    const val NAL_VPS = 32
    const val NAL_SPS = 33
    const val NAL_PPS = 34

    fun nalType(data: ByteArray, nalOffset: Int) = (data[nalOffset].toInt() shr 1) and 0x3F

    /** VPS, SPS and PPS with 4-byte start codes, one after the other (MediaFormat's csd-0); null if one is missing. */
    fun parameterSets(data: ByteArray, offset: Int, length: Int): ByteArray? {
        val sets = HashMap<Int, ByteArray>()
        for (nal in H264.nalUnits(data, offset, length)) {
            val type = nalType(data, nal[0])
            if (type == NAL_VPS || type == NAL_SPS || type == NAL_PPS) {
                sets[type] = byteArrayOf(0, 0, 0, 1) + data.copyOfRange(nal[0], nal[0] + nal[1])
            }
        }
        val vps = sets[NAL_VPS] ?: return null
        val sps = sets[NAL_SPS] ?: return null
        val pps = sets[NAL_PPS] ?: return null
        return vps + sps + pps
    }
}

/** Just enough Annex B parsing to pull SPS and PPS out of a keyframe. */
object H264 {
    const val NAL_IDR = 5
    const val NAL_SPS = 7
    const val NAL_PPS = 8

    /** (offset, length) of every NAL unit, without its start code. */
    fun nalUnits(data: ByteArray, offset: Int = 0, length: Int = data.size - offset): List<IntArray> {
        val end = offset + length
        val result = ArrayList<IntArray>()
        var start = nextStart(data, offset, end)
        while (start != null) {
            val payload = start[0] + start[1]
            val next = nextStart(data, payload, end)
            val stop = next?.get(0) ?: end
            if (stop > payload) result.add(intArrayOf(payload, stop - payload))
            start = next
        }
        return result
    }

    fun nalType(data: ByteArray, nalOffset: Int) = data[nalOffset].toInt() and 0x1F

    /** SPS and PPS with 4-byte start codes, ready for MediaFormat's csd-0 and csd-1; null if either is missing. */
    fun parameterSets(data: ByteArray, offset: Int, length: Int): Pair<ByteArray, ByteArray>? {
        var sps: ByteArray? = null
        var pps: ByteArray? = null
        for ((nalOffset, nalLength) in nalUnits(data, offset, length).map { it[0] to it[1] }) {
            when (nalType(data, nalOffset)) {
                NAL_SPS -> sps = withStartCode(data, nalOffset, nalLength)
                NAL_PPS -> pps = withStartCode(data, nalOffset, nalLength)
            }
        }
        return if (sps != null && pps != null) sps to pps else null
    }

    private fun withStartCode(data: ByteArray, offset: Int, length: Int) =
        byteArrayOf(0, 0, 0, 1) + data.copyOfRange(offset, offset + length)

    // [index of the first zero, start code length] of the next 00 00 01 / 00 00 00 01 at or after `from`.
    private fun nextStart(data: ByteArray, from: Int, end: Int): IntArray? {
        var i = from
        while (i + 2 < end) {
            if (data[i].toInt() == 0 && data[i + 1].toInt() == 0 && data[i + 2].toInt() == 1) {
                return if (i > from && data[i - 1].toInt() == 0) intArrayOf(i - 1, 4) else intArrayOf(i, 3)
            }
            i++
        }
        return null
    }
}
