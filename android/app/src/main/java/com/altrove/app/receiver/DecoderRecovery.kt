package com.altrove.app.receiver

/**
 * What to do when the video decoder breaks (Android took it back for another app, a frame it could not digest, a
 * firmware bug): how long to wait before making a new one, and whether to make it without the low-latency extras.
 * Failures one after the other wait longer and longer; one after a decoder that worked for a while counts as the first.
 * Times in milliseconds of any steady clock; decoder thread only.
 */
class DecoderRecovery {
    private var failures = 0
    private var startedAt: Long? = null

    /** The low-latency settings and decoder failed twice in a row: the system's own choice, with nothing special. */
    val plain: Boolean get() = failures >= FAILURES_BEFORE_PLAIN

    /** A new decoder started. */
    fun started(now: Long) {
        startedAt = now
    }

    /** The decoder broke, or could not be made: how long to wait before the next one. */
    fun failed(now: Long): Long {
        val since = startedAt
        startedAt = null
        // Plain stays plain until the end of the stream: the special one already proved it breaks on this device.
        if (since != null && now - since >= WORKED_MS && !plain) failures = 0
        failures++
        return WAITS_MS[(failures - 1).coerceAtMost(WAITS_MS.size - 1)]
    }

    companion object {
        const val FAILURES_BEFORE_PLAIN = 2
        const val WORKED_MS = 10_000L
        private val WAITS_MS = longArrayOf(50, 250, 500, 1_000, 2_000)
    }
}
