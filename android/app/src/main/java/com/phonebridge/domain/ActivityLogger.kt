package com.phonebridge.domain

import android.content.Context
import android.content.SharedPreferences
import org.json.JSONArray
import org.json.JSONObject

/**
 * Local activity audit log (docs/04-security.md §8): pairing, session
 * start/stop, control active, MFA toggles, tls_pin_fail.
 * NEVER records user content (clipboard text, files, keystrokes).
 */
class ActivityLogger(context: Context) {

    data class Entry(val id: Long, val at: Long, val kind: String, val detail: String)

    private val prefs: SharedPreferences =
        context.getSharedPreferences("pb_activity_log", Context.MODE_PRIVATE)

    val entries: kotlinx.coroutines.flow.MutableStateFlow<List<Entry>> =
        kotlinx.coroutines.flow.MutableStateFlow(load())

    fun log(kind: String, detail: String = "") {
        val current = entries.value
        val next = (listOf(Entry(System.currentTimeMillis(), System.currentTimeMillis(), kind, detail)) + current)
            .take(MAX_ENTRIES)
        save(next)
        entries.value = next
    }

    fun clear() {
        save(emptyList())
        entries.value = emptyList()
    }

    private fun load(): List<Entry> {
        return try {
            val arr = JSONArray(prefs.getString(KEY, "[]") ?: "[]")
            (0 until arr.length()).map { i ->
                val o = arr.getJSONObject(i)
                Entry(o.getLong("id"), o.getLong("at"), o.getString("kind"), o.optString("detail"))
            }
        } catch (e: Exception) {
            emptyList()
        }
    }

    private fun save(list: List<Entry>) {
        val arr = JSONArray()
        list.forEach { e ->
            arr.put(
                JSONObject()
                    .put("id", e.id)
                    .put("at", e.at)
                    .put("kind", e.kind)
                    .put("detail", e.detail)
            )
        }
        prefs.edit().putString(KEY, arr.toString()).apply()
    }

    companion object {
        private const val KEY = "entries"
        private const val MAX_ENTRIES = 200
    }
}
