package com.phonebridge.data

import android.os.Build
import com.phonebridge.domain.ActivityLogger
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import org.json.JSONObject
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicLong

/**
 * WSS presence/signaling client (docs/05-protocol.md §4).
 *
 * - Connects to `WSS /ws?token=<JWT>` (purpose=presence, 300s life).
 * - Auto-reconnect with exponential backoff; the JWT is renewed *before*
 *   expiry so the next handshake always carries a fresh token (the open
 *   socket itself is governed by heartbeat/idle rules, §3.2).
 * - Emits `ping` every 5s, answers incoming `ping` with `pong`, measures RTT.
 * - Same TLS pinning as REST (ADR-6): a pin mismatch aborts the handshake.
 */
class SignalingClient(
    private val api: ApiService,
    private val prefs: PrefsRepository,
    private val logger: ActivityLogger,
) {

    enum class State { DISCONNECTED, CONNECTING, CONNECTED }

    interface Listener {
        fun onState(state: State) {}
        fun onMessage(msg: JSONObject) {}
        /** Called for WS close codes 4401/4403/4409/4410 (§4.3). */
        fun onProtocolClose(code: Int, reason: String) {}
    }

    var listener: Listener? = null

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
    private var ws: WebSocket? = null
    private var shouldRun = false
    private var reconnectJob: Job? = null
    private var pingJob: Job? = null
    private var tokenJob: Job? = null
    private var backoffMs = 1_000L
    private val lastPingSentAt = AtomicLong(0)

    @Volatile
    var lastRttMs: Long = -1
        private set

    @Volatile
    var state: State = State.DISCONNECTED
        private set

    // ---- lifecycle --------------------------------------------------------

    fun start() {
        if (shouldRun) return
        shouldRun = true
        backoffMs = 1_000
        connect()
    }

    fun stop() {
        shouldRun = false
        reconnectJob?.cancel()
        pingJob?.cancel()
        tokenJob?.cancel()
        ws?.close(1000, "client stop")
        ws = null
        setState(State.DISCONNECTED)
    }

    /** Send a protocol frame (§4.1). Returns false when not connected. */
    fun send(t: String, d: JSONObject? = null, sid: String? = null, to: String? = null): Boolean {
        val socket = ws ?: return false
        val frame = JSONObject()
            .put("t", t)
            .put("from", JSONObject.NULL)
            .put("to", to ?: JSONObject.NULL)
            .put("sid", sid ?: JSONObject.NULL)
            .put("d", d ?: JSONObject())
        return socket.send(frame.toString())
    }

    private fun setState(s: State) {
        if (state == s) return
        state = s
        listener?.onState(s)
    }

    private fun connect() {
        if (!shouldRun) return
        setState(State.CONNECTING)
        scope.launch {
            val token = api.presenceToken()
            if (token == null) {
                if (shouldRun) scheduleReconnect()
                return@launch
            }
            val server = prefs.getServerUrl()?.trimEnd('/')
            if (server == null) {
                setState(State.DISCONNECTED)
                return@launch
            }
            val wsUrl = server.replaceFirst("^https://", "wss://")
                .replaceFirst("^http://", "ws://") + "/ws?token=$token"
            val request = Request.Builder().url(wsUrl).build()
            ws = wsClient().newWebSocket(request, socketListener)
            scheduleTokenRenewal()
        }
    }

    /** Pinned OkHttp client for WS (read timeout disabled — WS is long-lived). */
    private suspend fun wsClient(): OkHttpClient {
        val fp = PinCache.fp
        val base = TlsClientFactory.get(
            pinnedFp = fp,
            onPinFail = { actual -> logger.log("tls_pin_fail", "ws expected=$fp actual=$actual") },
            onTofu = { actual ->
                kotlinx.coroutines.runBlocking { prefs.pinFingerprint(actual) }
                PinCache.fp = actual
                TlsClientFactory.reset()
            },
        )
        return base.newBuilder()
            .readTimeout(0, TimeUnit.MILLISECONDS)
            .pingInterval(20, TimeUnit.SECONDS)
            .build()
    }

    /** Renew the presence JWT before its 300s expiry without dropping the socket. */
    private fun scheduleTokenRenewal() {
        tokenJob?.cancel()
        tokenJob = scope.launch {
            delay(TOKEN_RENEW_AFTER_MS) // 270s < 300s expiry
            if (shouldRun) {
                api.presenceToken(force = true)
                scheduleTokenRenewal()
            }
        }
    }

    private fun scheduleReconnect() {
        if (!shouldRun) return
        reconnectJob?.cancel()
        reconnectJob = scope.launch {
            delay(backoffMs)
            backoffMs = (backoffMs * 2).coerceAtMost(15_000)
            connect()
        }
    }

    private fun startHeartbeat() {
        pingJob?.cancel()
        pingJob = scope.launch {
            while (isActive && shouldRun) {
                val ts = System.currentTimeMillis()
                lastPingSentAt.set(ts)
                send("ping", JSONObject().put("ts", ts))
                delay(5_000)
            }
        }
    }

    // ---- socket -----------------------------------------------------------

    private val socketListener = object : WebSocketListener() {
        override fun onOpen(webSocket: WebSocket, response: Response) {
            backoffMs = 1_000
            setState(State.CONNECTED)
            // First message carries the protocol version tag (§9).
            send(
                "hello",
                JSONObject()
                    .put("role", "phone")
                    .put("deviceName", Build.MODEL ?: "Android")
                    .put("serverTime", System.currentTimeMillis() / 1000)
                    .put("protocol", PROTOCOL_VERSION)
            )
            startHeartbeat()
        }

        override fun onMessage(webSocket: WebSocket, text: String) {
            val msg = try {
                JSONObject(text)
            } catch (e: Exception) {
                return
            }
            when (msg.optString("t")) {
                "ping" -> send("pong", msg.optJSONObject("d") ?: JSONObject())
                "pong" -> {
                    val sent = lastPingSentAt.get()
                    val echoed = msg.optJSONObject("d")?.optLong("ts", 0L) ?: 0L
                    if (echoed > 0 && echoed == sent) {
                        lastRttMs = System.currentTimeMillis() - echoed
                    }
                }
            }
            listener?.onMessage(msg)
        }

        override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
            webSocket.close(code, reason)
        }

        override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
            setState(State.DISCONNECTED)
            pingJob?.cancel()
            if (code in PROTOCOL_CLOSE_CODES) {
                listener?.onProtocolClose(code, reason)
            }
            if (shouldRun) scheduleReconnect()
        }

        override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
            setState(State.DISCONNECTED)
            pingJob?.cancel()
            val code = response?.code
            if (code != null && code in PROTOCOL_CLOSE_CODES) {
                listener?.onProtocolClose(code, t.message ?: "")
            }
            logger.log("ws_error", t.javaClass.simpleName)
            if (shouldRun) scheduleReconnect()
        }
    }

    companion object {
        const val PROTOCOL_VERSION = 1
        val PROTOCOL_CLOSE_CODES = setOf(4401, 4403, 4409, 4410)
        private const val TOKEN_RENEW_AFTER_MS = 270_000L
    }
}
