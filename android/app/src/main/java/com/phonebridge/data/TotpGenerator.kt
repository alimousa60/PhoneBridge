package com.phonebridge.data

import java.nio.ByteBuffer
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec
import kotlin.math.pow

/**
 * RFC-6238 TOTP — HMAC-SHA1, 6 digits, 30 second period (Google Authenticator compatible).
 */
object TotpGenerator {

    const val DIGITS = 6
    const val PERIOD_SECONDS = 30

    /** Generates the current TOTP code for a Base32 (RFC 4648) secret. */
    fun generate(secretBase32: String, timeMs: Long = System.currentTimeMillis()): String {
        val key = Base32.decode(secretBase32)
        val counter = timeMs / 1000 / PERIOD_SECONDS
        return hotp(key, counter)
    }

    /** Seconds remaining in the current period (1..30). */
    fun secondsRemaining(timeMs: Long = System.currentTimeMillis()): Int {
        val elapsed = (timeMs / 1000) % PERIOD_SECONDS
        return (PERIOD_SECONDS - elapsed).toInt()
    }

    /** Progress 0..1 through the current period (for the 30s ring). */
    fun progress(timeMs: Long = System.currentTimeMillis()): Float {
        val elapsed = (timeMs / 1000) % PERIOD_SECONDS
        return elapsed.toFloat() / PERIOD_SECONDS
    }

    private fun hotp(key: ByteArray, counter: Long): String {
        val mac = Mac.getInstance("HmacSHA1")
        mac.init(SecretKeySpec(key, "HmacSHA1"))
        val data = ByteBuffer.allocate(8).putLong(counter).array()
        val hash = mac.doFinal(data)
        val offset = (hash[hash.size - 1].toInt() and 0x0F)
        val binary =
            ((hash[offset].toInt() and 0x7F) shl 24) or
                ((hash[offset + 1].toInt() and 0xFF) shl 16) or
                ((hash[offset + 2].toInt() and 0xFF) shl 8) or
                (hash[offset + 3].toInt() and 0xFF)
        return (binary % 10.0.pow(DIGITS).toInt()).toString().padStart(DIGITS, '0')
    }
}

/** Minimal RFC 4648 Base32 decoder (A-Z2-7, with padding). */
object Base32 {
    private const val ALPHABET = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567"

    fun decode(input: String): ByteArray {
        val clean = input.trim().trimEnd('=').uppercase()
        var buffer = 0
        var bitsLeft = 0
        val out = ArrayList<Byte>(clean.length * 5 / 8)
        for (c in clean) {
            val idx = ALPHABET.indexOf(c)
            require(idx >= 0) { "Invalid Base32 character: $c" }
            buffer = (buffer shl 5) or idx
            bitsLeft += 5
            if (bitsLeft >= 8) {
                bitsLeft -= 8
                out.add(((buffer shr bitsLeft) and 0xFF).toByte())
            }
        }
        return out.toByteArray()
    }
}
