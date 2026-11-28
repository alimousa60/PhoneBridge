package com.phonebridge.data

import android.content.Context
import android.content.SharedPreferences
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * Secrets vault: AES-256-GCM encryption backed by the Android Keystore.
 * Ciphertexts (proofKey, TOTP secret, PIN hash) live in private prefs — the
 * encryption key never leaves the Keystore and is not extractable.
 */
class SecureStore(context: Context) {

    private val prefs: SharedPreferences =
        context.getSharedPreferences("pb_secure", Context.MODE_PRIVATE)

    // ---- Generic AES-GCM vault -------------------------------------------

    fun encrypt(plain: ByteArray): String {
        val cipher = Cipher.getInstance(TRANSFORMATION)
        cipher.init(Cipher.ENCRYPT_MODE, getOrCreateKey())
        val ct = cipher.doFinal(plain)
        return Base64.encodeToString(cipher.iv, Base64.NO_WRAP) + ":" +
            Base64.encodeToString(ct, Base64.NO_WRAP)
    }

    fun decrypt(payload: String): ByteArray? {
        return try {
            val parts = payload.split(":")
            if (parts.size != 2) return null
            val iv = Base64.decode(parts[0], Base64.NO_WRAP)
            val ct = Base64.decode(parts[1], Base64.NO_WRAP)
            val cipher = Cipher.getInstance(TRANSFORMATION)
            cipher.init(Cipher.DECRYPT_MODE, getOrCreateKey(), GCMParameterSpec(128, iv))
            cipher.doFinal(ct)
        } catch (e: Exception) {
            null
        }
    }

    // ---- proofKey (device HMAC key, from pairing.approved) ---------------

    fun saveProofKey(key: ByteArray) {
        prefs.edit().putString(KEY_PROOF, encrypt(key)).apply()
    }

    fun getProofKey(): ByteArray? {
        val v = prefs.getString(KEY_PROOF, null) ?: return null
        return decrypt(v)
    }

    fun hasProofKey(): Boolean = prefs.contains(KEY_PROOF)

    fun clearProofKey() {
        prefs.edit().remove(KEY_PROOF).apply()
    }

    // ---- TOTP secret ------------------------------------------------------

    fun saveTotpSecret(secretBase32: String) {
        prefs.edit().putString(KEY_TOTP, encrypt(secretBase32.toByteArray())).apply()
    }

    fun getTotpSecret(): String? {
        val v = prefs.getString(KEY_TOTP, null) ?: return null
        return decrypt(v)?.toString(Charsets.UTF_8)
    }

    fun clearTotpSecret() {
        prefs.edit().remove(KEY_TOTP).apply()
    }

    // ---- App PIN (SHA-256 + salt, salt in plain prefs, hash Keystore-encrypted)

    fun savePinHash(saltB64: String, hash: ByteArray) {
        prefs.edit()
            .putString(KEY_PIN_SALT, saltB64)
            .putString(KEY_PIN_HASH, encrypt(hash))
            .apply()
    }

    fun getPinSalt(): String? = prefs.getString(KEY_PIN_SALT, null)

    fun getPinHash(): ByteArray? {
        val v = prefs.getString(KEY_PIN_HASH, null) ?: return null
        return decrypt(v)
    }

    fun hasPin(): Boolean = prefs.contains(KEY_PIN_HASH)

    fun clearPin() {
        prefs.edit().remove(KEY_PIN_HASH).remove(KEY_PIN_SALT).apply()
    }

    /** Creates/rotates the app PIN: SHA-256(salt ‖ pin), salt stored beside it. */
    fun savePin(pin: String) {
        val salt = ByteArray(16).also { java.security.SecureRandom().nextBytes(it) }
        val saltB64 = Base64.encodeToString(salt, Base64.NO_WRAP)
        savePinHash(saltB64, pinHash(salt, pin))
    }

    /** Constant-time PIN verification. */
    fun verifyPin(pin: String): Boolean {
        val saltB64 = getPinSalt() ?: return false
        val stored = getPinHash() ?: return false
        val computed = try {
            pinHash(Base64.decode(saltB64, Base64.NO_WRAP), pin)
        } catch (e: Exception) {
            return false
        }
        return java.security.MessageDigest.isEqual(stored, computed)
    }

    private fun pinHash(salt: ByteArray, pin: String): ByteArray {
        val md = java.security.MessageDigest.getInstance("SHA-256")
        md.update(salt)
        return md.digest(pin.toByteArray(Charsets.UTF_8))
    }

    // ----------------------------------------------------------------------

    private fun getOrCreateKey(): SecretKey {
        val keyStore = KeyStore.getInstance(ANDROID_KEYSTORE).apply { load(null) }
        (keyStore.getKey(KEY_ALIAS, null) as? SecretKey)?.let { return it }
        val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, ANDROID_KEYSTORE)
        val spec = KeyGenParameterSpec.Builder(
            KEY_ALIAS,
            KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT
        )
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setKeySize(256)
            .build()
        generator.init(spec)
        return generator.generateKey()
    }

    companion object {
        private const val ANDROID_KEYSTORE = "AndroidKeyStore"
        private const val KEY_ALIAS = "pb_master_key"
        private const val TRANSFORMATION = "AES/GCM/NoPadding"
        private const val KEY_PROOF = "proof_key"
        private const val KEY_TOTP = "totp_secret"
        private const val KEY_PIN_HASH = "pin_hash"
        private const val KEY_PIN_SALT = "pin_salt"
    }
}
