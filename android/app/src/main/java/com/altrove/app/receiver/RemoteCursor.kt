package com.altrove.app.receiver

import com.altrove.app.protocol.Cursor
import com.altrove.app.protocol.CursorShape
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CopyOnWriteArrayList

/**
 * The PC's pointer when this device draws it (feature `cursor`): the shapes the PC sent on this connection and where
 * the pointer is now. Network threads write, the views drawing it read; each change calls the listeners, which only
 * ask for a redraw.
 */
class RemoteCursor {
    /** What to draw now: a shape whose hotspot goes at (x, y) of the picture, from 0 to 1. */
    data class Snapshot(val shape: CursorShape, val x: Double, val y: Double, val scale: Double)

    /** Where to draw a shape in a view showing the whole picture, in the view's pixels. */
    data class Placement(val left: Float, val top: Float, val width: Float, val height: Float, val pixelScale: Float)

    private val shapes = ConcurrentHashMap<Int, CursorShape>()
    private val listeners = CopyOnWriteArrayList<() -> Unit>()

    @Volatile private var enabled = false
    @Volatile private var scale = 1.0
    @Volatile private var streamWidth = 1
    @Volatile private var position: Cursor? = null

    /** Grows when the shapes are thrown away (another connection): views drop the bitmaps they made from them. */
    @Volatile var generation = 0
        private set

    /** A new stream: drawn here if its `start` said `cursor: true`, `cursorScale` picture pixels per shape pixel. */
    fun start(drawn: Boolean, cursorScale: Double?, width: Int) {
        enabled = drawn
        scale = cursorScale?.takeIf { it > 0 } ?: 1.0
        streamWidth = width.coerceAtLeast(1)
        if (!drawn) position = null
        changed()
    }

    /** The stream or the connection ended; shapes stay only with the connection. */
    fun stop(forgetShapes: Boolean) {
        enabled = false
        position = null
        if (forgetShapes) {
            shapes.clear()
            generation++
        }
        changed()
    }

    fun addShape(shape: CursorShape) {
        shapes[shape.id] = shape
        // A position that was waiting for this shape can be drawn now.
        if (position?.shape == shape.id) changed()
    }

    fun move(cursor: Cursor) {
        position = cursor
        changed()
    }

    /** The pointer to draw, or null: not drawn here, hidden by Windows, on another screen of the PC, shape still on its way. */
    fun snapshot(): Snapshot? {
        if (!enabled) return null
        val at = position ?: return null
        if (!at.visible || at.x < 0 || at.x >= 1 || at.y < 0 || at.y >= 1) return null
        val shape = shapes[at.shape] ?: return null
        return Snapshot(shape, at.x, at.y, scale)
    }

    /** Width of the stream the positions refer to, for [placement]. */
    val pictureWidth get() = streamWidth

    fun addListener(listener: () -> Unit) = listeners.add(listener)

    fun removeListener(listener: () -> Unit) = listeners.remove(listener)

    private fun changed() = listeners.forEach { it() }

    companion object {
        /**
         * The shape's rectangle in a view of [viewWidth]×[viewHeight] that shows the whole picture ([pictureWidth] wide):
         * its hotspot on the pointer's position, each shape pixel `cursorScale` picture pixels, so it has the size it
         * has on the PC's screen.
         */
        fun placement(snapshot: Snapshot, viewWidth: Int, viewHeight: Int, pictureWidth: Int): Placement {
            val pixel = (snapshot.scale * viewWidth / pictureWidth.coerceAtLeast(1)).toFloat()
            val shape = snapshot.shape
            return Placement(
                left = (snapshot.x * viewWidth).toFloat() - shape.hotX * pixel,
                top = (snapshot.y * viewHeight).toFloat() - shape.hotY * pixel,
                width = shape.width * pixel,
                height = shape.height * pixel,
                pixelScale = pixel,
            )
        }

        /** Which frame of an animated pointer shows at [timeMs]. */
        fun frameAt(shape: CursorShape, timeMs: Long): Int =
            if (shape.frames <= 1 || shape.frameMs <= 0) 0 else ((timeMs / shape.frameMs) % shape.frames).toInt()
    }
}
