package com.altrove.app

import com.altrove.app.protocol.Cursor
import com.altrove.app.protocol.CursorShape
import com.altrove.app.receiver.RemoteCursor
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test

class RemoteCursorTest {
    private fun shape(id: Int, frames: Int = 1, frameMs: Int = 0) =
        CursorShape(id, 32, 32, 4, 6, frames, frameMs, ByteArray(32 * 32 * 4 * frames))

    @Test
    fun drawsOnlyWhatThePcSaysIsShownHere() {
        val cursor = RemoteCursor()
        cursor.addShape(shape(1))
        cursor.move(Cursor(1, 0.5, 0.5, true))
        assertNull("the start did not ask for it", cursor.snapshot())

        cursor.start(drawn = true, cursorScale = 0.75, width = 1920)
        assertEquals(0.75, cursor.snapshot()!!.scale, 0.0)

        cursor.move(Cursor(1, 0.5, 0.5, false))
        assertNull("hidden by Windows", cursor.snapshot())
        cursor.move(Cursor(1, 1.2, 0.5, true))
        assertNull("on another screen of the PC", cursor.snapshot())
        cursor.move(Cursor(2, 0.5, 0.5, true))
        assertNull("shape still on its way", cursor.snapshot())
        cursor.addShape(shape(2))
        assertNotNull(cursor.snapshot())

        cursor.stop(forgetShapes = true)
        cursor.start(drawn = true, cursorScale = 1.0, width = 1920)
        cursor.move(Cursor(2, 0.5, 0.5, true))
        assertNull("shapes belong to the connection", cursor.snapshot())
    }

    @Test
    fun theHotspotLandsOnThePositionAtThePcSize() {
        // A 2560-wide screen in a 1920 stream (cursorScale 0.75), shown 960 px wide: a shape pixel is 0.375 px.
        val snapshot = RemoteCursor.Snapshot(shape(1), 0.5, 0.25, 0.75)
        val place = RemoteCursor.placement(snapshot, 960, 540, 1920)
        assertEquals(0.375f, place.pixelScale, 1e-6f)
        assertEquals(480f - 4 * 0.375f, place.left, 1e-4f)
        assertEquals(135f - 6 * 0.375f, place.top, 1e-4f)
        assertEquals(12f, place.width, 1e-4f)
    }

    @Test
    fun animatedPointersCycleThroughTheirFrames() {
        val busy = shape(1, frames = 4, frameMs = 50)
        assertEquals(0, RemoteCursor.frameAt(busy, 49))
        assertEquals(1, RemoteCursor.frameAt(busy, 50))
        assertEquals(0, RemoteCursor.frameAt(busy, 200))
        assertEquals(0, RemoteCursor.frameAt(shape(2), 1234))
    }
}
