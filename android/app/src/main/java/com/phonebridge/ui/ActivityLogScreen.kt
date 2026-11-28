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
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import com.phonebridge.AppContainer
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

class ActivityLogViewModel : androidx.lifecycle.ViewModel() {
    val entries = AppContainer.logger.entries

    fun clear() = AppContainer.logger.clear()
}

/** سجل النشاط — local audit list, never content (04-security.md §8). */
@Composable
fun ActivityLogScreen(vm: ActivityLogViewModel = viewModel()) {
    val entries by vm.entries.collectAsStateWithLifecycle()
    val timeFormat = rememberFormat()

    Column(
        Modifier
            .fillMaxSize()
            .padding(16.dp),
    ) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text("سجل النشاط", style = MaterialTheme.typography.titleLarge)
            androidx.compose.material3.TextButton(onClick = { vm.clear() }) {
                Text("مسح")
            }
        }
        Spacer(Modifier.height(8.dp))

        if (entries.isEmpty()) {
            Text("لا توجد أحداث بعد.", color = MaterialTheme.colorScheme.onSurfaceVariant)
        }

        LazyColumn(verticalArrangement = Arrangement.spacedBy(6.dp)) {
            items(entries, key = { it.id }) { e ->
                Column {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Text(kindLabel(e.kind), style = MaterialTheme.typography.bodyMedium)
                        Spacer(Modifier.width(8.dp))
                        Text(
                            timeFormat.format(Date(e.at)),
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                    if (e.detail.isNotEmpty()) {
                        Text(
                            e.detail,
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                }
            }
        }
    }
}

@Composable
private fun rememberFormat(): SimpleDateFormat =
    androidx.compose.runtime.remember {
        SimpleDateFormat("yyyy-MM-dd HH:mm:ss", Locale.ENGLISH)
    }

private fun kindLabel(kind: String): String = when (kind) {
    "pairing_join" -> "طلب اقتران"
    "pairing_approved" -> "تم الاقتران"
    "pairing_rejected" -> "رفض الاقتران"
    "pairing_error" -> "خطأ اقتران"
    "session_invite" -> "دعوة جلسة"
    "session_accept" -> "قبول الجلسة"
    "session_reject" -> "رفض الجلسة"
    "session_start" -> "بدء البث"
    "session_stop" -> "إنهاء البث"
    "control_active" -> "تفعيل التحكم"
    "device_revoke" -> "إلغاء ثقة جهاز"
    "mfa_toggle" -> "تغيير MFA"
    "tls_pin_fail" -> "فشل تثبيت الشهادة"
    "unpaired" -> "إلغاء الاقتران"
    "notification" -> "إشعار"
    "server_error" -> "خطأ خادم"
    "rest_error" -> "خطأ API"
    "ws_error" -> "خطأ اتصال"
    "rtc_error" -> "خطأ WebRTC"
    else -> kind
}
