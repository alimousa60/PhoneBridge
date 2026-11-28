package com.phonebridge.service

/**
 * Normalized (0..1) protocol coordinates → screen pixels
 * (docs/05-protocol.md §5.1 `touch` / `scroll`).
 *
 * Pure math with no Android dependencies so the mapping can be unit-tested
 * without an emulator. [ControlAccessibilityService] delegates here.
 */
object TouchMapper {

    /** Maps [nx],[ny] (0..1, as sent by the desktop) into a [widthPx]×[heightPx] screen. */
    fun toPixels(nx: Double, ny: Double, widthPx: Int, heightPx: Int): Pair<Float, Float> {
        require(widthPx > 0 && heightPx > 0) { "screen must be non-empty" }
        val x = (nx.toFloat() * widthPx).coerceIn(0f, widthPx.toFloat())
        val y = (ny.toFloat() * heightPx).coerceIn(0f, heightPx.toFloat())
        return x to y
    }

    /**
     * Resolves a `scroll` gesture: [dx],[dy] are applied from the screen centre
     * ([cx],[cy]) and the landing point is clamped inside the screen.
     * @return the end point of the stroke.
     */
    fun scrollEnd(
        cx: Float,
        cy: Float,
        dx: Float,
        dy: Float,
        widthPx: Int,
        heightPx: Int,
    ): Pair<Float, Float> {
        val x = (cx + dx).coerceIn(0f, widthPx.toFloat())
        val y = (cy + dy).coerceIn(0f, heightPx.toFloat())
        return x to y
    }
}
