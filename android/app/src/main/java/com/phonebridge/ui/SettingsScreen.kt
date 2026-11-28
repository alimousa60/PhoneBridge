package com.phonebridge.ui

import android.content.Intent
import android.provider.Settings as AndroidSettings
import androidx.biometric.BiometricManager
import androidx.compose.foundation.Image
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import com.journeyapps.barcodescanner.BarcodeEncoder
import com.google.zxing.BarcodeFormat
import com.phonebridge.data.TotpGenerator

/**
 * Settings: server + pin info, TOTP (setup QR + live 30s code ring),
 * local MFA gates (biometric / PIN), accessibility service toggle, unpair.
 */
@Composable
fun SettingsScreen(vm: SettingsViewModel = viewModel()) {
    val context = LocalContext.current
    val serverUrl by vm.serverUrl.collectAsStateWithLifecycle()
    val serverFp by vm.serverFp.collectAsStateWithLifecycle()
    val totpSecret by vm.totpSecret.collectAsStateWithLifecycle()
    val hasPin by vm.hasPin.collectAsStateWithLifecycle()
    val biometric by vm.biometricEnabled.collectAsStateWithLifecycle(false)
    val pinEnabled by vm.pinEnabled.collectAsStateWithLifecycle(false)
    val controlActive by vm.controlActive.collectAsStateWithLifecycle(false)
    val busy by vm.busy.collectAsStateWithLifecycle(false)

    var totpCode by remember { mutableStateOf("") }
    var codeInput by remember { mutableStateOf("") }
    var showQr by remember { mutableStateOf(false) }
    var showPinCreate by remember { mutableStateOf(false) }
    var showUnpairConfirm by remember { mutableStateOf(false) }
    var codeRingProgress by remember { mutableStateOf(0f) }

    LaunchedEffect(Unit) {
        vm.message.collect { android.widget.Toast.makeText(context, it, android.widget.Toast.LENGTH_SHORT).show() }
    }

    // Live TOTP code + 30s ring (so the desktop user can type it at session start).
    LaunchedEffect(totpSecret) {
        val secret = totpSecret ?: return@LaunchedEffect
        while (true) {
            totpCode = TotpGenerator.generate(secret)
            codeRingProgress = TotpGenerator.progress()
            kotlinx.coroutines.delay(500)
        }
    }

    if (showPinCreate) {
        PinDialog(
            title = if (hasPin) "رمز PIN جديد" else "إنشاء رمز PIN",
            error = null,
            onConfirm = { pin ->
                vm.createPin(pin)
                showPinCreate = false
            },
            onDismiss = { showPinCreate = false },
        )
    }

    if (showUnpairConfirm) {
        androidx.compose.material3.AlertDialog(
            onDismissRequest = { showUnpairConfirm = false },
            title = { Text("إلغاء الاقتران") },
            text = { Text("سيتم حذف مفتاح الجهاز وبصمة الخادم — ستحتاج للاقتران من جديد.") },
            confirmButton = {
                Button(onClick = {
                    vm.unpair()
                    showUnpairConfirm = false
                }) { Text("إلغاء الاقتران") }
            },
            dismissButton = {
                OutlinedButton(onClick = { showUnpairConfirm = false }) { Text("تراجع") }
            },
        )
    }

    Column(
        Modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        // ---- server ----
        Card(Modifier.fillMaxWidth()) {
            Column(Modifier.padding(16.dp)) {
                Text("الخادم", style = MaterialTheme.typography.titleMedium)
                Spacer(Modifier.height(6.dp))
                Text(
                    serverUrl.ifEmpty { "غير مضبوط" },
                    style = MaterialTheme.typography.bodyMedium,
                )
                if (serverFp.isNotEmpty()) {
                    Text(
                        "بصمة الشهادة: ${serverFp.take(16)}…",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                }
                Spacer(Modifier.height(8.dp))
                TextButton(onClick = { showUnpairConfirm = true }) {
                    Text("إلغاء الاقتران", color = MaterialTheme.colorScheme.error)
                }
            }
        }

        // ---- TOTP ----
        Card(Modifier.fillMaxWidth()) {
            Column(Modifier.padding(16.dp), horizontalAlignment = Alignment.CenterHorizontally) {
                Text(
                    "التحقق الثنائي (TOTP)",
                    style = MaterialTheme.typography.titleMedium,
                    modifier = Modifier.fillMaxWidth(),
                )
                Spacer(Modifier.height(8.dp))

                if (totpSecret == null) {
                    Text(
                        "فعّل التحقق الثنائي ليطلب الحاسوب رمزاً عند بدء كل جلسة.",
                        style = MaterialTheme.typography.bodySmall,
                        textAlign = TextAlign.Center,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                    Spacer(Modifier.height(8.dp))
                    Button(onClick = { vm.setupTotp() }, enabled = !busy) {
                        Text(if (busy) "…" else "إعداد التحقق الثنائي")
                    }
                } else {
                    LiveTotpRing(code = totpCode, progress = codeRingProgress)
                    Spacer(Modifier.height(6.dp))
                    Text(
                        "الرمز الحالي صالح 30 ثانية",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                    Spacer(Modifier.height(8.dp))

                    if (showQr) {
                        QrImage(vm.otpauthUri(totpSecret!!))
                        Spacer(Modifier.height(4.dp))
                        Text(
                            "السرّ: ${totpSecret!!}",
                            style = MaterialTheme.typography.bodySmall,
                            textAlign = TextAlign.Center,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    } else {
                        TextButton(onClick = { showQr = true }) { Text("إظهار رمز QR والسرّ") }
                    }

                    Spacer(Modifier.height(8.dp))
                    HorizontalDivider()
                    Spacer(Modifier.height(8.dp))

                    OutlinedTextField(
                        value = codeInput,
                        onValueChange = { input -> codeInput = input.filter { it.isDigit() }.take(6) },
                        label = { Text("رمز من التطبيق للمصادقة") },
                        singleLine = true,
                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                        modifier = Modifier.fillMaxWidth(),
                    )
                    Spacer(Modifier.height(8.dp))
                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        Button(
                            onClick = { vm.enableTotp(codeInput); codeInput = "" },
                            enabled = !busy && codeInput.length == 6,
                            modifier = Modifier.weight(1f),
                        ) { Text("تفعيل") }
                        OutlinedButton(
                            onClick = { vm.disableTotp(codeInput); codeInput = "" },
                            enabled = !busy && codeInput.length == 6,
                            modifier = Modifier.weight(1f),
                        ) { Text("تعطيل") }
                    }
                }
            }
        }

        // ---- local MFA gates ----
        Card(Modifier.fillMaxWidth()) {
            Column(Modifier.padding(16.dp)) {
                Text("أمان التطبيق", style = MaterialTheme.typography.titleMedium)
                Spacer(Modifier.height(4.dp))
                Text(
                    "اطلب التحقق قبل قبول جلسة جديدة.",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                Spacer(Modifier.height(4.dp))

                val biometricAvailable = remember {
                    BiometricManager.from(context)
                        .canAuthenticate(BiometricManager.Authenticators.BIOMETRIC_STRONG) ==
                        BiometricManager.BIOMETRIC_SUCCESS
                }

                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Column(Modifier.weight(1f)) {
                        Text("بصمة / وجه")
                        if (!biometricAvailable) {
                            Text(
                                "لا توجد بصمة مسجّلة على الجهاز",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                    }
                    Switch(
                        checked = biometric,
                        enabled = biometricAvailable,
                        onCheckedChange = { vm.setBiometric(it) },
                    )
                }

                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Column(Modifier.weight(1f)) {
                        Text("رمز PIN داخل التطبيق")
                        if (hasPin) {
                            Text(
                                "محفوظ كـ SHA-256+salt داخل Keystore",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                    }
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        if (hasPin) {
                            TextButton(onClick = { showPinCreate = true }) { Text("تغيير") }
                        }
                        Switch(
                            checked = pinEnabled,
                            onCheckedChange = { enabled ->
                                if (enabled && !hasPin) showPinCreate = true
                                else vm.setPinEnabled(enabled)
                            },
                        )
                    }
                }
            }
        }

        // ---- accessibility ----
        Card(Modifier.fillMaxWidth()) {
            Column(Modifier.padding(16.dp)) {
                Text("التحكم عن بُعد", style = MaterialTheme.typography.titleMedium)
                Spacer(Modifier.height(6.dp))
                Text(
                    if (controlActive) "الخدمة مفعّلة ✓" else "الخدمة معطّلة",
                    color = if (controlActive) Color(0xFF16A34A)
                    else MaterialTheme.colorScheme.onSurfaceVariant,
                )
                Spacer(Modifier.height(8.dp))
                OutlinedButton(
                    onClick = {
                        context.startActivity(
                            Intent(AndroidSettings.ACTION_ACCESSIBILITY_SETTINGS)
                                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK),
                        )
                    },
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    Text("فتح إعدادات الوصول")
                }
            }
        }

        Text(
            "PhoneBridge v1.0.0 — يعمل داخل الشبكة المحلية فقط",
            style = MaterialTheme.typography.bodySmall,
            textAlign = TextAlign.Center,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.fillMaxWidth(),
        )
    }
}

@Composable
private fun LiveTotpRing(code: String, progress: Float) {
    Box(contentAlignment = Alignment.Center) {
        CircularProgressIndicator(
            progress = progress,
            modifier = Modifier.size(104.dp),
            strokeWidth = 6.dp,
            color = MaterialTheme.colorScheme.primary,
            trackColor = MaterialTheme.colorScheme.surfaceVariant,
        )
        Column(horizontalAlignment = Alignment.CenterHorizontally) {
            Text(
                code.ifEmpty { "······" },
                fontSize = 24.sp,
                fontWeight = FontWeight.Bold,
                letterSpacing = 2.sp,
            )
            Text(
                "${(30 - (progress * 30).toInt()).coerceIn(0, 30)} ث",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
    }
}

@Composable
private fun QrImage(uri: String) {
    val bitmap = remember(uri) {
        try {
            BarcodeEncoder().encodeBitmap(uri, BarcodeFormat.QR_CODE, 360, 360)
        } catch (e: Exception) {
            null
        }
    }
    bitmap?.let {
        Image(
            bitmap = it.asImageBitmap(),
            contentDescription = "رمز QR للتحقق الثنائي",
            modifier = Modifier.size(240.dp),
        )
    }
}
