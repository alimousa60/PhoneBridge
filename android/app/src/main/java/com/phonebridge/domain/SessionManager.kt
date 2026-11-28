package com.phonebridge.domain

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.media.projection.MediaProjection
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.Uri
import android.os.BatteryManager
import com.phonebridge.data.ApiService
import com.phonebridge.data.PrefsRepository
import com.phonebridge.data.SecureStore
import com.phonebridge.data.SignalingClient
import com.phonebridge.domain.models.SessionInvite
import com.phonebridge.domain.models.StreamStats
import com.phonebridge.service.ControlAccessibilityService
import com.phonebridge.service.RtcPeer
import com.phonebridge.service.ScreenCaptureService
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import org.json.JSONObject
import org.webrtc.EglBase

/**
 * Orchestrates the presence WS, session lifecycle, WebRTC signaling relay,
 * P2P control/clipboard/file messages and 1s stats push.
 * (docs/05-protocol.md §4 + §5, 01-architecture.md §5)
 */
class SessionManager(
    private val signaling: SignalingClient,
    private val api: ApiService,
    private val prefs: PrefsRepository,
    private val secure: SecureStore,
    private val logger: ActivityLogger,
    private val appContext: Context,
) {

    sealed class CastState {
        object Idle : CastState()
        object Starting : CastState()
        data class Active(val sid: String) : CastState()
    }

    lateinit var pairing: PairingManager

    // ---- observable state -------------------------------------------------

    val invite = MutableStateFlow<SessionInvite?>(null)
    val castState = MutableStateFlow<CastState>(CastState.Idle)
    val wsState = MutableStateFlow(SignalingClient.State.DISCONNECTED)
    val stats = MutableStateFlow<StreamStats?>(null)
    /** One-shot Arabic messages for snackbar/toast UI. */
    val notice = MutableSharedFlow<String>(extraBufferCapacity = 16)
    /** Clipboard text pushed from the desktop. */
    val clipboardReceived = MutableSharedFlow<String>(extraBufferCapacity = 4)
    /** File transfer lifecycle events. */
    val fileEvents = MutableSharedFlow<FileTransfer.Event>(extraBufferCapacity = 8)

    // ---- internals --------------------------------------------------------

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
    private var activeSid: String? = null
    private var desktopId: String? = null
    private var sessionActive = false
    private var projectionReady = false

    /** System screen-capture consent result, consumed by `ScreenCapturerAndroid`. */
    private var projectionData: android.content.Intent? = null
    private var service: ScreenCaptureService? = null
    private var rtc: RtcPeer? = null
    private var eglBase: EglBase? = null
    private var statsJob: Job? = null
    private var captureWidth = 0
    private var captureHeight = 0

    @Volatile
    private var httpRttMs: Long = -1

    val signalingListener = object : SignalingClient.Listener {
        override fun onState(state: SignalingClient.State) {
            wsState.value = state
        }

        override fun onMessage(msg: JSONObject) {
            handleServerMessage(msg)
        }

        override fun onProtocolClose(code: Int, reason: String) {
            when (code) {
                4403 -> unpair("device_not_trusted")
                4401 -> api.invalidateToken() // reconnect fetches a fresh JWT
                4410 -> stopSession("session_gone")
            }
        }
    }

    // ---- presence ---------------------------------------------------------

    fun startPresence() {
        signaling.start()
    }

    // ---- inbound WS routing ----------------------------------------------

    private fun handleServerMessage(msg: JSONObject) {
        val t = msg.optString("t")
        val d = msg.optJSONObject("d") ?: JSONObject()
        when (t) {
            "pairing.approved" -> scope.launch { pairing.onApproved(d) }
            "pairing.rejected" -> scope.launch { pairing.onRejected(d) }

            "session.invite" -> {
                val sid = d.optString("sid")
                val desktop = d.optString("desktopId")
                if (sid.isEmpty() || desktop.isEmpty()) return
                if (castState.value !is CastState.Idle || invite.value != null) {
                    // Busy — reject immediately so the desktop is not left hanging.
                    signaling.send(
                        "session.stop",
                        JSONObject().put("reason", "busy"),
                        sid = sid, to = desktop,
                    )
                    return
                }
                invite.value = SessionInvite(sid, desktop, d.optString("desktopName", "PC"))
                logger.log("session_invite", "")
            }

            "session.active" -> {
                sessionActive = true
                activeSid = d.optString("sid").ifEmpty { activeSid }
                maybeStartRtc()
            }

            "session.stopped" -> {
                val reason = d.optString("reason", "unknown")
                val wasActive = castState.value is CastState.Active
                teardown()
                if (wasActive) logger.log("session_stop", reason)
                notice.tryEmit("انتهت الجلسة ($reason)")
            }

            "rtc.answer" -> rtc?.handleAnswer(d.optString("sdp"))
            "rtc.ice" -> rtc?.handleRemoteIce(d)
            "rtc.restart" -> rtc?.restartIce()

            "notification" -> {
                val kind = d.optString("kind")
                val title = d.optString("title", kind)
                logger.log("notification", kind)
                notice.tryEmit(title)
            }

            "error" -> {
                val code = d.optString("code")
                logger.log("server_error", code)
                notice.tryEmit(d.optString("message", code))
            }

            // hello / peer.joined / peer.left — no action required for MVP.
        }
    }

    // ---- invite flow (UI driven) -----------------------------------------

    /** Step 1 after MFA + consent: accept the session (§4.2 `session.accept`). */
    fun acceptInvite() {
        val inv = invite.value ?: return
        invite.value = null
        activeSid = inv.sid
        desktopId = inv.desktopId
        castState.value = CastState.Starting
        signaling.send("session.accept", JSONObject().put("sid", inv.sid), sid = inv.sid)
        logger.log("session_accept", "")
    }

    /** Starts the mediaProjection foreground service with the consent result. */
    fun startProjectionService(resultCode: Int, data: android.content.Intent) {
        ScreenCaptureService.start(appContext, resultCode, data)
    }

    /** User declined (or consent denied) — clean up the pending invite. */
    fun rejectInvite(reason: String = "user") {
        val inv = invite.value ?: return
        invite.value = null
        signaling.send(
            "session.stop",
            JSONObject().put("reason", reason),
            sid = inv.sid, to = inv.desktopId,
        )
        if (castState.value is CastState.Starting) castState.value = CastState.Idle
        logger.log("session_reject", reason)
    }

    // ---- projection + RTC -------------------------------------------------

    /** Called by [ScreenCaptureService] once the foreground service is running. */
    fun attachService(s: ScreenCaptureService) {
        service = s
    }

    fun detachService(s: ScreenCaptureService) {
        if (service === s) service = null
    }

    /**
     * Called by [ScreenCaptureService] after the FGS is up, with the system
     * consent `Intent`. `ScreenCapturerAndroid` performs `getMediaProjection`
     * itself (Android 14 ordering) and owns/stops the projection; our callback
     * is registered by it, so revocation still reaches [stopSession].
     */
    fun onProjectionReady(data: android.content.Intent) {
        // Session may have ended while the service was starting (race guard).
        if (activeSid == null || !sessionActive) {
            service?.endCapture()
            return
        }
        projectionData = data
        projectionReady = true
        maybeStartRtc()
    }

    private fun maybeStartRtc() {
        if (rtc != null) return
        val sid = activeSid ?: return
        if (!sessionActive || !projectionReady) return
        val consent = projectionData ?: return
        val peer = desktopId ?: return

        try {
            val display = displaySize()
            captureWidth = display.first
            captureHeight = display.second
            val egl = EglBase.create()
            eglBase = egl
            val capturer = org.webrtc.ScreenCapturerAndroid(
                consent,
                object : MediaProjection.Callback() {
                    override fun onStop() {
                        // User revoked via the system tile / another app took over.
                        stopSession("projection_revoked")
                    }
                },
            )
            val newRtc = RtcPeer(appContext, egl, sid, peer, rtcListener)
            rtc = newRtc
            newRtc.start(capturer, captureWidth, captureHeight, FPS, BITRATE_BPS)
            castState.value = CastState.Active(sid)
            logger.log("session_start", "")
            startStatsLoop()
        } catch (e: Exception) {
            logger.log("rtc_error", e.javaClass.simpleName)
            notice.tryEmit("فشل بدء البث: ${e.message}")
            stopSession("rtc_error")
        }
    }

    private val rtcListener = object : RtcPeer.Listener {
        override fun onLocalOffer(sdp: String) {
            signaling.send(
                "rtc.offer",
                JSONObject().put("sdp", sdp),
                sid = activeSid, to = desktopId,
            )
        }

        override fun onLocalIce(candidate: String, sdpMid: String?, sdpMLineIndex: Int) {
            signaling.send(
                "rtc.ice",
                JSONObject()
                    .put("candidate", candidate)
                    .put("sdpMid", sdpMid ?: "0")
                    .put("sdpMLineIndex", sdpMLineIndex),
                sid = activeSid, to = desktopId,
            )
        }

        override fun onDataMessage(message: String) {
            val json = try {
                JSONObject(message)
            } catch (e: Exception) {
                return
            }
            handleControlMessage(json)
        }

        override fun onStateChange(state: String) {
            if (state == "FAILED" || state == "DISCONNECTED") {
                notice.tryEmit("انقطاع الاتصال المباشر ($state)")
            }
        }
    }

    // ---- control channel inbound (PC → phone) -----------------------------

    private fun handleControlMessage(d: JSONObject) {
        when (d.optString("t")) {
            "touch", "key", "text", "scroll", "pinch", "display" ->
                ControlAccessibilityService.dispatch(d)

            "clipboard" -> {
                // dir = destination; a received clipboard message always targets the phone.
                val text = d.optString("text")
                setClipboardText(text)
                clipboardReceived.tryEmit(text)
            }

            "clipboard_req" -> {
                // PC asks for the phone clipboard → we own the content and push it.
                val text = readClipboardText() ?: ""
                sendControl(
                    JSONObject()
                        .put("t", "clipboard")
                        .put("dir", "to_phone")
                        .put("text", text)
                )
            }

            "file" -> FileTransfer.onControl(d, appContext, ::sendControl) { event ->
                fileEvents.tryEmit(event)
            }

            "session.stop" -> stopSession(d.optString("reason", "peer"))
        }
    }

    // ---- control channel outbound (phone → PC) ----------------------------

    fun sendControl(json: JSONObject): Boolean = rtc?.sendControl(json.toString()) ?: false

    fun sendClipboardToPc(text: String): Boolean = sendControl(
        JSONObject().put("t", "clipboard").put("dir", "to_pc").put("text", text)
    )

    fun requestClipboardFromPc(): Boolean = sendControl(
        JSONObject().put("t", "clipboard_req").put("dir", "to_pc")
    )

    /** Reads the local clipboard and pushes it to the PC ("إرسال إلى الكمبيوتر"). */
    fun pushLocalClipboardToPc(): Boolean {
        val text = readClipboardText()
        if (text.isNullOrEmpty()) {
            notice.tryEmit("الحافظة فارغة")
            return false
        }
        return sendClipboardToPc(text)
    }

    fun sendFile(uri: Uri): Boolean {
        if (rtc == null) return false
        scope.launch {
            FileTransfer.send(appContext, uri) { json -> sendControl(json) }
        }
        return true
    }

    // ---- immediate stop (<1s) --------------------------------------------

    /**
     * Immediate stop (§5.2 `session.stop` + §7.3): notify peers best-effort,
     * then tear everything down synchronously — no network waits.
     */
    fun stopSession(reason: String) {
        val sid = activeSid
        val peer = desktopId
        if (sid != null) {
            signaling.send(
                "session.stop",
                JSONObject().put("reason", reason),
                sid = sid, to = peer,
            )
            rtc?.sendControl(
                JSONObject().put("t", "session.stop").put("reason", reason).toString()
            )
        }
        val wasActive = castState.value is CastState.Active ||
            castState.value is CastState.Starting
        teardown()
        if (wasActive && reason != "session_gone") logger.log("session_stop", reason)
    }

    private fun teardown() {
        statsJob?.cancel()
        statsJob = null
        stats.value = null

        try {
            rtc?.dispose()
        } catch (e: Exception) {
        }
        rtc = null

        try {
            projectionData = null
            projectionReady = false
        } catch (e: Exception) {
        }

        try {
            eglBase?.release()
        } catch (e: Exception) {
        }
        eglBase = null

        service?.endCapture()
        service = null

        sessionActive = false
        activeSid = null
        desktopId = null
        invite.value = null
        castState.value = CastState.Idle
    }

    private fun unpair(reason: String) {
        teardown()
        scope.launch {
            prefs.clearPairing()
        }
        api.invalidateToken()
        signaling.stop()
        secure.clearProofKey()
        logger.log("unpaired", reason)
        notice.tryEmit("أُلغيت الثقة بهذا الجهاز — أعد الاقتران")
    }

    // ---- stats (§5.2, every 1s while streaming) ---------------------------

    private fun startStatsLoop() {
        statsJob?.cancel()
        statsJob = scope.launch {
            var prevBytes = 0L
            var prevFrames = 0
            var lastProbeAt = 0L
            val batteryManager = appContext.getSystemService(BatteryManager::class.java)
            val cm = appContext.getSystemService(ConnectivityManager::class.java)
            while (isActive && rtc != null && castState.value is CastState.Active) {
                delay(1_000)

                val snapshot = rtc?.statsSnapshot()
                val frames = rtc?.takeFrameCount() ?: 0
                val fps = (frames - prevFrames).coerceIn(0, 120)
                prevFrames = frames
                val bytes = snapshot?.bytesSent ?: prevBytes
                val bitrate = if (bytes >= prevBytes) (bytes - prevBytes) * 8 / 1000 else 0L
                prevBytes = bytes

                val level = batteryManager?.getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY) ?: -1
                val bStatus = batteryManager?.getIntProperty(BatteryManager.BATTERY_PROPERTY_STATUS) ?: 0
                val charging =
                    bStatus == BatteryManager.BATTERY_STATUS_CHARGING ||
                        bStatus == BatteryManager.BATTERY_STATUS_FULL

                val now = System.currentTimeMillis()
                if (now - lastProbeAt > 3_000) {
                    lastProbeAt = now
                    scope.launch { api.measureRttMs()?.let { httpRttMs = it } }
                }

                val s = StreamStats(
                    fps = fps,
                    rttMs = signaling.lastRttMs,
                    bitrateKbps = bitrate,
                    battery = level,
                    charging = charging,
                    net = netType(cm),
                    netRttMs = httpRttMs,
                    lostPct = ((snapshot?.fractionLost ?: 0.0) * 100.0),
                    width = snapshot?.width ?: captureWidth,
                    height = snapshot?.height ?: captureHeight,
                )
                stats.value = s
                sendControl(
                    JSONObject()
                        .put("t", "stats")
                        .put("fps", s.fps)
                        .put("rttMs", s.rttMs)
                        .put("bitrateKbps", s.bitrateKbps)
                        .put("battery", s.battery)
                        .put("charging", s.charging)
                        .put("net", s.net)
                        .put("netRttMs", s.netRttMs)
                        .put("lostPct", Math.round(s.lostPct * 10.0) / 10.0)
                        .put("w", s.width)
                        .put("h", s.height)
                )
            }
        }
    }

    private fun netType(cm: ConnectivityManager?): String {
        val caps = cm?.let { it.getNetworkCapabilities(it.activeNetwork) } ?: return "unknown"
        return when {
            caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) -> "wifi"
            caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) -> "ethernet"
            caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) -> "cellular"
            else -> "other"
        }
    }

    /** Physical display size in landscape-friendly pixels (even values, 1080p cap). */
    private fun displaySize(): Pair<Int, Int> {
        val wm = appContext.getSystemService(Context.WINDOW_SERVICE) as android.view.WindowManager
        val bounds = if (android.os.Build.VERSION.SDK_INT >= 30) {
            wm.currentWindowMetrics.bounds
        } else {
            @Suppress("DEPRECATION")
            wm.defaultDisplay.run { android.graphics.Rect(0, 0, width, height) }
        }
        var w = bounds.width()
        var h = bounds.height()
        val shortSide = minOf(w, h)
        if (shortSide > CAP_SHORT_SIDE) {
            val scale = CAP_SHORT_SIDE.toFloat() / shortSide
            w = (w * scale).toInt()
            h = (h * scale).toInt()
        }
        // H.264 requires even dimensions.
        w -= w % 2
        h -= h % 2
        return w to h
    }

    // ---- clipboard helpers ------------------------------------------------

    private fun readClipboardText(): String? {
        val cm = appContext.getSystemService(ClipboardManager::class.java) ?: return null
        return try {
            val clip = cm.primaryClip ?: return null
            if (clip.itemCount == 0) null
            else clip.getItemAt(0).coerceToText(appContext)?.toString()
        } catch (e: Exception) {
            // Android 10+ blocks background reads — caller replies with "".
            null
        }
    }

    private fun setClipboardText(text: String) {
        val cm = appContext.getSystemService(ClipboardManager::class.java) ?: return
        cm.setPrimaryClip(ClipData.newPlainText("PhoneBridge", text))
    }

    companion object {
        const val FPS = 30
        const val BITRATE_BPS = 4_000_000 // ~4 Mbps — LAN low latency
        const val CAP_SHORT_SIDE = 1080
    }
}
