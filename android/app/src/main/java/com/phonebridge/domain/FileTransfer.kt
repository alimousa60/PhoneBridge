package com.phonebridge.domain

import android.content.ContentValues
import android.content.Context
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import android.util.Base64
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FileInputStream
import java.security.MessageDigest
import java.util.UUID

/**
 * P2P file transfer over the `control` DataChannel (protocol §5.2):
 * 16KB base64 chunks, sha256 verified in `op:end`, stored in
 * `Downloads/PhoneBridge/` (MediaStore on API 29+, legacy path below).
 */
object FileTransfer {

    const val CHUNK_BYTES = FileChunker.CHUNK_BYTES
    private const val MAX_BUFFERED = 2 * 1024 * 1024 // DataChannel backpressure cap

    sealed class Event {
        data class Sent(val name: String) : Event()
        data class Received(val name: String) : Event()
        data class Failed(val reason: String) : Event()
        data class Progress(val name: String, val sentChunks: Int, val totalChunks: Int) : Event()
    }

    // ---- sender -----------------------------------------------------------

    /**
     * Streams [uri] to the desktop. [send] returns false when the DataChannel
     * buffer is full — we wait and retry (reliable ordered channel).
     */
    suspend fun send(
        context: Context,
        uri: Uri,
        send: suspend (JSONObject) -> Boolean,
    ) {
        withContext(Dispatchers.IO) {
        val resolver = context.contentResolver
        val name = queryName(resolver, uri) ?: "file.bin"
        val mime = resolver.getType(uri) ?: "application/octet-stream"
        val size = querySize(resolver, uri) ?: -1L
        val id = UUID.randomUUID().toString()

        val start = JSONObject()
            .put("t", "file").put("op", "start")
            .put("id", id).put("name", name).put("size", size)
            .put("mime", mime).put("dir", "to_pc")
        if (!sendWithRetry(start, send)) return@withContext

        val digest = MessageDigest.getInstance("SHA-256")
        var seq = 0
        var channelOpen = true
        var stream: java.io.InputStream? = null
        try {
            stream = resolver.openInputStream(uri)
            if (stream == null) {
                sendError(id, "open_failed", send)
            } else {
                val buf = ByteArray(CHUNK_BYTES)
                while (channelOpen) {
                    currentCoroutineContext().ensureActive()
                    val n = FileChunker.readChunk(stream, buf)
                    if (n < 0) break
                    if (n == 0) continue
                    digest.update(buf, 0, n)
                    val chunk = JSONObject()
                        .put("t", "file").put("op", "chunk")
                        .put("id", id).put("seq", seq)
                        .put("data", Base64.encodeToString(buf.copyOf(n), Base64.NO_WRAP))
                    if (sendWithRetry(chunk, send)) {
                        seq++
                    } else {
                        sendError(id, "channel_closed", send)
                        channelOpen = false
                    }
                }
                if (channelOpen) {
                    val sha256 = digest.digest().joinToString("") { "%02x".format(it) }
                    val end = JSONObject()
                        .put("t", "file").put("op", "end")
                        .put("id", id).put("sha256", sha256)
                    sendWithRetry(end, send)
                }
            }
        } catch (e: Exception) {
            sendError(id, "read_error", send)
        } finally {
            try {
                stream?.close()
            } catch (e: Exception) {
            }
        }
        }
    }

    private suspend fun sendWithRetry(msg: JSONObject, send: suspend (JSONObject) -> Boolean): Boolean {
        var attempts = 0
        while (true) {
            if (send(msg)) return true
            if (++attempts > 200) return false // ~10s of full buffer
            delay(50)
        }
    }

    private suspend fun sendError(id: String, reason: String, send: suspend (JSONObject) -> Boolean) {
        send(
            JSONObject()
                .put("t", "file").put("op", "error")
                .put("id", id).put("reason", reason)
        )
    }

    // ---- receiver ---------------------------------------------------------

    private class Inbound {
        val buffer = ByteArrayOutputStream()
        val digest: MessageDigest = MessageDigest.getInstance("SHA-256")
        var name = "file.bin"
        var seq = 0
    }

    private val inbound = HashMap<String, Inbound>()

    /** Handles `file.start/chunk/end/error` frames from the desktop. */
    fun onControl(
        d: JSONObject,
        context: Context,
        send: (JSONObject) -> Boolean,
        emit: (Event) -> Unit,
    ) {
        val id = d.optString("id")
        when (d.optString("op")) {
            "start" -> {
                inbound[id] = Inbound().apply { name = d.optString("name", "file.bin") }
            }

            "chunk" -> {
                val state = inbound[id] ?: return
                try {
                    val data = Base64.decode(d.optString("data"), Base64.NO_WRAP)
                    state.buffer.write(data)
                    state.digest.update(data)
                    state.seq++
                } catch (e: Exception) {
                    inbound.remove(id)
                    emit(Event.Failed("corrupt_chunk"))
                }
            }

            "end" -> {
                val state = inbound.remove(id) ?: return
                val actual = state.digest.digest().joinToString("") { "%02x".format(it) }
                val expected = d.optString("sha256")
                if (expected.isNotEmpty() && !actual.equals(expected, ignoreCase = true)) {
                    emit(Event.Failed("sha256_mismatch"))
                    send(
                        JSONObject()
                            .put("t", "file").put("op", "error")
                            .put("id", id).put("reason", "sha256_mismatch")
                    )
                    return
                }
                val bytes = state.buffer.toByteArray()
                val saved = writeToDownloads(context, sanitize(state.name), bytes)
                if (saved != null) emit(Event.Received(state.name))
                else emit(Event.Failed("storage_error"))
            }

            "error" -> {
                inbound.remove(id)
                emit(Event.Failed(d.optString("reason", "peer_error")))
            }
        }
    }

    // ---- storage ----------------------------------------------------------

    private fun sanitize(name: String): String =
        name.replace(Regex("[\\\\/:*?\"<>|]"), "_").ifEmpty { "file.bin" }

    private fun writeToDownloads(context: Context, name: String, bytes: ByteArray): String? {
        return try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                val values = ContentValues().apply {
                    put(MediaStore.Downloads.DISPLAY_NAME, name)
                    put(MediaStore.Downloads.MIME_TYPE, "application/octet-stream")
                    put(
                        MediaStore.Downloads.RELATIVE_PATH,
                        Environment.DIRECTORY_DOWNLOADS + "/PhoneBridge"
                    )
                    put(MediaStore.Downloads.IS_PENDING, 1)
                }
                val uri = context.contentResolver.insert(
                    MediaStore.Downloads.EXTERNAL_CONTENT_URI, values
                ) ?: return null
                context.contentResolver.openOutputStream(uri)?.use { it.write(bytes) }
                values.clear()
                values.put(MediaStore.Downloads.IS_PENDING, 0)
                context.contentResolver.update(uri, values, null, null)
                uri.toString()
            } else {
                @Suppress("DEPRECATION")
                val dir = File(
                    Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS),
                    "PhoneBridge"
                )
                if (!dir.exists()) dir.mkdirs()
                val file = File(dir, name)
                file.writeBytes(bytes)
                file.absolutePath
            }
        } catch (e: Exception) {
            null
        }
    }

    // ---- content resolver queries ----------------------------------------

    private fun queryName(resolver: android.content.ContentResolver, uri: Uri): String? =
        resolver.query(uri, arrayOf(android.provider.OpenableColumns.DISPLAY_NAME), null, null, null)
            ?.use { c ->
                if (c.moveToFirst()) c.getString(0) else null
            }

    private fun querySize(resolver: android.content.ContentResolver, uri: Uri): Long? =
        resolver.query(uri, arrayOf(android.provider.OpenableColumns.SIZE), null, null, null)
            ?.use { c ->
                if (c.moveToFirst()) c.getLong(0) else null
            }
}
