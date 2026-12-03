package com.altrove.app

import com.altrove.app.receiver.ClockSync
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class ClockSyncTest {
    @Test
    fun nothing_to_go_by_before_the_first_pong() {
        assertNull(ClockSync().toLocal(1_000))
    }

    @Test
    fun the_sender_time_is_halfway_through_the_round_trip() {
        val clock = ClockSync()
        // The sender's clock is 1 000 000 µs ahead; 2 ms out, 2 ms back.
        clock.add(sentUs = 10_000, senderUs = 1_012_000, receivedUs = 14_000)
        assertEquals(1_000_000L, clock.offsetUs)
        assertEquals(50_000L, clock.toLocal(1_050_000))
    }

    @Test
    fun the_shortest_round_trip_wins_and_old_samples_drop_out() {
        val clock = ClockSync(window = 3)
        // Fast and symmetric: right.
        clock.add(0, 1_000_000 + 1_000, 2_000)
        // The pong waited 40 ms behind video frames: a longer round trip, and an offset 20 ms off.
        clock.add(100_000, 1_000_000 + 101_000, 142_000)
        assertEquals(1_000_000L, clock.offsetUs)
        assertEquals(2_000L, clock.bestRoundTripUs)
        clock.add(200_000, 1_000_000 + 201_000, 210_000)
        clock.add(300_000, 1_000_000 + 301_000, 310_000)
        // The 2 ms sample is gone; of the rest the 10 ms ones win (5 ms out, 5 back, but stamped after 1 ms: 4 ms off).
        assertEquals(10_000L, clock.bestRoundTripUs)
        assertEquals(1_000_000L - 4_000, clock.offsetUs)
    }

    @Test
    fun reset_forgets_the_sender() {
        val clock = ClockSync()
        clock.add(0, 5_000, 1_000)
        clock.reset()
        assertNull(clock.offsetUs)
    }
}
