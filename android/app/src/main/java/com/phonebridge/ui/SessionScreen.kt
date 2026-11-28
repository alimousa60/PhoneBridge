package com.phonebridge.ui

import android.app.Activity
import android.content.Context
import android.media.projection.MediaProjectionManager
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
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
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Computer
import androidx.compose.material.icons.filled.ContentPaste
import androidx.compose.material.icons.filled.FileUpload
import androidx.compose.material.icons.filled.GetApp
import androidx.compose.material.icons.filled.StopCircle
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Card
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import com.phonebridge.data.SignalingClient
import com.phonebridge.domain.SessionManager
import com.phonebridge.domain.models.StreamStats
import com.phonebridge.service.ControlAccessibilityService

/**
 * Session tab: WS status, incoming call-style invite dialog (MFA → biometric
 * or PIN → system screen-capture consent → session.accept), live stats and
 * the big red "إيقاف فوري" button while casting.
 */
@Composable
fun SessionScreen(vm: SessionViewModel = viewModel()) {
    val context = LocalContext.current
    val invite by vm.invite.collectAsStateWithLifecycle(null)
    val cast by vm.castState.collectAsStateWithLifecycle(SessionManager.CastState.Idle)
    val ws by vm.wsState.collectAsStateWithLifecycle(SignalingClient.State.DISCONNECTED)
    val stats by vm.stats.collectAsStateWithLifecycle(null)

    val snackbar = remember { SnackbarHostState() }
    LaunchedEffect(Unit) {
        vm.notice.collect { snackbar.showSnackbar(it) }
    }
    LaunchedEffect(Unit) {
        vm.clipboardReceived.collect {
            snackbar.showSnackbar("تم استلام نص من الحاسوب ونسخه للحافظة")
        }
    }
    LaunchedEffect(Unit) {
        vm.fileEvents.collect { event ->
            when (event) {
                is com.phonebridge.domain.FileTransfer.Event.Received ->
                    snackbar.showSnackbar("تم استلام الملف: ${event.name} (Downloads/PhoneBridge)")

                is com.phonebridge.domain.FileTransfer.Event.Sent ->
                    snackbar.showSnackbar("تم إرسال الملف: ${event.name}")

                is com.phonebridge.domain.FileTransfer.Event.Failed ->
                    snackbar.showSnackbar("فشل نقل الملف: ${event.reason}")

                else -> Unit
            }
        }
    }

    // Screen-capture consent (must precede MediaProjection on Android 14+).
    val mpManager = remember {
        context.getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
    }
    val consentLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { result ->
        if (result.resultCode == Activity.RESULT_OK && result.data != null) {
            vm.acceptAndStart(result.resultCode, result.data!!)
        } else {
            vm.onConsentDenied()
        }
    }

    val mfaGate = rememberMfaGate()

    // Incoming invite → full-screen call-style dialog (MFA first).
    invite?.let { inv ->
        InviteDialog(
            desktopName = inv.desktopName,
            onAccept = {
                mfaGate {
                    consentLauncher.launch(mpManager.createScreenCaptureIntent())
                }
            },
            onReject = { vm.reject() },
        )
    }

    // File picker for "إرسال ملف".
    val fileLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.OpenDocument()
    ) { uri -> uri?.let { vm.sendFile(it) } }

    Scaffold(
        snackbarHost = { SnackbarHost(snackbar) },
    ) { padding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding)
                .verticalScroll(rememberScrollState())
                .padding(16.dp),
            horizontalAlignment = Alignment.CenterHorizontally,
        ) {
            StatusRow(ws, cast)

            Spacer(Modifier.height(16.dp))

            when (cast) {
                is SessionManager.CastState.Active -> ActiveUi(
                    stats = stats,
                    onStop = vm::stopNow,
                    onSendClipboard = vm::sendClipboardToPc,
                    onRequestClipboard = vm::requestClipboardFromPc,
                    onSendFile = { fileLauncher.launch(arrayOf("*/*")) },
                )

                SessionManager.CastState.Starting -> Column(
                    horizontalAlignment = Alignment.CenterHorizontally,
                ) {
                    CircularProgressIndicator()
                    Spacer(Modifier.height(12.dp))
                    Text("جارٍ بدء المشاركة…")
                }

                SessionManager.CastState.Idle -> IdleUi(ws)
            }
        }
    }
}

@Composable
private fun StatusRow(ws: SignalingClient.State, cast: SessionManager.CastState) {
    val wsLabel = when (ws) {
        SignalingClient.State.CONNECTED -> "متصل بالخادم"
        SignalingClient.State.CONNECTING -> "جارٍ الاتصال…"
        SignalingClient.State.DISCONNECTED -> "غير متصل"
    }
    val wsColor = when (ws) {
        SignalingClient.State.CONNECTED -> Color(0xFF16A34A)
        SignalingClient.State.CONNECTING -> MaterialTheme.colorScheme.tertiary
        SignalingClient.State.DISCONNECTED -> MaterialTheme.colorScheme.error
    }
    Row(
        modifier = Modifier.fillMaxWidth(),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            StatusDot(wsColor)
            Spacer(Modifier.width(8.dp))
            Text(wsLabel, style = MaterialTheme.typography.bodyMedium)
        }
        Text(
            when (cast) {
                is SessionManager.CastState.Active -> "جارية المشاركة"
                SessionManager.CastState.Starting -> "بدء…"
                SessionManager.CastState.Idle -> "لا توجد جلسة"
            },
            style = MaterialTheme.typography.bodyMedium,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
    }
}

@Composable
internal fun StatusDot(color: Color) {
    Spacer(
        Modifier
            .size(10.dp)
            .background(color, CircleShape),
    )
}

@Composable
private fun IdleUi(ws: SignalingClient.State) {
    Column(horizontalAlignment = Alignment.CenterHorizontally) {
        Icon(
            Icons.Default.Computer,
            contentDescription = null,
            modifier = Modifier.size(72.dp),
            tint = MaterialTheme.colorScheme.onSurfaceVariant,
        )
        Spacer(Modifier.height(12.dp))
        Text("جاهز لمشاركة الشاشة", style = MaterialTheme.typography.titleLarge)
        Spacer(Modifier.height(6.dp))
        Text(
            if (ws == SignalingClient.State.CONNECTED) {
                "ابدأ الجلسة من الكمبيوتر — سيظهر طلب قبول هنا."
            } else {
                "في انتظار الاتصال بالخادم…"
            },
            textAlign = TextAlign.Center,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
        Spacer(Modifier.height(24.dp))
        ControlStatusCard()
    }
}

@Composable
private fun ControlStatusCard() {
    val controlActive by ControlAccessibilityService.isActive.collectAsStateWithLifecycle(false)
    Card(Modifier.fillMaxWidth()) {
        Row(
            modifier = Modifier.padding(16.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Column(Modifier.weight(1f)) {
                Text("التحكم عن بُعد", style = MaterialTheme.typography.titleMedium)
                Text(
                    if (controlActive) "خدمة التحكم مفعّلة ✓" else "خدمة التحكم معطّلة",
                    style = MaterialTheme.typography.bodySmall,
                    color = if (controlActive) Color(0xFF16A34A)
                    else MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }
        }
    }
}

@Composable
private fun ActiveUi(
    stats: StreamStats?,
    onStop: () -> Unit,
    onSendClipboard: () -> Unit,
    onRequestClipboard: () -> Unit,
    onSendFile: () -> Unit,
) {
    Card(Modifier.fillMaxWidth()) {
        Column(Modifier.padding(16.dp)) {
            Text("إحصاءات البث", style = MaterialTheme.typography.titleMedium)
            Spacer(Modifier.height(8.dp))
            if (stats == null) {
                Text("…", color = MaterialTheme.colorScheme.onSurfaceVariant)
            } else {
                StatLine("معدل الإطارات", "${stats.fps} fps")
                StatLine("زمن الاستجابة", formatMs(stats.rttMs))
                StatLine("سرعة الإرسال", "${stats.bitrateKbps} kbps")
                StatLine("البطارية", "${stats.battery}%" + if (stats.charging) " (يشحن)" else "")
                StatLine("الشبكة", "${stats.net} · ${formatMs(stats.netRttMs)}")
                StatLine("فقد الحزم", "%.1f%%".format(stats.lostPct))
                StatLine("الدقة", "${stats.width}×${stats.height}")
            }
        }
    }

    Spacer(Modifier.height(16.dp))

    // إيقاف فوري — tears down projection + RTC immediately.
    Button(
        onClick = onStop,
        modifier = Modifier
            .fillMaxWidth()
            .height(64.dp),
        colors = ButtonDefaults.buttonColors(containerColor = Color(0xFFDC2626)),
    ) {
        Icon(Icons.Default.StopCircle, contentDescription = null, modifier = Modifier.size(28.dp))
        Spacer(Modifier.width(10.dp))
        Text("إيقاف فوري", fontSize = 20.sp, fontWeight = FontWeight.Bold)
    }

    Spacer(Modifier.height(16.dp))

    Row(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
        OutlinedButton(onClick = onSendClipboard, modifier = Modifier.weight(1f)) {
            Icon(Icons.Default.ContentPaste, contentDescription = null, modifier = Modifier.size(18.dp))
            Spacer(Modifier.width(6.dp))
            Text("إرسال إلى الكمبيوتر")
        }
        OutlinedButton(onClick = onRequestClipboard, modifier = Modifier.weight(1f)) {
            Icon(Icons.Default.GetApp, contentDescription = null, modifier = Modifier.size(18.dp))
            Spacer(Modifier.width(6.dp))
            Text("استقبال")
        }
    }
    Spacer(Modifier.height(12.dp))
    OutlinedButton(onClick = onSendFile, modifier = Modifier.fillMaxWidth()) {
        Icon(Icons.Default.FileUpload, contentDescription = null, modifier = Modifier.size(18.dp))
        Spacer(Modifier.width(6.dp))
        Text("إرسال ملف")
    }
}

@Composable
private fun StatLine(label: String, value: String) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .padding(vertical = 2.dp),
        horizontalArrangement = Arrangement.SpaceBetween,
    ) {
        Text(label, color = MaterialTheme.colorScheme.onSurfaceVariant)
        Text(value, fontWeight = FontWeight.Medium)
    }
}

private fun formatMs(ms: Long): String =
    if (ms < 0) "—" else "$ms ms"

/** Full-screen incoming-call style invite (§4.2 `session.invite`). */
@Composable
private fun InviteDialog(
    desktopName: String,
    onAccept: () -> Unit,
    onReject: () -> Unit,
) {
    Dialog(
        onDismissRequest = { /* must choose accept/reject */ },
        properties = DialogProperties(
            usePlatformDefaultWidth = false,
            decorFitsSystemWindows = true,
        ),
    ) {
        Surface(
            modifier = Modifier.fillMaxSize(),
            color = MaterialTheme.colorScheme.background,
        ) {
            Column(
                modifier = Modifier
                    .fillMaxSize()
                    .padding(32.dp),
                horizontalAlignment = Alignment.CenterHorizontally,
                verticalArrangement = Arrangement.Center,
            ) {
                Icon(
                    Icons.Default.Computer,
                    contentDescription = null,
                    modifier = Modifier.size(96.dp),
                    tint = MaterialTheme.colorScheme.primary,
                )
                Spacer(Modifier.height(24.dp))
                Text("طلب مشاركة الشاشة", style = MaterialTheme.typography.headlineSmall)
                Spacer(Modifier.height(8.dp))
                Text(
                    desktopName,
                    style = MaterialTheme.typography.headlineMedium,
                    fontWeight = FontWeight.Bold,
                )
                Spacer(Modifier.height(8.dp))
                Text(
                    "يرجى القبول لبدء العرض على الكمبيوتر",
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    textAlign = TextAlign.Center,
                )
                Spacer(Modifier.height(40.dp))
                Button(
                    onClick = onAccept,
                    modifier = Modifier
                        .fillMaxWidth()
                        .height(64.dp),
                ) {
                    Text("قبول", fontSize = 22.sp, fontWeight = FontWeight.Bold)
                }
                Spacer(Modifier.height(16.dp))
                OutlinedButton(
                    onClick = onReject,
                    modifier = Modifier
                        .fillMaxWidth()
                        .height(56.dp),
                ) {
                    Text("رفض", fontSize = 18.sp)
                }
            }
        }
    }
}
