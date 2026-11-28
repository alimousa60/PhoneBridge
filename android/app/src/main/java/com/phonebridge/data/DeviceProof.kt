package com.phonebridge.data

import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

/**
 * Device proof HMAC builder — docs/04-security.md §3.1 / 05-protocol.md §3.2:
 *
 *   hmac = HMAC-SHA256(proofKey, deviceId + "|" + role + "|" + timestamp + "|" + purpose + "|" + (totp ?? ""))
 *
 * Encoded as base64url (no wrap) per the protocol request example. The server
 * decodes it with a tolerant base64url parser (HmacAuthService.TryParseBase64),
 * so padding is accepted. `java.util.Base64` (API 26+, our minSdk) is used
 * instead of `android.util.Base64` so this stays unit-testable on the JVM and
 * produces byte-identical output to `URL_SAFE or NO_WRAP`.
 */
object DeviceProof {

    fun hmac(
        proofKey: ByteArray,
        deviceId: String,
        role: String,
        timestampSeconds: Long,
        purpose: String,
        totp: String? = null,
    ): String {
        val message = "$deviceId|$role|$timestampSeconds|$purpose|${totp ?: ""}"
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(proofKey, "HmacSHA256"))
        val digest = mac.doFinal(message.toByteArray(Charsets.UTF_8))
        return java.util.Base64.getUrlEncoder().encodeToString(digest)
    }

    fun nowSeconds(): Long = System.currentTimeMillis() / 1000
}
