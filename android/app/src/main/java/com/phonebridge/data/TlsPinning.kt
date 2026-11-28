package com.phonebridge.data

import android.util.Log
import okhttp3.OkHttpClient
import java.security.MessageDigest
import java.security.cert.X509Certificate
import java.util.concurrent.TimeUnit
import javax.net.ssl.HostnameVerifier
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLPeerUnverifiedException
import javax.net.ssl.TrustManagerFactory
import javax.net.ssl.X509TrustManager

/**
 * In-memory mirror of the stored certificate pin so synchronous TLS callbacks
 * (and the WS client) always see it. Seeded at app start and on re-pair.
 */
object PinCache {
    @Volatile
    var fp: String? = null
}

/** Accepts any hostname — the pinned leaf certificate is the trust anchor (ADR-6). */
class PinHostnameVerifier : HostnameVerifier {
    override fun verify(hostname: String?, session: javax.net.ssl.SSLSession?): Boolean = true
}

/**
 * Builds the single OkHttp client used for REST + WSS with pinning applied
 * (docs/01-architecture.md ADR-6, 05-protocol.md §6).
 *
 * - QR pairing: `fp` is pinned before the first connect.
 * - Manual pairing (no fp): TOFU — [onTofu] records the leaf fingerprint after
 *   the first successful validation; every later connection must match it.
 * - Mismatch → [SSLPeerUnverifiedException] and `tls_pin_fail` in the log.
 *
 * The certificate is self-signed (LAN, no public CA) so authentication *is*
 * the pin; hostname verification is therefore satisfied when the pin passed.
 *
 * Rebuilt whenever the pinned fingerprint changes (keyed by fp).
 */
object TlsClientFactory {

    private const val TAG = "PbTls"

    @Volatile
    private var cached: OkHttpClient? = null

    @Volatile
    private var cachedKey: String? = null

    fun get(
        pinnedFp: String?,
        onPinFail: (String) -> Unit,
        onTofu: (String) -> Unit,
        connectTimeoutSec: Long = 10,
    ): OkHttpClient {
        val key = pinnedFp ?: "<tofu>"
        cached?.let { if (cachedKey == key) return it }

        val tmf = TrustManagerFactory.getInstance(TrustManagerFactory.getDefaultAlgorithm())
        tmf.init(null as java.security.KeyStore?)
        val defaultTm = tmf.trustManagers.filterIsInstance<X509TrustManager>().first()

        val pinning = object : X509TrustManager {
            override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String) =
                defaultTm.checkClientTrusted(chain, authType)

            override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String) {
                require(chain.isNotEmpty()) { "Empty certificate chain" }
                val actual = sha256Hex(chain[0].encoded)
                val pinned = pinnedFp
                if (pinned == null) {
                    onTofu(actual) // TOFU: first successful validation pins it
                    Log.i(TAG, "TOFU pinned certificate $actual")
                } else if (!pinned.equals(actual, ignoreCase = true)) {
                    onPinFail(actual)
                    Log.w(TAG, "tls_pin_fail: expected $pinned got $actual")
                    throw SSLPeerUnverifiedException("tls_pin_fail: expected $pinned got $actual")
                }
            }

            override fun getAcceptedIssuers(): Array<X509Certificate> = arrayOf()
        }

        val sslContext = SSLContext.getInstance("TLS").apply {
            init(null, arrayOf(pinning), null)
        }

        val client = OkHttpClient.Builder()
            .sslSocketFactory(sslContext.socketFactory, pinning)
            .hostnameVerifier(PinHostnameVerifier())
            .connectTimeout(connectTimeoutSec, TimeUnit.SECONDS)
            .readTimeout(30, TimeUnit.SECONDS)
            .writeTimeout(30, TimeUnit.SECONDS)
            .pingInterval(15, TimeUnit.SECONDS) // keepalive for WSS
            .build()

        synchronized(this) {
            cached = client
            cachedKey = key
        }
        return client
    }

    /** Drop the cached client (after pin change / re-pair). */
    fun reset() {
        synchronized(this) {
            cached = null
            cachedKey = null
        }
    }

    fun sha256Hex(bytes: ByteArray): String {
        val digest = MessageDigest.getInstance("SHA-256").digest(bytes)
        return digest.joinToString("") { "%02x".format(it) }
    }
}
