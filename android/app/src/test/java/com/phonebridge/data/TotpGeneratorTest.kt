package com.phonebridge.data

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * RFC 6238 test vectors (SHA1, 30 s step) reduced to the 6 digits this app and
 * the server (`server/SignalServer/Services/TotpService.cs`) both emit:
 * the 6-digit code is the 8-digit RFC value modulo 10^6.
 *
 * Expected values were cross-checked against an independent HMAC-SHA1
 * implementation, not against this class.
 */
class TotpGeneratorTest {

    private val rfcSecret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ" // ASCII "12345678901234567890"

    @Test
    fun `rfc 6238 sha1 vectors`() {
        val vectors = mapOf(
            59L to "287082",
            1_111_111_109L to "081804",
            1_111_111_111L to "050471",
            1_234_567_890L to "005924",
            2_000_000_000L to "279037",
            20_000_000_000L to "353130",
        )
        for ((seconds, expected) in vectors) {
            assertEquals(
                "T=$seconds",
                expected,
                TotpGenerator.generate(rfcSecret, seconds * 1000),
            )
        }
    }

    @Test
    fun `code is always six zero-padded digits`() {
        for (t in 0L..120L) {
            val code = TotpGenerator.generate(rfcSecret, t * 1000)
            assertEquals("T=$t", 6, code.length)
            assertTrue("T=$t -> $code", code.all { it in '0'..'9' })
        }
    }

    @Test
    fun `code changes at the 30 second boundary`() {
        val atBoundary = TotpGenerator.generate(rfcSecret, 59_000)
        val nextStep = TotpGenerator.generate(rfcSecret, 60_000)
        assertTrue(atBoundary != nextStep)
    }

    @Test
    fun `seconds remaining stays within the period`() {
        for (t in 0L..120L) {
            val remaining = TotpGenerator.secondsRemaining(t * 1000)
            assertTrue("T=$t -> $remaining", remaining in 1..TotpGenerator.PERIOD_SECONDS)
        }
        assertEquals(TotpGenerator.PERIOD_SECONDS, TotpGenerator.secondsRemaining(0L))
        assertEquals(1, TotpGenerator.secondsRemaining(29_000))
        assertEquals(TotpGenerator.PERIOD_SECONDS, TotpGenerator.secondsRemaining(30_000))
    }

    @Test
    fun `progress stays within unit range and advances with time`() {
        assertEquals(0f, TotpGenerator.progress(0L), 0.0001f)
        assertEquals(0.5f, TotpGenerator.progress(15_000L), 0.0001f)
        for (t in 0L..120L) {
            val p = TotpGenerator.progress(t * 1000)
            assertTrue("T=$t -> $p", p in 0f..1f)
        }
    }

    @Test
    fun `base32 decodes the rfc secret to 20 bytes`() {
        val key = Base32.decode(rfcSecret)
        assertEquals(20, key.size)
        // "12345678901234567890" in ASCII.
        assertEquals("12345678901234567890", String(key, Charsets.US_ASCII))
    }

    @Test
    fun `base32 accepts padding and lowercase`() {
        val upper = Base32.decode("MFRGGZDFMZTWQ2LK")
        val tolerant = Base32.decode("mfrggzdfmztwq2lk==")
        assertTrue(upper.contentEquals(tolerant))
    }

    @Test(expected = IllegalArgumentException::class)
    fun `base32 rejects invalid characters`() {
        Base32.decode("NOT A SECRET!")
    }
}
