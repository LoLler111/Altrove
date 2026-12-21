package com.altrove.app.receiver

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaCodecList
import android.media.MediaFormat
import android.os.Build
import android.os.SystemClock
import android.util.Log
import android.view.Surface
import com.altrove.app.protocol.H264
import com.altrove.app.protocol.Hevc
import com.altrove.app.protocol.VideoCodecs
import com.altrove.app.protocol.VideoPacket
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.LinkedBlockingDeque
import java.util.concurrent.TimeUnit

/**
 * Hardware H.264 or HEVC decoding ([videoCodec], as the start said) straight onto a Surface, tuned for latency: low-latency mode where the
 * device has it, every decoded frame shown at once, and when frames pile up only the newest shown.
 *
 * With [lowLatency] ("Riduci la latenza al minimo") the queue is shorter, and while the decoder holds a frame the
 * loop waits on the decoder's output rather than on the network queue, so a decoded frame is shown the moment it
 * comes out instead of up to 5 ms later.
 *
 * With nothing in the decoder and nothing arriving (a still PC screen sends nothing) the thread sleeps on the queue
 * until the next packet wakes it, instead of looking 200 times a second: that was most of what the app cost a
 * phone's battery while the picture stood still.
 *
 * A decoder that breaks while streaming is replaced ([DecoderRecovery]) and the sender asked for an IDR: the picture
 * stops for a moment instead of staying frozen until the stream is started again.
 */
class VideoDecoder(
    private val surface: Surface,
    private val width: Int,
    private val height: Int,
    private val fps: Int,
    private val lowLatency: Boolean = false,
    /** [VideoCodecs.H264] or [VideoCodecs.HEVC]. */
    private val videoCodec: String = VideoCodecs.H264,
    /** The sender's clock seen from here: with it the latency from capture on the PC is measured. */
    private val clock: ClockSync? = null,
    /** Called when the decoder needs a fresh IDR: at start and after an error. */
    private val requestKeyframe: () -> Unit,
) {
    private val queue = LinkedBlockingDeque<VideoPacket>()
    private val maxQueued = if (lowLatency) LOW_LATENCY_MAX_QUEUED else MAX_QUEUED

    // Decoder thread only: frames given to the decoder and not out yet. Some decoders swallow one now and then
    // (it only means a little more polling), so it is a hint, reset with the codec.
    private var inFlight = 0
    // Decoder thread only: when the decoder last gave a frame, or took one (elapsedRealtime).
    private var lastOutputAt = 0L
    @Volatile private var running = true
    private var codec: MediaCodec? = null
    private val thread = Thread(::loop, "Altrove decoder").apply { priority = Thread.MAX_PRIORITY }

    // Counters for the stats message, read and reset once a second.
    @Volatile var renderedFrames = 0
        private set
    @Volatile var droppedFrames = 0
        private set
    @Volatile var decodeMillis = 0.0
        private set

    /** Kept apart from [codec]: asking a decoder just released for its name throws. */
    @Volatile var decoderName: String? = null
        private set

    // Decoder thread only.
    private val recovery = DecoderRecovery()
    // No decoder for the moment: frames are thrown away without asking for an IDR each time the queue fills up.
    @Volatile private var recovering = false

    // ---- Latency: from capture on the PC (the packet's instant, through [clock]) and from arrival here ----

    // Packet instant → System.nanoTime() of its arrival. Written by the network thread, read when the frame is shown.
    private val arrivals = ConcurrentHashMap<Long, Long>()

    private class Latency {
        var count = 0
        var totalUs = 0L
        var totalCount = 0
        var receiverUs = 0L
    }

    private val latencyLock = Any()
    // On screen, from Android's OnFrameRenderedListener; handed to the screen, where that is all there is.
    private var shown = Latency()
    private var released = Latency()

    /** A frame reached the screen ([onScreen]) or was handed to it, at [nanos] (System.nanoTime). */
    private fun countLatency(pts: Long, nanos: Long, onScreen: Boolean) {
        val arrived = (if (onScreen) arrivals.remove(pts) else arrivals[pts]) ?: return
        val captured = clock?.toLocal(pts)
        val nowUs = nanos / 1000
        synchronized(latencyLock) {
            val into = if (onScreen) shown else released
            into.count++
            into.receiverUs += nowUs - arrived / 1000
            // A clock estimate gone wrong (another sender's pongs) gives nonsense: leave it out.
            if (captured != null && nowUs - captured in 0L..5_000_000L) {
                into.totalUs += nowUs - captured
                into.totalCount++
            }
        }
    }

    fun start() = thread.start()

    /** Takes a frame from the network thread. Before the first IDR, and when far behind, frames are dropped. */
    fun submit(packet: VideoPacket) {
        if (recovering) {
            droppedFrames++
            return
        }
        if (arrivals.size > 256) arrivals.clear() // frames dropped on the way never come to the screen
        arrivals[packet.presentationMicros] = System.nanoTime()
        if (queue.size > maxQueued && !packet.isKeyframe) {
            // Far behind: throw the backlog away and wait for the sender's next IDR. The marker tells the
            // decoder thread where the hole is, in stream order: a flag set from here could be undone by a
            // keyframe it took just before the clear, and the frames after the hole would be decoded.
            droppedFrames += queue.size + 1
            queue.clear()
            queue.offer(GAP)
            requestKeyframe()
            return
        }
        queue.offer(packet)
    }

    // Decoder thread only. Every P-frame refers to the frames before it: once one is missing, nothing
    // until the next IDR may reach the decoder, or the picture smears until the screen changes there.
    private var waitingForKeyframe = true

    /** The last second: frames shown and dropped, decode time, and the latency where it could be measured (ms). */
    data class Stats(val frames: Int, val dropped: Int, val decodeMs: Double, val latencyMs: Double?, val receiverMs: Double?)

    fun takeStats(): Stats {
        val (latency, receiver) = synchronized(latencyLock) {
            val from = if (shown.count > 0) shown else released
            shown = Latency()
            released = Latency()
            (if (from.totalCount > 0) from.totalUs / 1000.0 / from.totalCount else null) to
                (if (from.count > 0) from.receiverUs / 1000.0 / from.count else null)
        }
        val result = Stats(renderedFrames, droppedFrames, decodeMillis, latency, receiver)
        renderedFrames = 0
        droppedFrames = 0
        return result
    }

    fun release() {
        running = false
        thread.interrupt()
        thread.join(1000)
    }

    private fun loop() {
        requestKeyframe()
        try {
            while (running) {
                try {
                    decode()
                } catch (e: Exception) {
                    if (!running) break
                    val wait = recovery.failed(SystemClock.elapsedRealtime())
                    Log.w(TAG, "Decoder $decoderName failed, another one in $wait ms${if (recovery.plain) " (plain)" else ""}", e)
                    recovering = true
                    releaseCodec()
                    try {
                        Thread.sleep(wait)
                    } catch (_: InterruptedException) {
                        break
                    }
                    // Nothing from before the failure can be decoded: start over from a fresh IDR.
                    queue.clear()
                    waitingForKeyframe = true
                    recovering = false
                    requestKeyframe()
                }
            }
        } finally {
            releaseCodec()
        }
    }

    private fun releaseCodec() {
        val old = codec ?: return
        codec = null
        decoderName = null
        inFlight = 0
        runCatching { old.stop() }
        runCatching { old.release() }
    }

    /** Decodes until [release]; throws when the decoder breaks. */
    private fun decode() {
        val info = MediaCodec.BufferInfo()
        val queuedAt = HashMap<Long, Long>()
        while (running) {
            // A decoder that swallowed a frame (some do) would keep the loop polling for an output that never comes.
            if (inFlight > 0 && SystemClock.elapsedRealtime() - lastOutputAt > SWALLOWED_AFTER_MS) inFlight = 0
            // Low latency, decoder busy: only peek at the queue, and wait on the decoder's output below instead.
            val waitOnDecoder = lowLatency && codec != null && inFlight > 0
            val packet = try {
                when {
                    waitOnDecoder -> queue.poll()
                    // Nothing to take out of the decoder: sleep until a packet comes (it wakes this at once).
                    inFlight == 0 -> queue.poll(IDLE_WAIT_MS, TimeUnit.MILLISECONDS)
                    else -> queue.poll(5, TimeUnit.MILLISECONDS)
                }
            } catch (e: InterruptedException) {
                return
            }
            if (packet === GAP) {
                waitingForKeyframe = true
            } else if (packet != null) {
                if (waitingForKeyframe) {
                    if (!packet.isKeyframe) {
                        droppedFrames++
                    } else {
                        waitingForKeyframe = false
                    }
                }
                if (!waitingForKeyframe) {
                    if (codec == null) codec = configure(packet) ?: run {
                        waitingForKeyframe = true
                        null
                    }
                    codec?.let { queueInput(it, packet, info, queuedAt) }
                }
            }
            codec?.let { drainOutput(it, info, queuedAt, if (waitOnDecoder && packet == null) OUTPUT_WAIT_US else 0) }
        }
    }

    private val mime = mimeOf(videoCodec)

    /** A decoder ready for [keyframe]; null when that lacks the parameter sets (another one is asked for). Throws when none can be made. */
    private fun configure(keyframe: VideoPacket): MediaCodec? {
        // H.264: SPS in csd-0 and PPS in csd-1. HEVC: VPS, SPS and PPS together in csd-0.
        val csd: List<ByteArray>? = if (videoCodec == VideoCodecs.HEVC) {
            Hevc.parameterSets(keyframe.data, keyframe.offset, keyframe.length)?.let { listOf(it) }
        } else {
            H264.parameterSets(keyframe.data, keyframe.offset, keyframe.length)?.toList()
        }
        if (csd == null) {
            requestKeyframe()
            return null
        }
        val plain = recovery.plain
        val format = MediaFormat.createVideoFormat(mime, width, height).apply {
            csd.forEachIndexed { i, bytes -> setByteBuffer("csd-$i", java.nio.ByteBuffer.wrap(bytes)) }
            setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, width * height)
            if (plain) return@apply
            setInteger(MediaFormat.KEY_PRIORITY, 0) // real time
            setInteger(MediaFormat.KEY_OPERATING_RATE, fps.coerceAtLeast(30))
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
            // Vendor switches for the same thing on older Qualcomm and Exynos firmware; unknown keys are ignored.
            setInteger("vendor.qti-ext-dec-low-latency.enable", 1)
            setInteger("vendor.qti-ext-dec-picture-order.enable", 1)
            setInteger("vendor.rtc-ext-dec-low-latency.enable", 1)
        }
        val name = if (plain) null else pickDecoder(format)
        val codec = if (name != null) MediaCodec.createByCodecName(name) else MediaCodec.createDecoderByType(mime)
        return try {
            codec.configure(format, surface, null, 0)
            // A 90 or 120 fps stream shows at that rate only if Android runs the screen there: many phones keep apps
            // at 60 Hz unless the surface asks for more.
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                runCatching { surface.setFrameRate(fps.toFloat(), Surface.FRAME_RATE_COMPATIBILITY_FIXED_SOURCE) }
            }
            // When each frame really reached the screen (after the compositor), for the latency. Callbacks on the main
            // thread: this one has no Looper. Some devices never call it: then the time it was handed over counts.
            runCatching { codec.setOnFrameRenderedListener({ _, pts, nanos -> countLatency(pts, nanos, onScreen = true) }, null) }
            codec.start()
            inFlight = 0
            decoderName = codec.name
            recovery.started(SystemClock.elapsedRealtime())
            Log.i(TAG, "Decoding $mime ${width}x$height with ${codec.name}${if (lowLatency) " (low latency)" else ""}")
            codec
        } catch (e: Exception) {
            codec.release()
            throw e
        }
    }

    /** A hardware decoder that supports low latency if there is one, else the system's choice. */
    private fun pickDecoder(format: MediaFormat): String? {
        val candidates = MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos.filter { info ->
            !info.isEncoder && info.supportedTypes.any { it.equals(mime, ignoreCase = true) } &&
                (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q || info.isHardwareAccelerated)
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            candidates.firstOrNull { info ->
                info.getCapabilitiesForType(mime)
                    .isFeatureSupported(MediaCodecInfo.CodecCapabilities.FEATURE_LowLatency)
            }?.let { return it.name }
        }
        // Before Android 10 hardware and software decoders look alike: let the system pick (it puts hardware first).
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) candidates.firstOrNull()?.let { return it.name }
        return MediaCodecList(MediaCodecList.REGULAR_CODECS).findDecoderForFormat(format)
    }

    private fun queueInput(codec: MediaCodec, packet: VideoPacket, info: MediaCodec.BufferInfo, queuedAt: HashMap<Long, Long>) {
        // A busy decoder (frames arrive in bursts over Wi-Fi) gets a moment rather than losing the frame:
        // every frame after a lost one would be decoded against a picture it was not made from.
        val deadline = SystemClock.elapsedRealtime() + INPUT_WAIT_MS
        var index = codec.dequeueInputBuffer(5_000)
        while (index < 0) {
            // Decoded frames it still holds can be what keeps its input full.
            drainOutput(codec, info, queuedAt)
            if (!running || SystemClock.elapsedRealtime() > deadline) {
                Log.w(TAG, "Decoder busy for ${INPUT_WAIT_MS} ms: frame dropped, waiting for an IDR")
                lose()
                return
            }
            index = codec.dequeueInputBuffer(5_000)
        }
        val buffer = codec.getInputBuffer(index)
        if (buffer == null || packet.length > buffer.capacity()) {
            codec.queueInputBuffer(index, 0, 0, packet.presentationMicros, 0)
            lose()
            return
        }
        buffer.clear()
        buffer.put(packet.data, packet.offset, packet.length)
        queuedAt[packet.presentationMicros] = SystemClock.elapsedRealtimeNanos()
        if (queuedAt.size > 64) queuedAt.clear()
        codec.queueInputBuffer(index, 0, packet.length, packet.presentationMicros, 0)
        if (inFlight == 0) lastOutputAt = SystemClock.elapsedRealtime()
        inFlight++
    }

    /** A frame never reached the decoder: skip to the next IDR and ask the sender for one now. */
    private fun lose() {
        droppedFrames++
        waitingForKeyframe = true
        requestKeyframe()
    }

    /** [waitUs]: how long to wait for the first decoded frame (0: take only what is ready). */
    private fun drainOutput(codec: MediaCodec, info: MediaCodec.BufferInfo, queuedAt: HashMap<Long, Long>, waitUs: Long = 0) {
        // Show only the newest decoded frame: an older one would only add delay.
        var pending = -1
        var pendingPts = 0L
        var timeout = waitUs
        while (true) {
            val index = codec.dequeueOutputBuffer(info, timeout)
            timeout = 0
            if (index < 0) break
            if (inFlight > 0) inFlight--
            lastOutputAt = SystemClock.elapsedRealtime()
            if (pending >= 0) {
                codec.releaseOutputBuffer(pending, false)
                droppedFrames++
            }
            pending = index
            pendingPts = info.presentationTimeUs
            queuedAt.remove(info.presentationTimeUs)?.let { start ->
                val ms = (SystemClock.elapsedRealtimeNanos() - start) / 1e6
                decodeMillis = if (decodeMillis == 0.0) ms else decodeMillis * 0.9 + ms * 0.1
            }
        }
        if (pending >= 0) {
            codec.releaseOutputBuffer(pending, true)
            renderedFrames++
            countLatency(pendingPts, System.nanoTime(), onScreen = false)
        }
    }

    companion object {
        private const val TAG = "AltroveDecoder"

        fun mimeOf(codec: String): String = if (codec == VideoCodecs.HEVC) MediaFormat.MIMETYPE_VIDEO_HEVC else MediaFormat.MIMETYPE_VIDEO_AVC

        /**
         * The codecs worth announcing in the hello: H.264 always, HEVC only with a hardware decoder (a software one
         * would not keep up with a PC screen). Before Android 10 hardware is told apart by name.
         */
        fun supportedCodecs(): List<String> {
            val hevc = runCatching {
                MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos.any { info ->
                    !info.isEncoder && info.supportedTypes.any { it.equals(MediaFormat.MIMETYPE_VIDEO_HEVC, ignoreCase = true) } &&
                        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) info.isHardwareAccelerated
                        else !info.name.startsWith("OMX.google.", ignoreCase = true) && !info.name.startsWith("c2.android.", ignoreCase = true)
                }
            }.getOrDefault(false)
            return if (hevc) listOf(VideoCodecs.H264, VideoCodecs.HEVC) else listOf(VideoCodecs.H264)
        }
        // About 130 ms at 60 fps, as on the sender side.
        private const val MAX_QUEUED = 8
        // With "Riduci la latenza al minimo": about 50 ms, as on the sender side.
        private const val LOW_LATENCY_MAX_QUEUED = 3
        // Longest wait on the decoder's output before looking at the network queue again: a frame that arrives
        // meanwhile waits at most this long, a decoded one not at all.
        private const val OUTPUT_WAIT_US = 2_000L
        // Sleep on the queue with an empty decoder: any packet ends it at once, so it only bounds how long a stop waits.
        private const val IDLE_WAIT_MS = 250L
        // No output for this long with frames given: the decoder dropped them, stop waiting for them.
        private const val SWALLOWED_AFTER_MS = 500L
        // Longest wait for a free decoder input before the frame counts as lost.
        private const val INPUT_WAIT_MS = 150L
        /** Queue marker: frames were thrown away here. */
        private val GAP = VideoPacket(0, 0, ByteArray(0), 0, 0)
    }
}
