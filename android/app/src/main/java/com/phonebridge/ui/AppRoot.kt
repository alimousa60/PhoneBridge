package com.phonebridge.ui

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Cast
import androidx.compose.material.icons.filled.Computer
import androidx.compose.material.icons.filled.History
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material3.Icon
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import com.phonebridge.AppContainer

/**
 * Root: routes to Pairing until the device is paired, then a 4-tab shell.
 * Starts the presence WebSocket as soon as pairing is in place.
 */
@Composable
fun AppRoot() {
    val prefs = AppContainer.prefs
    val paired by prefs.paired.collectAsStateWithLifecycle(initialValue = false)

    LaunchedEffect(paired) {
        if (paired) AppContainer.session.startPresence()
    }

    if (paired) {
        MainShell()
    } else {
        PairScreen()
    }
}

@Composable
private fun MainShell() {
    var tab by rememberSaveable { mutableStateOf(Tab.SESSION.name) }
    val selected = remember(tab) { Tab.valueOf(tab) }

    Scaffold(
        bottomBar = {
            NavigationBar {
                Tab.values().forEach { t ->
                    NavigationBarItem(
                        selected = selected == t,
                        onClick = { tab = t.name },
                        icon = { Icon(t.icon, contentDescription = t.label) },
                        label = { Text(t.label) },
                    )
                }
            }
        },
    ) { padding ->
        Box(
            Modifier
                .fillMaxSize()
                .padding(padding),
        ) {
            when (selected) {
                Tab.SESSION -> SessionScreen()
                Tab.DEVICES -> DevicesScreen()
                Tab.SETTINGS -> SettingsScreen()
                Tab.LOG -> ActivityLogScreen()
            }
        }
    }
}

private enum class Tab(val label: String, val icon: androidx.compose.ui.graphics.vector.ImageVector) {
    SESSION("الجلسة", Icons.Default.Cast),
    DEVICES("الأجهزة", Icons.Default.Computer),
    SETTINGS("الإعدادات", Icons.Default.Settings),
    LOG("السجل", Icons.Default.History),
}
