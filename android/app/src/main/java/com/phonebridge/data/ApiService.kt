package com.phonebridge.data

import com.phonebridge.domain.ActivityLogger
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import org.json.JSONArray
import org.json.JSONObject
import java.io.IOException
import java.util.concurrent.TimeUnit

class ApiException(val httpCode: Int, val restCode: String, message: String) :
    Exception(message)

/**
 * REST client (docs/05-protocol.md §3). All calls run on Dispatchers.IO,
 * TLS pinning applied via [TlsClientFactory], HMAC auth per §3.2.
 */
class ApiService(
    private val prefs: PrefsRepository,
    private val secure: SecureStore,
    private val logger: ActivityLogger,
) {

    private val jsonMedia = "application/json; charset=utf-8".toMediaType()

    // ---- token cache (presence) ------------------------------------------

    @Volatile
    private var cachedToken: String? = null

    @Volatile
    private var cachedTokenExpiresAt = 0L

    suspend fun presenceToken(force: Boolean = false): String? {
        val now = System.currentTimeMillis()
        if (!force && cachedToken != null && now < cachedTokenExpiresAt - 30_000) {
            return cachedToken
        }
        return try {
            val resp = postUnauthenticated(
                path = "/api/auth/token",
                body = tokenBody(purpose = "presence", totp = null),
            )
            val token = resp.getString("accessToken")
            val expiresIn = resp.optLong("expiresIn", 300)
            cachedToken = token
            cachedTokenExpiresAt = now + expiresIn * 1000
            token
        } catch (e: Exception) {
            cachedToken?.takeIf { now < cachedTokenExpiresAt } // stale fallback
        }
    }

    fun invalidateToken() {
        cachedToken = null
        cachedTokenExpiresAt = 0
    }

    private suspend fun tokenBody(purpose: String, totp: String?): JSONObject {
        val deviceId = prefs.deviceId()
        val proofKey = secure.getProofKey() ?: error("not paired")
        val ts = DeviceProof.nowSeconds()
        val hmac = DeviceProof.hmac(proofKey, deviceId, "phone", ts, purpose, totp)
        return JSONObject()
            .put("deviceId", deviceId)
            .put("role", "phone")
            .put("timestamp", ts)
            .put("hmac", hmac)
            .put("purpose", purpose)
            .apply { if (totp != null) put("totp", totp) }
    }

    // ---- pairing ----------------------------------------------------------

    suspend fun joinPairing(code: String, pubKeyBase64: String): JSONObject {
        val deviceId = prefs.deviceId()
        val device = JSONObject()
            .put("deviceId", deviceId)
            .put("deviceName", prefs.deviceName())
            .put("platform", "android")
            .put("role", "phone")
            .put("pubKey", pubKeyBase64)
        val body = JSONObject().put("code", code).put("device", device)
        return postUnauthenticated("/api/pairing/join", body)
    }

    // ---- devices ----------------------------------------------------------

    suspend fun listDevices(): JSONArray {
        val resp = request { base -> Request.Builder().url(base + "/api/devices").get() }
        return JSONArray(resp)
    }

    suspend fun revokeDevice(deviceId: String) {
        request { base ->
            Request.Builder().url(base + "/api/devices/$deviceId").delete()
        }
    }

    // ---- MFA / TOTP -------------------------------------------------------

    suspend fun mfaSetup(): JSONObject {
        val resp = request { base -> Request.Builder().url(base + "/api/mfa/setup").post("{}".toRequestBody(jsonMedia)) }
        return JSONObject(resp)
    }

    suspend fun mfaEnable(code: String): JSONObject {
        val body = JSONObject().put("code", code)
        val resp = request { base ->
            Request.Builder().url(base + "/api/mfa/enable").post(body.toString().toRequestBody(jsonMedia))
        }
        return JSONObject(resp)
    }

    suspend fun mfaDisable(code: String): JSONObject {
        val body = JSONObject().put("code", code)
        val resp = request { base ->
            Request.Builder().url(base + "/api/mfa/disable").post(body.toString().toRequestBody(jsonMedia))
        }
        return JSONObject(resp)
    }

    // ---- network RTT probe (for stats.netRttMs) ---------------------------

    suspend fun measureRttMs(): Long? = withContext(Dispatchers.IO) {
        val server = prefs.getServerUrl() ?: return@withContext null
        val client = client()
        val start = System.nanoTime()
        val req = Request.Builder().url(server + "/").head().build()
        try {
            client.newCall(req).execute().use {
                if (it.isSuccessful || it.code in 400..599) {
                    (TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - start))
                } else null
            }
        } catch (e: IOException) {
            null
        }
    }

    // ---- plumbing ---------------------------------------------------------

    private suspend fun postUnauthenticated(path: String, body: JSONObject): JSONObject {
        val resp = request(authenticated = false) { base ->
            Request.Builder()
                .url(base + path)
                .post(body.toString().toRequestBody(jsonMedia))
        }
        return JSONObject(resp)
    }

    private suspend fun request(
        authenticated: Boolean = true,
        build: (String) -> Request.Builder,
    ): String {
        val server = prefs.getServerUrl()?.trimEnd('/')
            ?: throw ApiException(0, "no_server", "Server not set")
        val builder = build(server)
        if (authenticated) {
            val token = presenceToken()
                ?: throw ApiException(401, "unauthorized", "No token")
            builder.header("Authorization", "Bearer $token")
        }
        return execute(builder.build())
    }

    private suspend fun execute(request: Request): String = withContext(Dispatchers.IO) {
        val client = client()
        try {
            client.newCall(request).execute().use { resp ->
                val body = resp.body?.string() ?: ""
                if (!resp.isSuccessful) {
                    val restCode = try {
                        JSONObject(body).getJSONObject("error").getString("code")
                    } catch (e: Exception) {
                        "http_${resp.code}"
                    }
                    val message = try {
                        JSONObject(body).getJSONObject("error").optString("message", restCode)
                    } catch (e: Exception) {
                        restCode
                    }
                    if (resp.code == 401 || restCode == "hmac_failed" || restCode == "totp_invalid") {
                        invalidateToken()
                    }
                    logger.log("rest_error", "$restCode (${resp.code})")
                    throw ApiException(resp.code, restCode, message)
                }
                body
            }
        } catch (e: ApiException) {
            throw e
        } catch (e: Exception) {
            logger.log("rest_error", "network: ${e.javaClass.simpleName}")
            throw ApiException(0, "network_error", e.message ?: "network error")
        }
    }

    private fun client(): OkHttpClient {
        val fp = PinCache.fp
        return TlsClientFactory.get(
            pinnedFp = fp,
            onPinFail = { actual -> logger.log("tls_pin_fail", "expected=$fp actual=$actual") },
            onTofu = { actual ->
                // TOFU — pin after first successful validation of this server.
                kotlinx.coroutines.runBlocking { prefs.pinFingerprint(actual) }
                PinCache.fp = actual
                TlsClientFactory.reset()
            },
        )
    }
}
