package com.phonebridge.domain.models

/** Device identity payload (protocol §2). */
data class Device(
    val deviceId: String,
    val deviceName: String,
    val platform: String,
    val role: String,
    val pubKey: String? = null,
)

/** Trusted device row from `GET /api/devices` (§3.3). */
data class TrustedDevice(
    val deviceId: String,
    val deviceName: String,
    val platform: String,
    val role: String,
    val trustedAt: String?,
    val lastSeenAt: String?,
    val isOnline: Boolean,
)

/** `session.invite` payload (§4.2). */
data class SessionInvite(
    val sid: String,
    val desktopId: String,
    val desktopName: String,
)

/** Connection state of the presence WebSocket. */
enum class WsConnectionState { DISCONNECTED, CONNECTING, CONNECTED }

/** Live statistics shown on the session screen and pushed to the desktop. */
data class StreamStats(
    val fps: Int = 0,
    val rttMs: Long = -1,
    val bitrateKbps: Long = 0,
    val battery: Int = -1,
    val charging: Boolean = false,
    val net: String = "unknown",
    val netRttMs: Long = -1,
    val lostPct: Double = 0.0,
    val width: Int = 0,
    val height: Int = 0,
)

/** Parsed `pb://pair?server=…&code=…&fp=…` payload (§6). */
data class PairQr(
    val server: String,
    val code: String,
    val fp: String?,
) {
    companion object {
        fun parse(text: String): PairQr? {
            val trimmed = text.trim()
            if (!trimmed.startsWith("pb://pair", ignoreCase = true)) return null
            return try {
                val uri = java.net.URI(trimmed)
                val query = uri.rawQuery ?: return null
                val params = query.split('&').mapNotNull { part ->
                    val i = part.indexOf('=')
                    if (i <= 0) null
                    else java.net.URLDecoder.decode(part.substring(0, i), "UTF-8") to
                        java.net.URLDecoder.decode(part.substring(i + 1), "UTF-8")
                }.toMap()
                val server = params["server"] ?: return null
                val code = params["code"] ?: return null
                PairQr(server = server, code = code, fp = params["fp"])
            } catch (e: Exception) {
                null
            }
        }
    }
}
