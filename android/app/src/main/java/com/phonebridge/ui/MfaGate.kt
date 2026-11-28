package com.phonebridge.ui

import androidx.biometric.BiometricManager
import androidx.biometric.BiometricPrompt
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Button
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.core.content.ContextCompat
import androidx.fragment.app.FragmentActivity
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.phonebridge.AppContainer

/**
 * MFA gate (docs/04-security.md §3.4): biometric prompt when enabled and
 * enrolled, in-app PIN (4–6 digits) as fallback, immediate pass when MFA is
 * off. Returns a callback-style trigger used before accepting a session.
 */
@Composable
fun rememberMfaGate(): (onSuccess: () -> Unit) -> Unit {
    val context = LocalContext.current
    val activity = context as FragmentActivity

    var pendingAction by remember { mutableStateOf<(() -> Unit)?>(null) }
    var showPin by remember { mutableStateOf(false) }
    var pinError by remember { mutableStateOf<String?>(null) }

    val biometricEnabled by AppContainer.prefs.biometricEnabled
        .collectAsStateWithLifecycle(initialValue = false)
    val pinEnabled by AppContainer.prefs.pinEnabled
        .collectAsStateWithLifecycle(initialValue = false)

    if (showPin) {
        PinDialog(
            error = pinError,
            onConfirm = { pin ->
                if (AppContainer.secure.verifyPin(pin)) {
                    showPin = false
                    pinError = null
                    val action = pendingAction
                    pendingAction = null
                    action?.invoke()
                } else {
                    pinError = "رمز PIN غير صحيح"
                }
            },
            onDismiss = {
                showPin = false
                pinError = null
                pendingAction = null
            },
        )
    }

    return { onSuccess ->
        val needsMfa = biometricEnabled || pinEnabled
        if (!needsMfa) {
            onSuccess()
        } else if (biometricEnabled && canUseBiometrics(activity)) {
            authenticateBiometric(activity, onSuccess) {
                // Hardware/enrollment unavailable → PIN fallback when set.
                if (pinEnabled) {
                    pendingAction = onSuccess
                    pinError = null
                    showPin = true
                }
            }
        } else if (pinEnabled) {
            pendingAction = onSuccess
            pinError = null
            showPin = true
        } else {
            // MFA requested but nothing enrolled — never lock the user out.
            onSuccess()
        }
    }
}

private fun canUseBiometrics(activity: FragmentActivity): Boolean =
    BiometricManager.from(activity)
        .canAuthenticate(BiometricManager.Authenticators.BIOMETRIC_STRONG) ==
        BiometricManager.BIOMETRIC_SUCCESS

private fun authenticateBiometric(
    activity: FragmentActivity,
    onSuccess: () -> Unit,
    onUnavailable: () -> Unit,
) {
    val executor = ContextCompat.getMainExecutor(activity)
    val prompt = BiometricPrompt(
        activity,
        executor,
        object : BiometricPrompt.AuthenticationCallback() {
            override fun onAuthenticationSucceeded(result: BiometricPrompt.AuthenticationResult) {
                onSuccess()
            }

            override fun onAuthenticationError(errorCode: Int, errString: CharSequence) {
                when (errorCode) {
                    BiometricPrompt.ERROR_NO_BIOMETRICS,
                    BiometricPrompt.ERROR_HW_UNAVAILABLE,
                    BiometricPrompt.ERROR_HW_NOT_PRESENT,
                    -> onUnavailable()

                    // ERROR_NEGATIVE_BUTTON / ERROR_USER_CANCELED → user aborted: do nothing.
                }
            }
        },
    )
    val info = BiometricPrompt.PromptInfo.Builder()
        .setTitle("التحقق الأمني")
        .setSubtitle("أكّد هويتك قبل متابعة الجلسة")
        .setNegativeButtonText("إلغاء")
        .build()
    prompt.authenticate(info)
}

@Composable
fun PinDialog(
    title: String = "أدخل رمز PIN",
    error: String?,
    onConfirm: (String) -> Unit,
    onDismiss: () -> Unit,
) {
    var pin by remember { mutableStateOf("") }

    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(title) },
        text = {
            androidx.compose.foundation.layout.Column {
                OutlinedTextField(
                    value = pin,
                    onValueChange = { input -> pin = input.filter { it.isDigit() }.take(6) },
                    label = { Text("4–6 أرقام") },
                    singleLine = true,
                    visualTransformation = PasswordVisualTransformation(),
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.NumberPassword),
                    isError = error != null,
                    supportingText = error?.let { { Text(it) } },
                )
            }
        },
        confirmButton = {
            Button(
                onClick = { onConfirm(pin) },
                enabled = pin.length in 4..6,
            ) { Text("تأكيد") }
        },
        dismissButton = {
            OutlinedButton(onClick = onDismiss) { Text("إلغاء") }
        },
    )
}
