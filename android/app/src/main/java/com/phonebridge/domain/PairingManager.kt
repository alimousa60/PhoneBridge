package com.phonebridge.domain

import android.util.Base64
import com.phonebridge.data.ApiException
import com.phonebridge.data.ApiService
import com.phonebridge.data.PinCache
import com.phonebridge.data.PrefsRepository
import com.phonebridge.data.SecureStore
import com.phonebridge.data.SignalingClient
import com.phonebridge.data.TlsClientFactory
import kotlinx.coroutines.flow.MutableStateFlow
import org.json.JSONObject

/**
 * Pairing flow (docs/01-architecture.md §4, 05-protocol.md §3.1 + §6).
 *
 * 1. Normalize server URL, pin `fp` from the QR (or TOFU when manual).
 * 2. Generate the interim device proof key (sent as `pubKey`) so the phone can
 *    open its presence WS and receive `pairing.approved`.
 * 3. `POST /api/pairing/join` → Pending state.
 * 4. WS `pairing.approved` → store `d.proofKey` in Keystore-backed SecureStore
 *    (sent exactly once) and mark the device paired.
 */
class PairingManager(
    private val api: ApiService,
    private val prefs: PrefsRepository,
    private val secure: SecureStore,
    private val logger: ActivityLogger,
    private val signaling: SignalingClient,
) {

    sealed class State {
        object Idle : State()
        object Submitting : State()
        data class Pending(val requestId: String) : State()
        object Approved : State()
        data class Rejected(val requestId: String) : State()
        data class Error(val message: String) : State()
    }

    val state = MutableStateFlow<State>(State.Idle)

    /**
     * @param server QR `server` value (https://ip:7443) — wss:// accepted and normalized
     * @param code   6-digit pairing code
     * @param fp     QR certificate fingerprint (null for manual entry → TOFU)
     */
    suspend fun startPairing(server: String, code: String, fp: String?) {
        val normalized = normalizeServer(server) ?: run {
            state.value = State.Error("عنوان الخادم غير صالح")
            return
        }
        if (!code.matches(Regex("^\\d{6}$"))) {
            state.value = State.Error("الكود يجب أن يكون 6 أرقام")
            return
        }
        state.value = State.Submitting
        try {
            // Server + pin first: every subsequent call (join, token, WS) is pinned.
            prefs.setServer(normalized, fp)
            PinCache.fp = fp
            TlsClientFactory.reset()
            api.invalidateToken()

            // Interim proof key = the pubKey sent with the join request, so we can
            // authenticate POST /api/auth/token and receive the approval event.
            val pubKeyB64 = ensureInterimProofKey()

            val resp = api.joinPairing(code, pubKeyB64)
            val requestId = resp.optString("requestId")
            if (requestId.isEmpty()) error("missing requestId")
            state.value = State.Pending(requestId)
            logger.log("pairing_join", "code accepted")
        } catch (e: Exception) {
            state.value = State.Error(errorMessage(e))
            logger.log("pairing_error", restCode(e))
        }
    }

    /** WS `pairing.approved` — `d.proofKey` is delivered exactly once. */
    suspend fun onApproved(d: JSONObject) {
        val proofKeyB64 = d.optString("proofKey").ifEmpty { d.optString("deviceProofKey") }
        if (proofKeyB64.isNotEmpty()) {
            secure.saveProofKey(decodeBase64(proofKeyB64))
        }
        api.invalidateToken()
        prefs.setPaired(true)
        logger.log("pairing_approved", "")
        state.value = State.Approved
        // Presence WS must now renew tokens with the real proof key.
        signaling.stop()
        signaling.start()
    }

    /** WS `pairing.rejected` */
    suspend fun onRejected(d: JSONObject) {
        logger.log("pairing_rejected", "")
        state.value = State.Rejected(d.optString("requestId"))
    }

    fun reset() {
        state.value = State.Idle
    }

    // ---- helpers ----------------------------------------------------------

    private suspend fun ensureInterimProofKey(): String {
        val existing = prefs.pubKey()
        if (existing != null && secure.getProofKey() != null) return existing
        val raw = ByteArray(32).also { java.security.SecureRandom().nextBytes(it) }
        val b64 = Base64.encodeToString(raw, Base64.NO_WRAP)
        secure.saveProofKey(raw)
        prefs.setPubKey(b64)
        return b64
    }

    private fun decodeBase64(value: String): ByteArray {
        val normalized = value.replace('-', '+').replace('_', '/')
        return Base64.decode(normalized, Base64.DEFAULT)
    }

    private fun normalizeServer(server: String): String? {
        var s = server.trim().trimEnd('/')
        s = s.replaceFirst(Regex("^wss://", RegexOption.IGNORE_CASE), "https://")
        s = s.replaceFirst(Regex("^ws://", RegexOption.IGNORE_CASE), "http://")
        if (!s.startsWith("https://", ignoreCase = true)) return null
        return s
    }

    private fun errorMessage(e: Exception): String = when ((e as? ApiException)?.restCode) {
        "pairing_code_not_found" -> "الكود غير موجود أو منتهٍ"
        "pairing_code_used" -> "الكود مستخدم بالفعل"
        "locked_out" -> "مقفل — حاول لاحقاً"
        "rate_limited" -> "محاولات كثيرة — انتظر دقيقة"
        "network_error" -> "تعذر الاتصال بالخادم"
        else -> e.message ?: "فشل الاتصال بالخادم"
    }

    private fun restCode(e: Exception): String =
        (e as? ApiException)?.restCode ?: e.javaClass.simpleName
}
