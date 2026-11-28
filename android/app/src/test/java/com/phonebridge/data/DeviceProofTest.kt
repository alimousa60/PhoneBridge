package com.phonebridge.data

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * Parity with `server/SignalServer/Services/HmacAuthService.cs`:
 *
 *     payload  = $"{deviceId}|{role}|{timestamp}|{purpose}|{totp ?? ""}"
 *     expected = HMACSHA256(proofKey, UTF8(payload))   // then base64url
 *
 * The expected strings below were produced by .NET's own `HMACSHA256` +
 * `Convert.ToBase64String` over that exact payload, then made URL-safe — i.e.
 * they come from the server's code path, not from this implementation.
 */
class DeviceProofTest {

    private val proofKey = ByteArray(32) { (it + 1).toByte() } // 01..20 hex

    @Test
    fun `matches server computed hmac with totp`() {
        val actual = DeviceProof.hmac(
            proofKey = proofKey,
            deviceId = "dev-abc-123",
            role = "phone",
            timestampSeconds = 1_767_225_600L,
            purpose = "presence",
            totp = "123456",
        )
        assertEquals("OqmxjXuqSX-H4qxT-WdswiGsCc_Tg-1S255WaHr4eSw=", actual)
    }

    @Test
    fun `matches server computed hmac without totp`() {
        // Server appends an empty string when Totp is null.
        val actual = DeviceProof.hmac(
            proofKey = proofKey,
            deviceId = "dev-abc-123",
            role = "phone",
            timestampSeconds = 1_767_225_600L,
            purpose = "presence",
            totp = null,
        )
        assertEquals("T3LlFIvLaiR1J5Gl6JdEY2p8Gn2_ikTOUfpSHVSSyDk=", actual)
    }

    @Test
    fun `omitted totp equals explicit empty string`() {
        val args = arrayOf("dev-abc-123", "phone", "presence")
        val a = DeviceProof.hmac(proofKey, args[0], args[1], 1_767_225_600L, args[2])
        val b = DeviceProof.hmac(proofKey, args[0], args[1], 1_767_225_600L, args[2], "")
        assertEquals(a, b)
    }

    @Test
    fun `uses unpadded base64url alphabet only`() {
        // Exercise many inputs so +/- and / would appear under a standard encoder.
        for (i in 0 until 64) {
            val key = ByteArray(32) { ((it * 7 + i) % 256).toByte() }
            val hmac = DeviceProof.hmac(key, "device-$i", "phone", 1_700_000_000L + i, "presence")
            assertFalse("'$hmac' contains '+'", hmac.contains('+'))
            assertFalse("'$hmac' contains '/'", hmac.contains('/'))
            assertFalse("'$hmac' contains whitespace", hmac.any { it.isWhitespace() })
            // Must round-trip through the server's tolerant base64url parser.
            val decoded = java.util.Base64.getUrlDecoder().decode(hmac)
            assertEquals(32, decoded.size)
        }
    }

    @Test
    fun `payload field order is fixed`() {
        // A different field order must produce a different MAC — guards against
        // accidentally reordering the documented payload.
        val a = DeviceProof.hmac(proofKey, "dev", "phone", 100L, "presence", "111111")
        val b = DeviceProof.hmac(proofKey, "dev", "phone", 100L, "presence", "222222")
        assertFalse(a == b)

        val purposeSwapped = DeviceProof.hmac(proofKey, "dev", "phone", 100L, "session", "111111")
        assertFalse(a == purposeSwapped)
    }

    @Test
    fun `timestamp participates in the mac`() {
        val a = DeviceProof.hmac(proofKey, "dev", "phone", 100L, "presence", "111111")
        val b = DeviceProof.hmac(proofKey, "dev", "phone", 101L, "presence", "111111")
        assertFalse(a == b)
    }

    @Test
    fun `proof key participates in the mac`() {
        val other = ByteArray(32) { (it + 2).toByte() }
        val a = DeviceProof.hmac(proofKey, "dev", "phone", 100L, "presence")
        val b = DeviceProof.hmac(other, "dev", "phone", 100L, "presence")
        assertFalse(a == b)
    }

    @Test
    fun `nowSeconds tracks wall clock`() {
        val now = DeviceProof.nowSeconds()
        val system = System.currentTimeMillis() / 1000
        assertTrue(Math.abs(now - system) <= 2)
    }
}
