package com.phonebridge.service

import android.content.Context
import com.phonebridge.domain.SessionManager
import kotlinx.coroutines.suspendCancellableCoroutine
import org.webrtc.DataChannel
import org.webrtc.DefaultVideoDecoderFactory
import org.webrtc.DefaultVideoEncoderFactory
import org.webrtc.EglBase
import org.webrtc.IceCandidate
import org.webrtc.MediaConstraints
import org.webrtc.MediaStream
import org.webrtc.PeerConnection
import org.webrtc.PeerConnectionFactory
import org.webrtc.RtpReceiver
import org.webrtc.SdpObserver
import org.webrtc.ScreenCapturerAndroid
import org.webrtc.SessionDescription
import org.webrtc.SurfaceTextureHelper
import org.webrtc.VideoEncoder
import org.webrtc.VideoEncoderFactory
import org.webrtc.VideoFrame
import org.webrtc.VideoSource
import org.webrtc.VideoTrack
import java.nio.ByteBuffer
import java.util.concurrent.atomic.AtomicInteger
import kotlin.coroutines.resume

/**
 * WebRTC peer for screen casting. The phone is the **offerer** (§5 flow):
 * video track "screen" (H264 preferred, 1080p/30fps/4Mbps) + a reliable
 * ordered DataChannel named `control`. ICE servers: none — LAN P2P (ADR-2).
 */
class RtcPeer(
    context: Context,
    private val eglBase: EglBase,
    private val sid: String,
    private val peerDeviceId: String,
    private val listener: Listener,
) {

    interface Listener {
        fun onLocalOffer(sdp: String)
        fun onLocalIce(candidate: String, sdpMid: String?, sdpMLineIndex: Int)
        fun onDataMessage(message: String)
        fun onStateChange(state: String)
    }

    data class StatsSnapshot(
        val bytesSent: Long,
        val fractionLost: Double,
        val width: Int,
        val height: Int,
    )

    private val appContext = context.applicationContext
    private val factory: PeerConnectionFactory
    private var pc: PeerConnection? = null
    private var capturer: ScreenCapturerAndroid? = null
    private var videoSource: VideoSource? = null
    private var videoTrack: VideoTrack? = null
    private var surfaceTextureHelper: SurfaceTextureHelper? = null
    private var dataChannel: DataChannel? = null
    private val frames = AtomicInteger(0)
    private val remoteIce = mutableListOf<IceCandidate>()

    @Volatile
    private var remoteDescSet = false

    @Volatile
    private var disposed = false

    init {
        ensureFactoryInit(appContext)
        factory = PeerConnectionFactory.builder()
            .setVideoEncoderFactory(
                H264PreferredEncoderFactory(
                    DefaultVideoEncoderFactory(eglBase.eglBaseContext, true, true)
                )
            )
            .setVideoDecoderFactory(DefaultVideoDecoderFactory(eglBase.eglBaseContext))
            .createPeerConnectionFactory()
    }

    /** Sets up capture → track → peer connection → offer (caller: main thread). */
    fun start(
        capturer: ScreenCapturerAndroid,
        width: Int,
        height: Int,
        fps: Int,
        bitrateBps: Int,
    ) {
        this.capturer = capturer
        val source = factory.createVideoSource(capturer.isScreencast)
        videoSource = source
        val stf = SurfaceTextureHelper.create("ScreenCaptureThread", eglBase.eglBaseContext)
        surfaceTextureHelper = stf
        capturer.initialize(stf, appContext, source.capturerObserver)
        capturer.startCapture(width, height, fps)

        val track = factory.createVideoTrack("screen", source)
        videoTrack = track
        track.addSink { frames.incrementAndGet() }

        val config = PeerConnection.RTCConfiguration(emptyList<PeerConnection.IceServer>()).apply {
            sdpSemantics = PeerConnection.SdpSemantics.UNIFIED_PLAN
            continualGatheringPolicy = PeerConnection.ContinualGatheringPolicy.GATHER_CONTINUALLY
        }
        val connection = factory.createPeerConnection(config, pcObserver)
            ?: error("Unable to create PeerConnection")
        pc = connection

        // Reliable ordered DataChannel (no maxRetransmits / maxPacketLifeTime).
        dataChannel = connection.createDataChannel("control", DataChannel.Init().apply {
            ordered = true
        })
        dataChannel?.registerObserver(dcObserver)

        // Cap the outbound video: ~4 Mbps @ 30fps for LAN low latency.
        connection.addTrack(track, listOf("screen"))
            ?.parameters?.encodings?.forEach { enc ->
                enc.maxBitrateBps = bitrateBps
                enc.maxFramerate = fps
            }

        createOffer()
    }

    // ---- SDP / ICE --------------------------------------------------------

    private fun createOffer() {
        pc?.createOffer(object : SdpObserver {
            override fun onCreateSuccess(desc: SessionDescription) {
                pc?.setLocalDescription(object : SdpObserver {
                    override fun onSetSuccess() {
                        listener.onLocalOffer(desc.description)
                    }

                    override fun onSetFailure(error: String) {}
                    override fun onCreateSuccess(p0: SessionDescription?) {}
                    override fun onCreateFailure(p0: String?) {}
                }, desc)
            }

            override fun onCreateFailure(error: String) {}
            override fun onSetSuccess() {}
            override fun onSetFailure(error: String) {}
        }, MediaConstraints())
    }

    fun handleAnswer(sdp: String) {
        val connection = pc ?: return
        connection.setRemoteDescription(object : SdpObserver {
            override fun onSetSuccess() {
                synchronized(remoteIce) {
                    remoteDescSet = true
                    remoteIce.forEach { connection.addIceCandidate(it) }
                    remoteIce.clear()
                }
            }

            override fun onSetFailure(error: String) {}
            override fun onCreateSuccess(p0: SessionDescription?) {}
            override fun onCreateFailure(p0: String?) {}
        }, SessionDescription(SessionDescription.Type.ANSWER, sdp))
    }

    fun handleRemoteIce(d: org.json.JSONObject) {
        val candidate = IceCandidate(
            d.optString("sdpMid", "0"),
            d.optInt("sdpMLineIndex", 0),
            d.optString("candidate"),
        )
        val connection = pc ?: return
        synchronized(remoteIce) {
            if (remoteDescSet) connection.addIceCandidate(candidate) else remoteIce.add(candidate)
        }
    }

    fun restartIce() {
        try {
            pc?.restartIce()
        } catch (e: Exception) {
        }
    }

    // ---- DataChannel ------------------------------------------------------

    fun sendControl(text: String): Boolean {
        val dc = dataChannel ?: return false
        if (dc.state() != DataChannel.State.OPEN) return false
        if (dc.bufferedAmount() > MAX_BUFFERED_BYTES) return false
        return dc.send(
            DataChannel.Buffer(ByteBuffer.wrap(text.toByteArray(Charsets.UTF_8)), false)
        )
    }

    /** Frames produced since the previous call (for fps stats). */
    fun takeFrameCount(): Int = frames.getAndSet(0)

    /** Async snapshot of outbound bytes / loss / resolution. */
    suspend fun statsSnapshot(): StatsSnapshot? {
        val connection = pc ?: return null
        return suspendCancellableCoroutine { cont ->
            connection.getStats { report ->
                var bytesSent = 0L
                var fractionLost = 0.0
                var w = 0
                var h = 0
                for (stats in report.statsMap.values) {
                    when (stats.type) {
                        "outbound-rtp" -> {
                            val kind = stats.members["kind"] ?: stats.members["mediaType"]
                            if (kind == "video") {
                                bytesSent = num(stats.members["bytesSent"]).toLong()
                                w = num(stats.members["frameWidth"]).toInt()
                                h = num(stats.members["frameHeight"]).toInt()
                            }
                        }
                        "remote-inbound-rtp" -> {
                            fractionLost = num(stats.members["fractionLost"])
                        }
                    }
                }
                if (cont.isActive) {
                    cont.resume(StatsSnapshot(bytesSent, fractionLost, w, h))
                }
            }
        }
    }

    // ---- teardown ---------------------------------------------------------

    fun dispose() {
        if (disposed) return
        disposed = true
        try {
            capturer?.stopCapture()
        } catch (e: Exception) {
        }
        try {
            capturer?.dispose()
        } catch (e: Exception) {
        }
        capturer = null

        try {
            videoTrack?.dispose()
        } catch (e: Exception) {
        }
        videoTrack = null
        try {
            videoSource?.dispose()
        } catch (e: Exception) {
        }
        videoSource = null

        dataChannel?.let { dc ->
            try {
                dc.unregisterObserver()
                dc.close()
                dc.dispose()
            } catch (e: Exception) {
            }
        }
        dataChannel = null

        pc?.let { connection ->
            try {
                connection.close()
            } catch (e: Exception) {
            }
            try {
                connection.dispose()
            } catch (e: Exception) {
            }
        }
        pc = null

        try {
            surfaceTextureHelper?.dispose()
        } catch (e: Exception) {
        }
        surfaceTextureHelper = null

        try {
            factory.dispose()
        } catch (e: Exception) {
        }
    }

    // ---- observers --------------------------------------------------------

    private val pcObserver = object : PeerConnection.Observer {
        override fun onSignalingChange(state: PeerConnection.SignalingState) {}

        override fun onIceConnectionChange(state: PeerConnection.IceConnectionState) {
            listener.onStateChange(state.name)
        }

        override fun onIceConnectionReceivingChange(receiving: Boolean) {}

        override fun onIceGatheringChange(state: PeerConnection.IceGatheringState) {}

        override fun onIceCandidate(candidate: IceCandidate) {
            listener.onLocalIce(candidate.sdp, candidate.sdpMid, candidate.sdpMLineIndex)
        }

        override fun onIceCandidatesRemoved(candidates: Array<out IceCandidate>) {}

        override fun onAddStream(stream: MediaStream) {}

        override fun onRemoveStream(stream: MediaStream) {}

        override fun onDataChannel(channel: DataChannel) {
            // We are the offerer; accept a desktop-created channel as fallback.
            if (dataChannel == null) {
                dataChannel = channel
                channel.registerObserver(dcObserver)
            }
        }

        override fun onRenegotiationNeeded() {}

        override fun onAddTrack(receiver: RtpReceiver, streams: Array<out MediaStream>) {}
    }

    private val dcObserver = object : DataChannel.Observer {
        override fun onBufferedAmountChange(previousAmount: Long) {}

        override fun onStateChange() {}

        override fun onMessage(buffer: DataChannel.Buffer) {
            if (buffer.binary) return
            val bytes = ByteArray(buffer.data.remaining())
            buffer.data.get(bytes)
            listener.onDataMessage(String(bytes, Charsets.UTF_8))
        }
    }

    // ---- helpers ----------------------------------------------------------

    private fun num(o: Any?): Double = when (o) {
        is Number -> o.toDouble()
        is String -> o.toDoubleOrNull() ?: 0.0
        else -> 0.0
    }

    /**
     * Prefers H264 (baseline-capable hardware encoders) in the SDP offer order;
     * falls back to whatever the device supports.
     */
    private class H264PreferredEncoderFactory(private val base: VideoEncoderFactory) :
        VideoEncoderFactory {
        override fun createEncoder(codecInfo: org.webrtc.VideoCodecInfo): VideoEncoder? =
            base.createEncoder(codecInfo)

        override fun getSupportedCodecs(): Array<org.webrtc.VideoCodecInfo> {
            val all = base.supportedCodecs
            val h264 = all.filter { it.name.equals("H264", ignoreCase = true) }
            val rest = all.filterNot { it.name.equals("H264", ignoreCase = true) }
            return (h264 + rest).toTypedArray()
        }
    }

    companion object {
        private const val MAX_BUFFERED_BYTES = 2L * 1024 * 1024
        private val initLock = Any()

        @Volatile
        private var factoryInitialized = false

        private fun ensureFactoryInit(context: Context) {
            if (factoryInitialized) return
            synchronized(initLock) {
                if (factoryInitialized) return
                PeerConnectionFactory.initialize(
                    PeerConnectionFactory.InitializationOptions.builder(context.applicationContext)
                        .setEnableInternalTracer(false)
                        .createInitializationOptions()
                )
                factoryInitialized = true
            }
        }
    }
}
