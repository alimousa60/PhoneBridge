package com.phonebridge.ui

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.phonebridge.AppContainer
import com.phonebridge.domain.models.TrustedDevice
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch
import org.json.JSONArray

class DevicesViewModel : ViewModel() {

    private val _devices = MutableStateFlow<List<TrustedDevice>>(emptyList())
    val devices: StateFlow<List<TrustedDevice>> = _devices

    private val _loading = MutableStateFlow(false)
    val loading: StateFlow<Boolean> = _loading

    private val _error = MutableStateFlow<String?>(null)
    val error: StateFlow<String?> = _error

    init {
        refresh()
    }

    fun refresh() {
        viewModelScope.launch {
            _loading.value = true
            _error.value = null
            try {
                val arr = AppContainer.api.listDevices()
                _devices.value = parse(arr)
            } catch (e: Exception) {
                _error.value = e.message ?: "تعذر جلب الأجهزة"
            } finally {
                _loading.value = false
            }
        }
    }

    fun revoke(deviceId: String) {
        viewModelScope.launch {
            try {
                AppContainer.api.revokeDevice(deviceId)
                AppContainer.logger.log("device_revoke", "")
                refresh()
            } catch (e: Exception) {
                _error.value = e.message ?: "تعذر إلغاء الثقة"
            }
        }
    }

    private fun parse(arr: JSONArray): List<TrustedDevice> =
        (0 until arr.length()).mapNotNull { i ->
            try {
                val o = arr.getJSONObject(i)
                TrustedDevice(
                    deviceId = o.getString("deviceId"),
                    deviceName = o.optString("deviceName", "جهاز"),
                    platform = o.optString("platform", "?"),
                    role = o.optString("role", "?"),
                    trustedAt = o.optString("trustedAt").ifEmpty { null },
                    lastSeenAt = o.optString("lastSeenAt").ifEmpty { null },
                    isOnline = o.optBoolean("isOnline", false),
                )
            } catch (e: Exception) {
                null
            }
        }
}
