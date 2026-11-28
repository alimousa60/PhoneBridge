package com.phonebridge.service

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.app.NotificationManager
import android.content.ClipData
import android.content.ClipboardManager
import android.graphics.Path
import android.os.Handler
import android.os.Looper
import android.util.SparseArray
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import com.phonebridge.R
import kotlinx.coroutines.flow.MutableStateFlow
import org.json.JSONObject

/**
 * Remote control executor (ADR-8): `dispatchGesture` for touch/scroll,
 * `ACTION_SET_TEXT` for text, global actions for BACK/HOME/RECENTS/POWER.
 * Runs gestures on the main thread through a serialized queue so an ongoing
 * gesture is never interrupted mid-dispatch.
 *
 * Limits (documented): VOLUME_UP/VOLUME_DOWN/DELETE/MEDIA_PLAY_PAUSE have no
 * AccessibilityService equivalent and are ignored; multi-touch approximates
 * per-pointer strokes; ENTER clicks the focused node when clickable (the
 * platform has no ACTION_IME_ENTER constant).
 */
class ControlAccessibilityService : AccessibilityService() {

    /** Protocol `i` → last normalized-independent pixel position + moved flag. */
    private class Pointer(var x: Float, var y: Float, var moved: Boolean)

    private val pointers = SparseArray<Pointer>()
    private val mainHandler = Handler(Looper.getMainLooper())
    private val gestureQueue = ArrayDeque<GestureDescription>()
    private var dispatching = false

    override fun onServiceConnected() {
        instance = this
        isActive.value = true
        showNotification()
    }

    override fun onDestroy() {
        if (instance === this) {
            instance = null
            isActive.value = false
            cancelNotification()
        }
        super.onDestroy()
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) {}

    override fun onInterrupt() {}

    // ---- entry point (any thread) ----------------------------------------

    fun handleControl(msg: JSONObject) {
        mainHandler.post { execute(msg) }
    }

    private fun execute(msg: JSONObject) {
        when (msg.optString("t")) {
            "touch" -> onTouch(msg)
            "key" -> onKey(msg.optString("k"))
            "text" -> onText(msg.optString("v"))
            "scroll" -> onScroll(msg)
        }
    }

    // ---- touch (§5.1 normalized x,y 0..1 → screen pixels) -----------------

    private fun onTouch(msg: JSONObject) {
        val id = msg.optInt("i", 0)
        val event = msg.optString("e")
        val metrics = resources.displayMetrics
        val (x, y) = TouchMapper.toPixels(
            msg.optDouble("x", 0.0),
            msg.optDouble("y", 0.0),
            metrics.widthPixels,
            metrics.heightPixels,
        )

        when (event) {
            "down" -> pointers.put(id, Pointer(x, y, false))

            "move" -> {
                val p = pointers.get(id) ?: run {
                    pointers.put(id, Pointer(x, y, false))
                    return
                }
                enqueueStroke(id, p.x, p.y, x, y)
                p.x = x
                p.y = y
                p.moved = true
            }

            "up" -> {
                val p = pointers.get(id)
                pointers.remove(id)
                if (p == null) {
                    // No matching down — treat as tap at release point.
                    enqueueTap(x, y)
                } else if (!p.moved) {
                    enqueueTap(p.x, p.y)
                } else {
                    enqueueStroke(id, p.x, p.y, x, y)
                }
            }
        }
    }

    private fun enqueueTap(x: Float, y: Float) {
        val path = Path().apply { moveTo(x, y) }
        enqueue(
            GestureDescription.Builder()
                .addStroke(GestureDescription.StrokeDescription(path, 0, TAP_MS))
                .build()
        )
    }

    private fun enqueueStroke(id: Int, x0: Float, y0: Float, x1: Float, y1: Float) {
        // One gesture per event batch; only pointers that moved get a stroke
        // (stationary pointers are re-sent as zero-length paths).
        val path = Path().apply {
            moveTo(x0, y0)
            lineTo(x1, y1)
        }
        enqueue(
            GestureDescription.Builder()
                .addStroke(GestureDescription.StrokeDescription(path, 0, MOVE_MS))
                .build()
        )
    }

    /** Serializes gestures: dispatch → complete → next (never interrupts). */
    private fun enqueue(gesture: GestureDescription) {
        if (gestureQueue.size >= MAX_QUEUED) gestureQueue.removeFirst()
        gestureQueue.addLast(gesture)
        pumpQueue()
    }

    private fun pumpQueue() {
        if (dispatching || gestureQueue.isEmpty()) return
        val gesture = gestureQueue.removeFirst()
        dispatching = true
        val ok = dispatchGesture(
            gesture,
            object : GestureResultCallback() {
                override fun onCompleted(gestureDescription: GestureDescription?) {
                    dispatching = false
                    pumpQueue()
                }

                override fun onCancelled(gestureDescription: GestureDescription?) {
                    dispatching = false
                    pumpQueue()
                }
            },
            mainHandler,
        )
        if (!ok) {
            dispatching = false
        }
    }

    // ---- scroll -----------------------------------------------------------

    private fun onScroll(msg: JSONObject) {
        val metrics = resources.displayMetrics
        val dx = msg.optDouble("dx", 0.0).toFloat()
        val dy = msg.optDouble("dy", 0.0).toFloat()
        val cx = metrics.widthPixels / 2f
        val cy = metrics.heightPixels / 2f
        val (endX, endY) = TouchMapper.scrollEnd(
            cx, cy, dx, dy, metrics.widthPixels, metrics.heightPixels,
        )
        val path = Path().apply {
            moveTo(cx, cy)
            lineTo(endX, endY)
        }
        enqueue(
            GestureDescription.Builder()
                .addStroke(GestureDescription.StrokeDescription(path, 0, SCROLL_MS))
                .build()
        )
    }

    // ---- text (§5.1 `text`) ----------------------------------------------

    private fun onText(text: String) {
        val node = findFocusedInput() ?: run {
            // Fallback: put it on the clipboard so the user can paste.
            setClipboard(text)
            return
        }
        val args = android.os.Bundle().apply {
            putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, text)
        }
        if (!node.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)) {
            setClipboard(text)
            node.performAction(AccessibilityNodeInfo.ACTION_PASTE)
        }
    }

    private fun findFocusedInput(): AccessibilityNodeInfo? {
        val root = rootInActiveWindow ?: return null
        root.findFocus(AccessibilityNodeInfo.FOCUS_INPUT)?.let { focused ->
            if (focused.isEditable || focused.isFocused) return focused
        }
        // Fallback traversal for OEM quirks.
        val stack = ArrayDeque<AccessibilityNodeInfo>().apply { add(root) }
        while (stack.isNotEmpty()) {
            val n = stack.removeFirst()
            if (n.isFocused && n.isEditable) return n
            for (i in 0 until n.childCount) n.getChild(i)?.let { stack.add(it) }
        }
        return null
    }

    private fun setClipboard(text: String) {
        val cm = getSystemService(ClipboardManager::class.java) ?: return
        cm.setPrimaryClip(ClipData.newPlainText("PhoneBridge", text))
    }

    // ---- keys (§5.1 `key`) -----------------------------------------------

    private fun onKey(k: String) {
        when (k) {
            "BACK", "ESC" -> performGlobalAction(GLOBAL_ACTION_BACK)
            "HOME" -> performGlobalAction(GLOBAL_ACTION_HOME)
            "RECENTS" -> performGlobalAction(GLOBAL_ACTION_RECENTS)
            "POWER" -> performGlobalAction(GLOBAL_ACTION_POWER_DIALOG)
            "ENTER" -> {
                // The platform exposes no ACTION_IME_ENTER constant; the
                // closest safe semantic is activating the focused control.
                val node = findFocusedInput()
                if (node != null && node.isClickable) {
                    node.performAction(AccessibilityNodeInfo.ACTION_CLICK)
                }
            }
            "TAB" -> {
                val start = findFocusedInput() ?: rootInActiveWindow
                val next = start?.focusSearch(android.view.View.FOCUS_FORWARD)
                next?.performAction(AccessibilityNodeInfo.ACTION_FOCUS)
            }
            // VOLUME_UP / VOLUME_DOWN / DELETE / MEDIA_PLAY_PAUSE: no
            // AccessibilityService equivalent without root — intentionally ignored.
        }
    }

    // ---- notification -----------------------------------------------------

    private fun showNotification() {
        val nm = getSystemService(NotificationManager::class.java) ?: return
        if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.O) {
            val channel = android.app.NotificationChannel(
                CHANNEL_ID,
                getString(R.string.control_notification_channel),
                android.app.NotificationManager.IMPORTANCE_MIN,
            ).apply { setShowBadge(false) }
            nm.createNotificationChannel(channel)
        }
        val notification = androidx.core.app.NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_stat_phone)
            .setContentTitle(getString(R.string.control_notification_title))
            .setContentText(getString(R.string.control_notification_text))
            .setOngoing(true)
            .setPriority(androidx.core.app.NotificationCompat.PRIORITY_MIN)
            .build()
        try {
            nm.notify(CONTROL_NOTIF_ID, notification)
        } catch (e: SecurityException) {
            // POST_NOTIFICATIONS denied — service still works.
        }
    }

    private fun cancelNotification() {
        getSystemService(NotificationManager::class.java)?.cancel(CONTROL_NOTIF_ID)
    }

    companion object {
        @Volatile
        var instance: ControlAccessibilityService? = null
            private set

        val isActive = MutableStateFlow(false)

        private const val TAP_MS = 100L
        private const val MOVE_MS = 60L
        private const val SCROLL_MS = 300L
        private const val MAX_QUEUED = 8
        private const val CHANNEL_ID = "pb_control"
        private const val CONTROL_NOTIF_ID = 1002

        /** Forwards a control message from the DataChannel (any thread). */
        fun dispatch(msg: JSONObject) {
            instance?.handleControl(msg)
        }
    }
}
