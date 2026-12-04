package com.zerodesk.app

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.content.Context
import android.content.pm.PackageManager
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Path
import android.graphics.PixelFormat
import android.graphics.Rect
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.view.View
import android.view.WindowManager
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import java.nio.charset.StandardCharsets
import kotlin.math.hypot

/**
 * Non-root remote input injector + Visible Virtual Mouse Cursor for Android Reverse Control
 * (Windows -> Android, Android -> Android, and Android -> Android TV / Projector without touchscreen!).
 *
 * Features:
 *  - Draws a real GPU-rendered floating mouse arrow (TYPE_ACCESSIBILITY_OVERLAY — zero extra permissions!)
 *    so Trackpad/Mouse control works visibly on phones AND Android TV projectors.
 *  - Dual-engine click & scroll: uses AccessibilityNodeInfo hit-testing (ACTION_FOCUS + ACTION_CLICK /
 *    ACTION_SCROLL_FORWARD/BACKWARD) on non-touchscreen Android TV devices, and native dispatchGesture
 *    on touchscreen devices (with automatic cross-fallback!).
 */
class ZeroDeskAccessibilityService : AccessibilityService() {

    companion object {
        @Volatile
        var instance: ZeroDeskAccessibilityService? = null
            private set

        fun isEnabled(): Boolean = instance != null
    }

    private val mainHandler = Handler(Looper.getMainLooper())
    private var windowManager: WindowManager? = null
    private var cursorView: CursorOverlayView? = null
    private var hasTouchscreen = true

    private var cursorInitialized = false
    @Volatile private var curX = 640f
    @Volatile private var curY = 360f
    private var leftDown = false
    private var downTimeMs = 0L
    private val dragPoints = mutableListOf<Pair<Float, Float>>()

    private val autoHideCursorRunnable = Runnable {
        cursorView?.setCursorVisible(false)
    }

    override fun onServiceConnected() {
        super.onServiceConnected()
        instance = this
        hasTouchscreen = packageManager.hasSystemFeature(PackageManager.FEATURE_TOUCHSCREEN)
        mainHandler.post { attachCursorOverlay() }
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) {}
    override fun onInterrupt() {}

    override fun onDestroy() {
        mainHandler.removeCallbacks(autoHideCursorRunnable)
        mainHandler.post { detachCursorOverlay() }
        if (instance === this) instance = null
        super.onDestroy()
    }

    private fun attachCursorOverlay() {
        if (cursorView != null) return
        try {
            val wm = getSystemService(Context.WINDOW_SERVICE) as WindowManager
            windowManager = wm
            val view = CursorOverlayView(this)
            val overlayType = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.LOLLIPOP_MR1) {
                WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY
            } else {
                @Suppress("DEPRECATION")
                WindowManager.LayoutParams.TYPE_SYSTEM_OVERLAY
            }
            val flags = WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or
                WindowManager.LayoutParams.FLAG_NOT_TOUCHABLE or
                WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN or
                WindowManager.LayoutParams.FLAG_LAYOUT_NO_LIMITS
            val lp = WindowManager.LayoutParams(
                WindowManager.LayoutParams.MATCH_PARENT,
                WindowManager.LayoutParams.MATCH_PARENT,
                overlayType,
                flags,
                PixelFormat.TRANSLUCENT
            )
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                lp.layoutInDisplayCutoutMode =
                    WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
            }
            wm.addView(view, lp)
            cursorView = view
        } catch (_: Exception) {}
    }

    private fun detachCursorOverlay() {
        val v = cursorView ?: return
        cursorView = null
        try { windowManager?.removeViewImmediate(v) } catch (_: Exception) {}
    }

    fun showCursorAtCenter() {
        val dm = resources.displayMetrics
        val sw = dm.widthPixels.coerceAtLeast(1).toFloat()
        val sh = dm.heightPixels.coerceAtLeast(1).toFloat()
        curX = sw * 0.5f
        curY = sh * 0.5f
        cursorInitialized = true
        updateCursorOverlay(curX, curY, clicked = false)
    }

    fun hideCursor() {
        mainHandler.removeCallbacks(autoHideCursorRunnable)
        mainHandler.post { cursorView?.setCursorVisible(false) }
    }

    fun getNormalizedCursor(): Pair<Int, Int> {
        val dm = resources.displayMetrics
        val sw = dm.widthPixels.coerceAtLeast(2).toFloat()
        val sh = dm.heightPixels.coerceAtLeast(2).toFloat()
        val nx = ((curX / (sw - 1f)) * 65535f).toInt().coerceIn(0, 65535)
        val ny = ((curY / (sh - 1f)) * 65535f).toInt().coerceIn(0, 65535)
        return Pair(nx, ny)
    }

    private fun updateCursorOverlay(x: Float, y: Float, clicked: Boolean) {
        mainHandler.post {
            if (cursorView == null) attachCursorOverlay()
            cursorView?.updateCursor(x, y, clicked)
            mainHandler.removeCallbacks(autoHideCursorRunnable)
            mainHandler.postDelayed(autoHideCursorRunnable, 12_000L)
        }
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
                    updateCursorOverlay(curX, curY, clicked = false)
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
                    // Scale gently for high-res screens while keeping pinpoint precision
                    val scale = (maxOf(sw, sh) / 1080f).coerceIn(0.85f, 1.8f)
                    curX = (curX + dx * scale).coerceIn(1f, sw - 2f)
                    curY = (curY + dy * scale).coerceIn(1f, sh - 2f)
                    updateCursorOverlay(curX, curY, clicked = false)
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
                            updateCursorOverlay(curX, curY, clicked = true)
                        } else if (leftDown) {
                            leftDown = false
                            val pts: List<Pair<Float, Float>>
                            synchronized(dragPoints) {
                                dragPoints.add(Pair(curX, curY))
                                pts = dragPoints.toList()
                                dragPoints.clear()
                            }
                            val dur = (System.currentTimeMillis() - downTimeMs).coerceIn(45L, 900L)
                            performSmartClickOrDrag(pts, dur)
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
                    performSmartScroll(curX, curY, dx, dy, sw, sh)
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
                            0x0D -> mainHandler.post { clickFocusedOrCursorNode() } // VK_RETURN / Enter
                            0x1B -> mainHandler.post { performGlobalAction(GLOBAL_ACTION_BACK) } // VK_ESCAPE
                            0x24 -> mainHandler.post { performGlobalAction(GLOBAL_ACTION_HOME) } // VK_HOME
                        }
                    }
                }
            }
        }
    }

    private fun performSmartClickOrDrag(points: List<Pair<Float, Float>>, durationMs: Long) {
        if (points.isEmpty()) return
        val p0 = points.first()
        val pLast = points.last()
        val dist = hypot((pLast.first - p0.first).toDouble(), (pLast.second - p0.second).toDouble())
        val isTap = dist < 18.0
        val isLongPress = isTap && durationMs >= 420L

        mainHandler.post {
            if (!hasTouchscreen && isTap) {
                // Non-touchscreen Android TV / Projector: click the exact UI node under the mouse arrow first!
                val clickedNode = tryClickAccessibilityNodeAt(pLast.first, pLast.second, isLongPress)
                if (!clickedNode) {
                    dispatchTouchPathInternal(points, durationMs)
                }
            } else {
                // Touchscreen phone/tablet (or drag gesture): use native touch gesture, fallback to node click
                val ok = dispatchTouchPathInternal(points, durationMs)
                if (!ok && isTap) {
                    tryClickAccessibilityNodeAt(pLast.first, pLast.second, isLongPress)
                }
            }
        }
    }

    private fun performSmartScroll(x: Float, y: Float, dx: Int, dy: Int, sw: Float, sh: Float) {
        mainHandler.post {
            if (!hasTouchscreen) {
                val scrolled = tryScrollNodeAt(x, y, dy < 0 || dx > 0)
                if (scrolled) return@post
            }
            val startX = x.coerceIn(40f, sw - 40f)
            val startY = y.coerceIn(40f, sh - 40f)
            val deltaY = if (dy > 0) sh * 0.22f else if (dy < 0) -sh * 0.22f else 0f
            val deltaX = if (dx > 0) -sw * 0.22f else if (dx < 0) sw * 0.22f else 0f
            val endX = (startX + deltaX).coerceIn(20f, sw - 20f)
            val endY = (startY + deltaY).coerceIn(20f, sh - 20f)
            dispatchTouchPathInternal(listOf(Pair(startX, startY), Pair(endX, endY)), 170L)
        }
    }

    private fun clickFocusedOrCursorNode() {
        val focused = findFocus(AccessibilityNodeInfo.FOCUS_INPUT)
            ?: findFocus(AccessibilityNodeInfo.FOCUS_ACCESSIBILITY)
        if (focused != null && focused.isClickable) {
            if (focused.performAction(AccessibilityNodeInfo.ACTION_CLICK)) return
        }
        if (!tryClickAccessibilityNodeAt(curX, curY, false)) {
            dispatchTouchPathInternal(listOf(Pair(curX, curY)), 55L)
        }
    }

    private fun collectRootNodes(): List<AccessibilityNodeInfo> {
        val roots = mutableListOf<AccessibilityNodeInfo>()
        try {
            val winList = windows
            if (!winList.isNullOrEmpty()) {
                val sorted = winList.sortedByDescending { it.layer }
                for (w in sorted) {
                    val r = w.root ?: continue
                    if (r.packageName?.toString() == packageName && w.type == android.view.accessibility.AccessibilityWindowInfo.TYPE_ACCESSIBILITY_OVERLAY) {
                        continue
                    }
                    roots.add(r)
                }
            }
        } catch (_: Exception) {}
        if (roots.isEmpty()) {
            rootInActiveWindow?.let { roots.add(it) }
        }
        return roots
    }

    private fun tryClickAccessibilityNodeAt(x: Float, y: Float, longClick: Boolean): Boolean {
        val px = x.toInt()
        val py = y.toInt()
        val rect = Rect()

        var bestNode: AccessibilityNodeInfo? = null
        var bestArea = Long.MAX_VALUE
        var bestPriority = -1

        fun search(node: AccessibilityNodeInfo?) {
            if (node == null || !node.isVisibleToUser) return
            node.getBoundsInScreen(rect)
            if (rect.isEmpty || !rect.contains(px, py)) return

            val area = rect.width().toLong() * rect.height().toLong()
            val clickable = if (longClick) node.isLongClickable else node.isClickable
            val focusable = node.isFocusable
            val priority = when {
                clickable -> 2
                focusable -> 1
                else -> 0
            }

            if (priority > 0) {
                if (priority > bestPriority || (priority == bestPriority && area <= bestArea)) {
                    bestPriority = priority
                    bestArea = area
                    bestNode = node
                }
            }

            val count = node.childCount
            for (i in 0 until count) {
                search(node.getChild(i))
            }
        }

        val roots = collectRootNodes()
        for (root in roots) {
            search(root)
            if (bestNode != null) break
        }

        val target = bestNode ?: return false
        try {
            if (target.isFocusable) {
                target.performAction(AccessibilityNodeInfo.ACTION_FOCUS)
            }
            val action = if (longClick) AccessibilityNodeInfo.ACTION_LONG_CLICK else AccessibilityNodeInfo.ACTION_CLICK
            if (target.performAction(action)) return true
            // Try clicking parent container if leaf was focusable-only (common on Leanback Android TV cards!)
            var parent = target.parent
            var hops = 0
            while (parent != null && hops < 4) {
                if (parent.isClickable && parent.performAction(action)) return true
                parent = parent.parent
                hops++
            }
        } catch (_: Exception) {}
        return false
    }

    private fun tryScrollNodeAt(x: Float, y: Float, forward: Boolean): Boolean {
        val px = x.toInt()
        val py = y.toInt()
        val rect = Rect()
        var hitScrollable: AccessibilityNodeInfo? = null
        var hitArea = Long.MAX_VALUE
        var anyScrollable: AccessibilityNodeInfo? = null

        fun search(node: AccessibilityNodeInfo?) {
            if (node == null || !node.isVisibleToUser) return
            node.getBoundsInScreen(rect)
            if (node.isScrollable) {
                if (anyScrollable == null) anyScrollable = node
                if (!rect.isEmpty && rect.contains(px, py)) {
                    val area = rect.width().toLong() * rect.height().toLong()
                    if (area <= hitArea) {
                        hitArea = area
                        hitScrollable = node
                    }
                }
            }
            for (i in 0 until node.childCount) {
                search(node.getChild(i))
            }
        }

        for (root in collectRootNodes()) {
            search(root)
            if (hitScrollable != null) break
        }

        val target = hitScrollable ?: anyScrollable ?: return false
        val act = if (forward) AccessibilityNodeInfo.ACTION_SCROLL_FORWARD else AccessibilityNodeInfo.ACTION_SCROLL_BACKWARD
        return try { target.performAction(act) } catch (_: Exception) { false }
    }

    private fun dispatchTouchPathInternal(points: List<Pair<Float, Float>>, durationMs: Long): Boolean {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.N || points.isEmpty()) return false
        return try {
            val p0 = points.first()
            val pLast = points.last()
            val dist = hypot((pLast.first - p0.first).toDouble(), (pLast.second - p0.second).toDouble())
            val path = Path()
            path.moveTo(p0.first, p0.second)
            val finalDur: Long
            if (dist < 16.0) {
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
        } catch (_: Exception) {
            false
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

    /**
     * Lightweight GPU-rendered virtual mouse pointer overlay.
     * Captured by MediaProjection so both the projector/Android screen AND the remote viewer
     * see a crisp white-with-black-outline mouse arrow moving at 60 FPS with zero input blocking.
     */
    private class CursorOverlayView(context: Context) : View(context) {
        private var showCursor = false
        private var cx = 0f
        private var cy = 0f
        private var clickFlashUntilMs = 0L

        private val density = resources.displayMetrics.density.coerceAtLeast(1f)
        private val arrowPath = Path()

        private val fillPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
            color = Color.WHITE
            style = Paint.Style.FILL
        }
        private val strokePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
            color = Color.parseColor("#0B0E17")
            style = Paint.Style.STROKE
            strokeWidth = 2.4f * density
            strokeJoin = Paint.Join.ROUND
        }
        private val ripplePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
            color = Color.parseColor("#AA00E5A0")
            style = Paint.Style.STROKE
            strokeWidth = 3f * density
        }

        private val clearRippleRunnable = Runnable { invalidate() }

        fun setCursorVisible(visible: Boolean) {
            if (showCursor != visible) {
                showCursor = visible
                invalidate()
            }
        }

        fun updateCursor(x: Float, y: Float, clicked: Boolean) {
            cx = x
            cy = y
            showCursor = true
            if (clicked) {
                clickFlashUntilMs = System.currentTimeMillis() + 200L
                removeCallbacks(clearRippleRunnable)
                postDelayed(clearRippleRunnable, 210L)
            }
            invalidate()
        }

        override fun onDraw(canvas: Canvas) {
            if (!showCursor) return
            val s = 1.25f * density

            // Subtle emerald click halo
            if (System.currentTimeMillis() < clickFlashUntilMs) {
                canvas.drawCircle(cx, cy, 14f * density, ripplePaint)
            }

            // Crisp classic mouse arrow with hotspot at exact tip (cx, cy)
            arrowPath.reset()
            arrowPath.moveTo(cx, cy)
            arrowPath.lineTo(cx, cy + 23f * s)
            arrowPath.lineTo(cx + 5.6f * s, cy + 17.6f * s)
            arrowPath.lineTo(cx + 10.2f * s, cy + 26.5f * s)
            arrowPath.lineTo(cx + 13.6f * s, cy + 24.8f * s)
            arrowPath.lineTo(cx + 9.2f * s, cy + 16.1f * s)
            arrowPath.lineTo(cx + 16.5f * s, cy + 16.1f * s)
            arrowPath.close()

            canvas.drawPath(arrowPath, fillPaint)
            canvas.drawPath(arrowPath, strokePaint)
        }
    }
}
