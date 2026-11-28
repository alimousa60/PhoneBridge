package com.phonebridge.ui

import android.content.Intent
import androidx.lifecycle.ViewModel
import com.phonebridge.AppContainer
import com.phonebridge.domain.FileTransfer
import com.phonebridge.domain.SessionManager
import com.phonebridge.domain.models.SessionInvite
import com.phonebridge.domain.models.StreamStats
import com.phonebridge.data.SignalingClient
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.SharedFlow

class SessionViewModel : ViewModel() {

    private val session: SessionManager get() = AppContainer.session

    val invite: SharedFlow<SessionInvite?> get() = session.invite
    val castState: SharedFlow<SessionManager.CastState> get() = session.castState
    val wsState: SharedFlow<SignalingClient.State> get() = session.wsState
    val stats: SharedFlow<StreamStats?> get() = session.stats
    val notice: SharedFlow<String> get() = session.notice
    val clipboardReceived: SharedFlow<String> get() = session.clipboardReceived
    val fileEvents: SharedFlow<FileTransfer.Event> get() = session.fileEvents

    /** After MFA + system consent: accept and start the capture service. */
    fun acceptAndStart(resultCode: Int, data: Intent) {
        session.acceptInvite()
        session.startProjectionService(resultCode, data)
    }

    fun onConsentDenied() = session.rejectInvite("consent_denied")

    fun reject() = session.rejectInvite("user")

    /** الإيقاف الفوري — synchronous teardown, <1s. */
    fun stopNow() = session.stopSession("user")

    fun sendClipboardToPc() {
        session.pushLocalClipboardToPc()
    }

    fun requestClipboardFromPc() {
        session.requestClipboardFromPc()
    }

    fun sendFile(uri: android.net.Uri) {
        session.sendFile(uri)
    }
}
