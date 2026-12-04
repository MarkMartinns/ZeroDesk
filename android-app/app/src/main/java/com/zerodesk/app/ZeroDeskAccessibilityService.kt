package com.zerodesk.app

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.graphics.Path
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import java.nio.charset.StandardCharsets
import kotlin.math.hypot

/**
 * Non-root remote input injector for Android Reverse Control (Windows -> Android & Android -> Android).
 * Translates ZeroDesk binary input packets into real Android taps, long-presses, drags, scrolls,
 * system navigation (Back/Home/Recents/Notifications), and text typing.
 */
class ZeroDeskAccessibilityService : AccessibilityService() {

    companion object {
        @Volatile
        var instance: ZeroDeskAccessibilityService? = null
            private set

        fun isEnabled(): Boolean = instance != null
    }

    private val mainHandler = Handler(Looper.getMainLooper())
    private var cursorInitialized = false
    private var curX = 360f
    private var curY = 360f
    private var leftDown = false
    private var downTimeMs = 0L
    private val dragPoints = mutableListOf<Pair<Float, Float>>()

    override fun onServiceConnected() {
        super.onServiceConnected()
        instance = this
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) {}
    override fun onInterrupt() {}

    override fun onDestroy() {
        if (instance === this) instance = null
        super.onDestroy()
    }

    fun handleInputPacket(payload: ByteArray) {
        if (payload.isEmpty()) return
        val dm = resources.displayMetrics
        val sw = dm.widthPixels.coerceAtLeast(1).toFloat()
        val sh = dm.heightPixels.coerceAtLeast(1).toFloat()
        if (!cursorInitialized) {
            curX = sw * 0.5f
            curY = sh * 0.5f
            cursorInitialized = true
        }

        when (payload[0]) {
            Protocol.INPUT_MOUSE_MOVE_ABS -> {
                if (payload.size >= 5) {
                    curX = (Protocol.readU16(payload, 1) / 65535f * (sw - 1f)).coerceIn(1f, sw - 2f)
                    curY = (Protocol.readU16(payload, 3) / 65535f * (sh - 1f)).coerceIn(1f, sh - 2f)
                    if (leftDown) {
                        synchronized(dragPoints) {
                            if (dragPoints.size < 64) dragPoints.add(Pair(curX, curY))
                        }
                    }
                }
            }

            Protocol.INPUT_MOUSE_MOVE_REL -> {
                if (payload.size >= 5) {
                    val dx = Protocol.readI16(payload, 1).toFloat()
                    val dy = Protocol.readI16(payload, 3).toFloat()
                    curX = (curX + dx).coerceIn(1f, sw - 2f)
                    curY = (curY + dy).coerceIn(1f, sh - 2f)
                    if (leftDown) {
                        synchronized(dragPoints) {
                            if (dragPoints.size < 64) dragPoints.add(Pair(curX, curY))
                        }
                    }
                }
            }

            Protocol.INPUT_MOUSE_BTN -> {
                if (payload.size >= 3) {
                    val btn = payload[1].toInt()
                    val down = payload[2].toInt() != 0
                    if (btn == 0) {
                        if (down) {
                            leftDown = true
                            downTimeMs = System.currentTimeMillis()
                            synchronized(dragPoints) {
                                dragPoints.clear()
                                dragPoints.add(Pair(curX, curY))
                            }
                        } else if (leftDown) {
                            leftDown = false
                            val pts: List<Pair<Float, Float>>
                            synchronized(dragPoints) {
                                dragPoints.add(Pair(curX, curY))
                                pts = dragPoints.toList()
                                dragPoints.clear()
                            }
                            val dur = (System.currentTimeMillis() - downTimeMs).coerceIn(45L, 900L)
                            dispatchTouchPath(pts, dur)
                        }
                    } else if (btn == 1 && down) {
                        // Right-click maps to Android Back!
                        mainHandler.post { performGlobalAction(GLOBAL_ACTION_BACK) }
                    }
                }
            }

            Protocol.INPUT_MOUSE_WHEEL -> {
                if (payload.size >= 5) {
                    val dy = Protocol.readI16(payload, 1)
                    val dx = Protocol.readI16(payload, 3)
                    val startX = sw * 0.5f
                    val startY = sh * 0.5f
                    val deltaY = if (dy > 0) sh * 0.22f else if (dy < 0) -sh * 0.22f else 0f
                    val deltaX = if (dx > 0) -sw * 0.22f else if (dx < 0) sw * 0.22f else 0f
                    val endX = (startX + deltaX).coerceIn(20f, sw - 20f)
                    val endY = (startY + deltaY).coerceIn(20f, sh - 20f)
                    dispatchTouchPath(listOf(Pair(startX, startY), Pair(endX, endY)), 170L)
                }
            }

            Protocol.INPUT_ANDROID_NAV -> {
                if (payload.size >= 2) {
                    val action = when (payload[1].toInt()) {
                        0 -> GLOBAL_ACTION_BACK
                        1 -> GLOBAL_ACTION_HOME
                        2 -> GLOBAL_ACTION_RECENTS
                        3 -> GLOBAL_ACTION_NOTIFICATIONS
                        else -> GLOBAL_ACTION_BACK
                    }
                    mainHandler.post { performGlobalAction(action) }
                }
            }

            Protocol.INPUT_KEY_UNICODE -> {
                if (payload.size >= 3) {
                    val len = Protocol.readU16(payload, 1)
                    if (len > 0 && 3 + len <= payload.size) {
                        val txt = String(payload, 3, len, StandardCharsets.UTF_16LE)
                        mainHandler.post { appendTextToFocusedNode(txt) }
                    }
                }
            }

            Protocol.INPUT_KEY_VK -> {
                if (payload.size >= 5) {
                    val vk = Protocol.readU16(payload, 1)
                    val down = payload[3].toInt() != 0
                    if (down) {
                        when (vk) {
                            0x08 -> mainHandler.post { deleteLastCharInFocusedNode() } // VK_BACK
                            0x1B -> mainHandler.post { performGlobalAction(GLOBAL_ACTION_BACK) } // VK_ESCAPE
                        }
                    }
                }
            }
        }
    }

    private fun dispatchTouchPath(points: List<Pair<Float, Float>>, durationMs: Long) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.N || points.isEmpty()) return
        mainHandler.post {
            try {
                val p0 = points.first()
                val pLast = points.last()
                val dist = hypot((pLast.first - p0.first).toDouble(), (pLast.second - p0.second).toDouble())
                val path = Path()
                path.moveTo(p0.first, p0.second)
                val finalDur: Long
                if (dist < 16.0) {
                    // Tap or long-press
                    finalDur = if (durationMs >= 420L) 580L else 55L
                } else {
                    for (i in 1 until points.size) {
                        path.lineTo(points[i].first, points[i].second)
                    }
                    finalDur = durationMs.coerceIn(100L, 650L)
                }
                val stroke = GestureDescription.StrokeDescription(path, 0, finalDur)
                val gesture = GestureDescription.Builder().addStroke(stroke).build()
                dispatchGesture(gesture, null, null)
            } catch (_: Exception) {}
        }
    }

    private fun appendTextToFocusedNode(text: String) {
        val node = findFocus(AccessibilityNodeInfo.FOCUS_INPUT) ?: return
        try {
            val hint = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) node.hintText?.toString() else null
            val current = if (node.text != null && node.text.toString() != hint) {
                node.text.toString()
            } else ""
            val args = Bundle().apply {
                putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, current + text)
            }
            node.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)
        } catch (_: Exception) {}
    }

    private fun deleteLastCharInFocusedNode() {
        val node = findFocus(AccessibilityNodeInfo.FOCUS_INPUT) ?: return
        try {
            val current = node.text?.toString() ?: return
            if (current.isNotEmpty()) {
                val args = Bundle().apply {
                    putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, current.dropLast(1))
                }
                node.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)
            }
        } catch (_: Exception) {}
    }
}
