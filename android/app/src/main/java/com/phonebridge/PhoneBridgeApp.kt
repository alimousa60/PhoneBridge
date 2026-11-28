package com.phonebridge

import android.app.Application
import android.content.Context
import com.phonebridge.data.ApiService
import com.phonebridge.data.PinCache
import com.phonebridge.data.PrefsRepository
import com.phonebridge.data.SecureStore
import com.phonebridge.data.SignalingClient
import com.phonebridge.data.TlsClientFactory
import com.phonebridge.domain.ActivityLogger
import com.phonebridge.domain.PairingManager
import com.phonebridge.domain.SessionManager
import kotlinx.coroutines.runBlocking

/** Composition root — wired once in [PhoneBridgeApp.onCreate]. */
object AppContainer {

    lateinit var prefs: PrefsRepository
        private set
    lateinit var secure: SecureStore
        private set
    lateinit var logger: ActivityLogger
        private set
    lateinit var api: ApiService
        private set
    lateinit var signaling: SignalingClient
        private set
    lateinit var pairing: PairingManager
        private set
    lateinit var session: SessionManager
        private set

    @Volatile
    private var initialized = false

    fun init(context: Context) {
        if (initialized) return
        synchronized(this) {
            if (initialized) return
            val app = context.applicationContext
            prefs = PrefsRepository(app)
            secure = SecureStore(app)
            logger = ActivityLogger(app)
            api = ApiService(prefs, secure, logger)
            signaling = SignalingClient(api, prefs, logger)
            pairing = PairingManager(api, prefs, secure, logger, signaling)
            session = SessionManager(signaling, api, prefs, secure, logger, app)
            session.pairing = pairing
            signaling.listener = session.signalingListener
            // Seed the in-memory certificate pin before any network call.
            runBlocking { PinCache.fp = prefs.getServerFp() }
            initialized = true
        }
    }

    /** Null-safe access for services that may start before init completes. */
    fun sessionOrNull(): SessionManager? = if (initialized) session else null

    fun isInitialized(): Boolean = initialized
}

class PhoneBridgeApp : Application() {
    override fun onCreate() {
        super.onCreate()
        AppContainer.init(this)
    }
}
