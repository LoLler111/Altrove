package com.altrove.app.receiver

/**
 * The sender's clock seen from here, for the latency: each ping this device sends comes back as a pong with the
 * sender's time ([com.altrove.app.protocol.Pong.now]). As in NTP the sender's time is taken to be halfway through
 * the round trip; of the latest samples the one with the shortest round trip wins, since its error is at most half
 * of it and queues on the way (video frames ahead of the pong) only make it longer. Old samples drop out, so the
 * slow drift between the two clocks does not build up. All times in microseconds; thread safe.
 */
class ClockSync(private val window: Int = 30) {
    private class Sample(val roundTripUs: Long, val offsetUs: Long)

    private val samples = ArrayDeque<Sample>()

    /** A ping sent at [sentUs] and answered at [receivedUs] (this clock) carried [senderUs] (the sender's). */
    @Synchronized
    fun add(sentUs: Long, senderUs: Long, receivedUs: Long) {
        val roundTrip = receivedUs - sentUs
        if (roundTrip < 0) return
        samples.addLast(Sample(roundTrip, senderUs - (sentUs + receivedUs) / 2))
        while (samples.size > window) samples.removeFirst()
    }

    /** Sender's clock minus this one, null before the first pong with a time. */
    val offsetUs: Long?
        @Synchronized get() = samples.minByOrNull { it.roundTripUs }?.offsetUs

    /** The shortest round trip among the samples: the offset is right within half of it. */
    val bestRoundTripUs: Long?
        @Synchronized get() = samples.minOfOrNull { it.roundTripUs }

    /** An instant of the sender's clock on this one, or null while there is nothing to go by. */
    fun toLocal(senderUs: Long): Long? = offsetUs?.let { senderUs - it }

    @Synchronized
    fun reset() = samples.clear()
}
