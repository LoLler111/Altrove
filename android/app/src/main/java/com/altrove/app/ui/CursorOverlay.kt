package com.altrove.app.ui

import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.RectF
import android.os.SystemClock
import android.view.View
import com.altrove.app.protocol.CursorShape
import com.altrove.app.receiver.RemoteCursor
import kotlin.math.abs
import kotlin.math.roundToInt

/**
 * Draws the PC's pointer over the video, with the shape, size and animation it has on the PC. It lays over a view
 * that shows the whole picture (same size and place) and takes no touches: they go to the view under it.
 */
class CursorOverlayView(context: Context, private val cursor: RemoteCursor) : View(context) {
    private val bitmaps = HashMap<Int, Array<Bitmap>>()
    private var generation = -1
    private val paint = Paint()
    private val target = RectF()
    private val redraw: () -> Unit = { postInvalidateOnAnimation() }

    init {
        isClickable = false
        isFocusable = false
        importantForAccessibility = IMPORTANT_FOR_ACCESSIBILITY_NO
    }

    override fun onAttachedToWindow() {
        super.onAttachedToWindow()
        cursor.addListener(redraw)
        invalidate()
    }

    override fun onDetachedFromWindow() {
        cursor.removeListener(redraw)
        super.onDetachedFromWindow()
    }

    override fun onDraw(canvas: Canvas) {
        if (generation != cursor.generation) {
            generation = cursor.generation
            bitmaps.values.forEach { frames -> frames.forEach(Bitmap::recycle) }
            bitmaps.clear()
        }
        val snapshot = cursor.snapshot() ?: return
        val shape = snapshot.shape
        val place = RemoteCursor.placement(snapshot, width, height, cursor.pictureWidth)
        val now = SystemClock.uptimeMillis()
        val frame = RemoteCursor.frameAt(shape, now)
        val bitmap = framesOf(shape)[frame]
        target.set(place.left, place.top, place.left + place.width, place.top + place.height)
        // Crisp at whole multiples (1×, 2×), smoothed in between like Windows scaling a pointer.
        paint.isFilterBitmap = abs(place.pixelScale - place.pixelScale.roundToInt()) > 0.01f
        canvas.drawBitmap(bitmap, null, target, paint)
        if (shape.frames > 1) postInvalidateDelayed(shape.frameMs - now % shape.frameMs)
    }

    private fun framesOf(shape: CursorShape): Array<Bitmap> = bitmaps.getOrPut(shape.id) {
        Array(shape.frames) { frame ->
            Bitmap.createBitmap(shape.argb(frame), shape.width, shape.height, Bitmap.Config.ARGB_8888)
        }
    }
}
