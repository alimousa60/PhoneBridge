package com.phonebridge.service

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat
import com.phonebridge.R
import com.phonebridge.domain.SessionManager
import com.phonebridge.ui.MainActivity

/**
 * Foreground service hosting the MediaProjection (ADR: `foregroundServiceType=
 * "mediaProjection"`, Android 14+ requires the FGS running *before*
 * `getMediaProjection`). Persistent Arabic notification with an
 * "إيقاف المشاركة" action that triggers the <1s immediate stop.
 *
 * The service itself does not create the `MediaProjection`: it only guarantees
 * the FGS is up, then hands the consent `Intent` to [SessionManager], whose
 * `ScreenCapturerAndroid` performs `getMediaProjection` and owns its teardown.
 */
class ScreenCaptureService : Service() {

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                SessionManagerStop.stop()
                endCapture()
                return START_NOT_STICKY
            }

            ACTION_START -> {
                createChannel()
                startAsForeground()

                val resultCode = intent.getIntExtra(EXTRA_RESULT_CODE, 0)
                val data: android.content.Intent? =
                    if (Build.VERSION.SDK_INT >= 33) {
                        intent.getParcelableExtra(EXTRA_RESULT_DATA, android.content.Intent::class.java)
                    } else {
                        @Suppress("DEPRECATION")
                        intent.getParcelableExtra(EXTRA_RESULT_DATA)
                    }
                if (data == null || resultCode != android.app.Activity.RESULT_OK) {
                    endCapture()
                    return START_NOT_STICKY
                }
                try {
                    // FGS is now running (Android 14 ordering). The capturer itself
                    // calls getMediaProjection(RESULT_OK, data) and owns/stops it.
                    SessionManagerRef.get()?.let { session ->
                        session.attachService(this)
                        session.onProjectionReady(data)
                    } ?: run {
                        endCapture()
                    }
                } catch (e: SecurityException) {
                    // Consent/FGS race on Android 14+ — abort cleanly.
                    endCapture()
                } catch (e: Exception) {
                    endCapture()
                }
                return START_NOT_STICKY
            }

            else -> {
                endCapture()
                return START_NOT_STICKY
            }
        }
    }

    private fun startAsForeground() {
        val notification = buildNotification()
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            startForeground(
                NOTIF_ID,
                notification,
                ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION,
            )
        } else {
            startForeground(NOTIF_ID, notification)
        }
    }

    /** Stops projection hosting (called on session teardown). */
    fun endCapture() {
        try {
            stopForeground(true)
        } catch (e: Exception) {
        }
        stopSelf()
    }

    override fun onDestroy() {
        SessionManagerRef.get()?.detachService(this)
        super.onDestroy()
    }

    private fun buildNotification(): Notification {
        val stopIntent = PendingIntent.getService(
            this, 1,
            Intent(this, ScreenCaptureService::class.java).setAction(ACTION_STOP),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
        )
        val contentIntent = PendingIntent.getActivity(
            this, 2,
            Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
        )
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_stat_phone)
            .setContentTitle(getString(R.string.session_notification_title))
            .setContentText(getString(R.string.session_notification_text))
            .setOngoing(true)
            .setPriority(NotificationCompat.PRIORITY_LOW)
            .setContentIntent(contentIntent)
            .addAction(R.drawable.ic_stat_phone, getString(R.string.stop_sharing), stopIntent)
            .build()
    }

    private fun createChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val channel = NotificationChannel(
                CHANNEL_ID,
                getString(R.string.session_notification_channel),
                NotificationManager.IMPORTANCE_LOW,
            ).apply { setShowBadge(false) }
            (getSystemService(NotificationManager::class.java))
                ?.createNotificationChannel(channel)
        }
    }

    companion object {
        const val ACTION_START = "com.phonebridge.action.START_CAPTURE"
        const val ACTION_STOP = "com.phonebridge.action.STOP_CAPTURE"
        const val EXTRA_RESULT_CODE = "result_code"
        const val EXTRA_RESULT_DATA = "result_data"
        const val CHANNEL_ID = "pb_capture"
        const val NOTIF_ID = 1001

        fun start(context: Context, resultCode: Int, data: Intent) {
            val intent = Intent(context, ScreenCaptureService::class.java)
                .setAction(ACTION_START)
                .putExtra(EXTRA_RESULT_CODE, resultCode)
                .putExtra(EXTRA_RESULT_DATA, data)
            context.startForegroundService(intent)
        }
    }
}

/** Indirections so the service compiles without a hard init-order dependency. */
private object SessionManagerRef {
    fun get(): com.phonebridge.domain.SessionManager? =
        com.phonebridge.AppContainer.sessionOrNull()
}

private object SessionManagerStop {
    fun stop() {
        com.phonebridge.AppContainer.sessionOrNull()?.stopSession("user")
    }
}
