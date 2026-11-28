package com.phonebridge.ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.QrCodeScanner
import androidx.compose.material.icons.filled.Wifi
import androidx.compose.material3.Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import com.phonebridge.domain.models.PairQr

/**
 * Pairing screen (protocol §6): server URL + 6-digit code manual entry, or
 * scan the desktop's QR (`pb://pair?server=…&code=…&fp=…`) which pins the
 * certificate fingerprint up-front.
 */
@Composable
fun PairScreen(vm: PairViewModel = viewModel()) {
    val context = LocalContext.current
    val activity = context as MainActivity
    val state by vm.state.collectAsStateWithLifecycle()

    var server by remember { mutableStateOf("") }
    var code by remember { mutableStateOf("") }
    var qrError by remember { mutableStateOf<String?>(null) }

    // ZXing result → parse pb://pair URL → pair immediately with the pinned fp.
    DisposableEffect(activity) {
        activity.onScanResult = { text ->
            val parsed = PairQr.parse(text)
            if (parsed != null) {
                qrError = null
                server = parsed.server
                code = parsed.code
                vm.pair(parsed.server, parsed.code, parsed.fp)
            } else {
                qrError = "رمز QR غير صالح (متوقع pb://pair…)"
            }
        }
        onDispose { activity.onScanResult = null }
    }

    Column(
        modifier = Modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(24.dp),
        horizontalAlignment = Alignment.CenterHorizontally,
        verticalArrangement = Arrangement.Center,
    ) {
        Icon(
            Icons.Default.Wifi,
            contentDescription = null,
            tint = MaterialTheme.colorScheme.primary,
            modifier = Modifier.size(64.dp),
        )
        Spacer(Modifier.height(8.dp))
        Text("PhoneBridge", style = MaterialTheme.typography.headlineMedium)
        Text(
            "اقتران الجهاز مع الكمبيوتر",
            style = MaterialTheme.typography.bodyMedium,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
        Spacer(Modifier.height(24.dp))

        OutlinedTextField(
            value = server,
            onValueChange = { server = it },
            label = { Text("عنوان الخادم") },
            placeholder = { Text("https://192.168.1.5:7443") },
            singleLine = true,
            enabled = state !is PairingPendingState,
            modifier = Modifier.fillMaxWidth(),
            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri),
        )
        Spacer(Modifier.height(12.dp))
        OutlinedTextField(
            value = code,
            onValueChange = { input -> code = input.filter { it.isDigit() }.take(6) },
            label = { Text("كود الاقتران (6 أرقام)") },
            singleLine = true,
            enabled = state !is PairingPendingState,
            modifier = Modifier.fillMaxWidth(),
            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
        )

        qrError?.let {
            Spacer(Modifier.height(8.dp))
            Text(it, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall)
        }

        Spacer(Modifier.height(20.dp))
        Row(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
            OutlinedButton(
                onClick = { activity.startPairQrScan() },
                enabled = state !is PairingPendingState,
            ) {
                Icon(Icons.Default.QrCodeScanner, contentDescription = null, modifier = Modifier.size(18.dp))
                Spacer(Modifier.size(6.dp))
                Text("مسح الرمز")
            }
            Button(
                onClick = { vm.pair(server, code, fp = null) },
                enabled = state !is PairingPendingState && server.isNotBlank() && code.length == 6,
            ) {
                Text("اتصال")
            }
        }

        Spacer(Modifier.height(24.dp))
        when (val s = state) {
            is PairingIdleState -> Text(
                "امسح رمز QR المعروض على الكمبيوتر، أو أدخل العنوان والكود يدوياً.",
                textAlign = TextAlign.Center,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )

            is PairingSubmittingState -> Row(verticalAlignment = Alignment.CenterVertically) {
                CircularProgressIndicator(Modifier.size(20.dp))
                Spacer(Modifier.size(10.dp))
                Text("جارٍ الإرسال…")
            }

            is PairingPendingState -> Column(horizontalAlignment = Alignment.CenterHorizontally) {
                CircularProgressIndicator()
                Spacer(Modifier.height(12.dp))
                Text("بانتظار الموافقة", style = MaterialTheme.typography.titleMedium)
                Text(
                    "وافق على الطلب من الكمبيوتر",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                Spacer(Modifier.height(12.dp))
                OutlinedButton(onClick = { vm.reset() }) { Text("إلغاء") }
            }

            is PairingApprovedState -> Text(
                "تم الاقتران بنجاح ✓",
                color = MaterialTheme.colorScheme.primary,
            )

            is PairingRejectedState -> Column(horizontalAlignment = Alignment.CenterHorizontally) {
                Text("تم رفض الاقتران", color = MaterialTheme.colorScheme.error)
                Spacer(Modifier.height(8.dp))
                OutlinedButton(onClick = { vm.reset() }) { Text("إعادة المحاولة") }
            }

            is PairingErrorState -> Column(horizontalAlignment = Alignment.CenterHorizontally) {
                Text(s.message, color = MaterialTheme.colorScheme.error, textAlign = TextAlign.Center)
                Spacer(Modifier.height(8.dp))
                OutlinedButton(onClick = { vm.reset() }) { Text("إعادة المحاولة") }
            }
        }
    }
}

// Thin aliases so the `when` branches above stay readable without importing
// every nested PairingManager.State case.
private typealias PairingIdleState = com.phonebridge.domain.PairingManager.State.Idle
private typealias PairingSubmittingState = com.phonebridge.domain.PairingManager.State.Submitting
private typealias PairingPendingState = com.phonebridge.domain.PairingManager.State.Pending
private typealias PairingApprovedState = com.phonebridge.domain.PairingManager.State.Approved
private typealias PairingRejectedState = com.phonebridge.domain.PairingManager.State.Rejected
private typealias PairingErrorState = com.phonebridge.domain.PairingManager.State.Error
