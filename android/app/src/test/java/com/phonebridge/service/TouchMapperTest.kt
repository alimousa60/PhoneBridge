package com.phonebridge.service

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.math.abs

/**
 * Coordinate normalization (docs/05-protocol.md §5.1): the desktop sends x/y in
 * the 0..1 range and the phone maps them onto its own display.
 */
class TouchMapperTest {

    @Test
    fun `unit coordinates map to the full screen`() {
        val (x0, y0) = TouchMapper.toPixels(0.0, 0.0, 1080, 2400)
        assertEquals(0f, x0, 0.001f)
        assertEquals(0f, y0, 0.001f)

        val (x1, y1) = TouchMapper.toPixels(1.0, 1.0, 1080, 2400)
        assertEquals(1080f, x1, 0.001f)
        assertEquals(2400f, y1, 0.001f)
    }

    @Test
    fun `centre maps to the centre of the display`() {
        val (x, y) = TouchMapper.toPixels(0.5, 0.5, 1080, 2400)
        assertEquals(540f, x, 0.001f)
        assertEquals(1200f, y, 0.001f)
    }

    @Test
    fun `scales linearly for any screen size`() {
        for ((w, h) in listOf(720 to 1280, 1080 to 2400, 1440 to 3200, 2560 to 1440)) {
            for (n in listOf(0.0, 0.1, 0.25, 1.0 / 3.0, 0.75, 0.99, 1.0)) {
                val (x, y) = TouchMapper.toPixels(n, n, w, h)
                assertEquals("w=$w n=$n", (n * w).toFloat(), x, 0.5f)
                assertEquals("h=$h n=$n", (n * h).toFloat(), y, 0.5f)
            }
        }
    }

    @Test
    fun `out of range input is clamped to the screen`() {
        val (xNeg, yNeg) = TouchMapper.toPixels(-0.5, -0.25, 1080, 2400)
        assertEquals(0f, xNeg, 0.001f)
        assertEquals(0f, yNeg, 0.001f)

        val (xOver, yOver) = TouchMapper.toPixels(2.0, 1.5, 1080, 2400)
        assertEquals(1080f, xOver, 0.001f)
        assertEquals(2400f, yOver, 0.001f)

        val (xHuge, yHuge) = TouchMapper.toPixels(1e9, -1e9, 1080, 2400)
        assertEquals(1080f, xHuge, 0.001f)
        assertEquals(0f, yHuge, 0.001f)
    }

    @Test
    fun `clamped result is always inside the display`() {
        for (n in listOf(-3.0, -1.0, -0.001, 0.0, 0.5, 1.0, 1.001, 7.0)) {
            val (x, y) = TouchMapper.toPixels(n, n, 1080, 2400)
            assertTrue("x=$x", x in 0f..1080f)
            assertTrue("y=$y", y in 0f..2400f)
        }
    }

    @Test
    fun `scroll starts at the centre and lands where requested`() {
        // A scroll of (0, -400) from the centre should end 400px above it.
        val (x, y) = TouchMapper.scrollEnd(540f, 1200f, 0f, -400f, 1080, 2400)
        assertEquals(540f, x, 0.001f)
        assertEquals(800f, y, 0.001f)
    }

    @Test
    fun `scroll end point is clamped to the screen`() {
        val (xUp, yUp) = TouchMapper.scrollEnd(540f, 1200f, -9999f, -9999f, 1080, 2400)
        assertEquals(0f, xUp, 0.001f)
        assertEquals(0f, yUp, 0.001f)

        val (xDown, yDown) = TouchMapper.scrollEnd(540f, 1200f, 9999f, 9999f, 1080, 2400)
        assertEquals(1080f, xDown, 0.001f)
        assertEquals(2400f, yDown, 0.001f)
    }

    @Test
    fun `zero scroll delta stays at the centre`() {
        val (x, y) = TouchMapper.scrollEnd(540f, 1200f, 0f, 0f, 1080, 2400)
        assertEquals(540f, x, 0.001f)
        assertEquals(1200f, y, 0.001f)
    }

    @Test
    fun `mapping is deterministic`() {
        val a = TouchMapper.toPixels(0.3, 0.7, 1080, 2400)
        val b = TouchMapper.toPixels(0.3, 0.7, 1080, 2400)
        assertTrue(abs(a.first - b.first) < 0.0001f)
        assertTrue(abs(a.second - b.second) < 0.0001f)
    }

    @Test(expected = IllegalArgumentException::class)
    fun `rejects an empty screen`() {
        TouchMapper.toPixels(0.5, 0.5, 0, 0)
    }
}
