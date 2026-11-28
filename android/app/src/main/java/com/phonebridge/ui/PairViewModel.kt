package com.phonebridge.ui

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.phonebridge.AppContainer
import kotlinx.coroutines.launch

class PairViewModel : ViewModel() {

    val state = AppContainer.pairing.state

    fun pair(server: String, code: String, fp: String?) {
        viewModelScope.launch {
            AppContainer.pairing.startPairing(server.trim(), code.trim(), fp)
        }
    }

    fun reset() = AppContainer.pairing.reset()
}
