package com.altrove.app

import com.altrove.app.receiver.AudioPlayer
import com.altrove.app.receiver.DecoderRecovery
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class DecoderRecoveryTest {
    @Test
    fun failuresInARowWaitLongerAndDropTheLowLatencyExtras() {
        val recovery = DecoderRecovery()
        assertEquals(50, recovery.failed(0))
        assertFalse(recovery.plain)
        recovery.started(100)
        assertEquals(250, recovery.failed(200))
        assertTrue(recovery.plain)
        assertEquals(500, recovery.failed(700))
        assertEquals(1_000, recovery.failed(1_700))
        assertEquals(2_000, recovery.failed(3_700))
        assertEquals(2_000, recovery.failed(5_700))
    }

    @Test
    fun aFailureAfterADecoderThatWorkedCountsAsTheFirst() {
        val recovery = DecoderRecovery()
        for (i in 0 until 5) {
            val start = i * 60_000L
            recovery.started(start)
            assertEquals(50, recovery.failed(start + 30_000))
            assertFalse(recovery.plain)
        }
    }

    @Test
    fun plainStaysUntilTheEndOfTheStream() {
        val recovery = DecoderRecovery()
        recovery.failed(0)
        recovery.failed(100)
        recovery.started(200)
        recovery.failed(60_000)
        assertTrue(recovery.plain)
    }

    @Test
    fun soundWaitingSurvivesTheWrapOfTheAudioCounter() {
        assertEquals(480, AudioPlayer.queuedFrames(10_480, 10_000))
        // 2^31 frames: Android's head turns negative.
        val written = (1L shl 31) + 480
        assertEquals(480, AudioPlayer.queuedFrames(written, Int.MIN_VALUE))
        // 2^32: it starts again from zero.
        assertEquals(480, AudioPlayer.queuedFrames((1L shl 32) + 580, 100))
    }
}
