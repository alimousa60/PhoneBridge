package com.phonebridge.data

import android.content.Context
import androidx.datastore.preferences.core.booleanPreferencesKey
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.stringPreferencesKey
import androidx.datastore.preferences.preferencesDataStore
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.map
import java.util.UUID

private val Context.dataStore by preferencesDataStore(name = "pb_prefs")

/**
 * Non-secret preferences (DataStore): deviceId, server URL + certificate pin,
 * pairing state, MFA toggles. Secrets live in [SecureStore].
 */
class PrefsRepository(private val context: Context) {

    private val ds = context.dataStore

    private val kDeviceId = stringPreferencesKey("device_id")
    private val kPubKey = stringPreferencesKey("pubkey") // interim HMAC key pre-approval (base64)
    private val kServerUrl = stringPreferencesKey("server_url")
    private val kServerFp = stringPreferencesKey("server_fp")
    private val kPaired = booleanPreferencesKey("paired")
    private val kBiometric = booleanPreferencesKey("mfa_biometric")
    private val kPinEnabled = booleanPreferencesKey("mfa_pin")

    // ---- identity ---------------------------------------------------------

    /** Stable per-install GUID, created on first access. */
    suspend fun deviceId(): String {
        ds.data.map { it[kDeviceId] }.first()?.let { return it }
        val id = UUID.randomUUID().toString()
        ds.edit { it[kDeviceId] = id }
        return id
    }

    suspend fun deviceName(): String = android.os.Build.MODEL ?: "Android"

    suspend fun setPubKey(base64: String) = ds.edit { it[kPubKey] = base64 }
    suspend fun pubKey(): String? = ds.data.map { it[kPubKey] }.first()

    // ---- server + pinning -------------------------------------------------

    val serverUrl: Flow<String?> = ds.data.map { it[kServerUrl] }
    val serverFp: Flow<String?> = ds.data.map { it[kServerFp] }
    val paired: Flow<Boolean> = ds.data.map { it[kPaired] ?: false }

    suspend fun getServerUrl(): String? = ds.data.map { it[kServerUrl] }.first()
    suspend fun getServerFp(): String? = ds.data.map { it[kServerFp] }.first()
    suspend fun isPaired(): Boolean = ds.data.map { it[kPaired] ?: false }.first()

    suspend fun setServer(url: String, fp: String?) {
        ds.edit {
            it[kServerUrl] = url
            if (fp != null) it[kServerFp] = fp
        }
    }

    /** TOFU: record the leaf certificate fingerprint after first successful use. */
    suspend fun pinFingerprint(fp: String) {
        ds.edit { it[kServerFp] = fp }
    }

    suspend fun setPaired(value: Boolean) = ds.edit { it[kPaired] = value }

    suspend fun clearPairing() {
        ds.edit {
            it[kPaired] = false
            it.remove(kServerFp)
            it.remove(kServerUrl)
            it.remove(kPubKey)
        }
    }

    // ---- MFA toggles ------------------------------------------------------

    val biometricEnabled: Flow<Boolean> = ds.data.map { it[kBiometric] ?: false }
    val pinEnabled: Flow<Boolean> = ds.data.map { it[kPinEnabled] ?: false }

    suspend fun isBiometricEnabled(): Boolean = ds.data.map { it[kBiometric] ?: false }.first()
    suspend fun isPinEnabled(): Boolean = ds.data.map { it[kPinEnabled] ?: false }.first()

    suspend fun setBiometricEnabled(v: Boolean) = ds.edit { it[kBiometric] = v }
    suspend fun setPinEnabled(v: Boolean) = ds.edit { it[kPinEnabled] = v }
}
