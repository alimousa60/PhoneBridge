package com.phonebridge.ui

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.phonebridge.AppContainer
import com.phonebridge.data.PinCache
import com.phonebridge.data.TlsClientFactory
import com.phonebridge.service.ControlAccessibilityService
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch

class SettingsViewModel : ViewModel() {

    private val prefs get() = AppContainer.prefs
    private val secure get() = AppContainer.secure
    private val api get() = AppContainer.api
    private val logger get() = AppContainer.logger

    val biometricEnabled = prefs.biometricEnabled
    val pinEnabled = prefs.pinEnabled
    val controlActive: StateFlow<Boolean> = ControlAccessibilityService.isActive

    private val _totpSecret = MutableStateFlow<String?>(null)
    val totpSecret: StateFlow<String?> = _totpSecret

    private val _hasPin = MutableStateFlow(false)
    val hasPin: StateFlow<Boolean> = _hasPin

    private val _serverUrl = MutableStateFlow("")
    val serverUrl: StateFlow<String> = _serverUrl

    private val _serverFp = MutableStateFlow("")
    val serverFp: StateFlow<String> = _serverFp

    private val _busy = MutableStateFlow(false)
    val busy: StateFlow<Boolean> = _busy

    private val _message = MutableSharedFlow<String>(extraBufferCapacity = 8)
    val message: SharedFlow<String> = _message

    init {
        viewModelScope.launch {
            _totpSecret.value = secure.getTotpSecret()
            _hasPin.value = secure.hasPin()
            _serverUrl.value = prefs.getServerUrl() ?: ""
            _serverFp.value = prefs.getServerFp() ?: ""
        }
    }

    // ---- TOTP (server-side MFA, §3.4) ------------------------------------

    /** `POST /api/mfa/setup` → store secret, show otpauth QR + live code. */
    fun setupTotp() {
        viewModelScope.launch {
            _busy.value = true
            try {
                val resp = api.mfaSetup()
                val secret = resp.optString("secret")
                if (secret.isEmpty()) error("empty secret")
                secure.saveTotpSecret(secret)
                _totpSecret.value = secret
                logger.log("mfa_toggle", "totp_setup")
                _message.emit("تم إنشاء سرّ التحقق — امسح الرمز ثم فعّل")
            } catch (e: Exception) {
                _message.emit(e.message ?: "تعذر إعداد TOTP")
            } finally {
                _busy.value = false
            }
        }
    }

    fun enableTotp(code: String) {
        viewModelScope.launch {
            _busy.value = true
            try {
                api.mfaEnable(code)
                logger.log("mfa_toggle", "totp_enabled")
                _message.emit("تم تفعيل التحقق الثنائي")
            } catch (e: Exception) {
                _message.emit(e.message ?: "فشل التفعيل — تحقق من الرمز")
            } finally {
                _busy.value = false
            }
        }
    }

    fun disableTotp(code: String) {
        viewModelScope.launch {
            _busy.value = true
            try {
                api.mfaDisable(code)
                secure.clearTotpSecret()
                _totpSecret.value = null
                logger.log("mfa_toggle", "totp_disabled")
                _message.emit("تم تعطيل التحقق الثنائي")
            } catch (e: Exception) {
                _message.emit(e.message ?: "فشل التعطيل — تحقق من الرمز")
            } finally {
                _busy.value = false
            }
        }
    }

    // ---- local MFA gates --------------------------------------------------

    fun setBiometric(enabled: Boolean) {
        viewModelScope.launch {
            prefs.setBiometricEnabled(enabled)
            logger.log("mfa_toggle", "biometric=$enabled")
        }
    }

    fun createPin(pin: String) {
        viewModelScope.launch {
            secure.savePin(pin)
            prefs.setPinEnabled(true)
            _hasPin.value = true
            logger.log("mfa_toggle", "pin_created")
            _message.emit("تم حفظ رمز PIN")
        }
    }

    fun setPinEnabled(enabled: Boolean) {
        viewModelScope.launch {
            prefs.setPinEnabled(enabled)
            logger.log("mfa_toggle", "pin=$enabled")
        }
    }

    // ---- unpair -----------------------------------------------------------

    fun unpair() {
        viewModelScope.launch {
            prefs.clearPairing()
            secure.clearProofKey()
            api.invalidateToken()
            TlsClientFactory.reset()
            PinCache.fp = null
            AppContainer.signaling.stop()
            logger.log("unpaired", "user")
            _message.emit("تم إلغاء الاقتران")
        }
    }

    fun otpauthUri(secret: String): String =
        "otpauth://totp/PhoneBridge?secret=$secret&issuer=PhoneBridge"
}
