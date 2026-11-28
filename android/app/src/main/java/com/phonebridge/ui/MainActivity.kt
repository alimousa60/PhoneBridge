package com.phonebridge.ui

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import androidx.activity.compose.setContent
import androidx.activity.result.ActivityResultLauncher
import androidx.activity.result.contract.ActivityResultContracts
import androidx.core.content.ContextCompat
import androidx.fragment.app.FragmentActivity
import com.google.zxing.integration.android.IntentIntegrator

/**
 * Single activity (FragmentActivity — required by androidx.biometric).
 * Hosts all Compose screens and receives ZXing scan results.
 */
class MainActivity : FragmentActivity() {

    /** Set by PairScreen while it is active; receives raw QR contents. */
    var onScanResult: ((String) -> Unit)? = null

    private lateinit var cameraPermissionLauncher: ActivityResultLauncher<String>
    private lateinit var notificationsPermissionLauncher: ActivityResultLauncher<String>

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)

        cameraPermissionLauncher =
            registerForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
                if (granted) launchScanner()
            }
        notificationsPermissionLauncher =
            registerForActivityResult(ActivityResultContracts.RequestPermission()) { }

        requestNotificationPermissionIfNeeded()

        setContent {
            PhoneBridgeTheme {
                AppRoot()
            }
        }
    }

    /** Called by PairScreen: scan a pairing QR (requesting CAMERA if needed). */
    fun startPairQrScan() {
        if (ContextCompat.checkSelfPermission(this, Manifest.permission.CAMERA) ==
            PackageManager.PERMISSION_GRANTED
        ) {
            launchScanner()
        } else {
            cameraPermissionLauncher.launch(Manifest.permission.CAMERA)
        }
    }

    private fun launchScanner() {
        IntentIntegrator(this).apply {
            setDesiredBarcodeFormats(IntentIntegrator.QR_CODE)
            setPrompt("وجّه الكاميرا نحو رمز QR الاقتران")
            setBeepEnabled(false)
            setOrientationLocked(true)
            initiateScan()
        }
    }

    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        if (requestCode == IntentIntegrator.REQUEST_CODE) {
            val result = IntentIntegrator.parseActivityResult(requestCode, resultCode, data)
            if (result != null && result.contents != null) {
                onScanResult?.invoke(result.contents)
                return
            }
        }
        @Suppress("DEPRECATION")
        super.onActivityResult(requestCode, resultCode, data)
    }

    private fun requestNotificationPermissionIfNeeded() {
        if (Build.VERSION.SDK_INT >= 33 &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) !=
            PackageManager.PERMISSION_GRANTED
        ) {
            notificationsPermissionLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
        }
    }
}
