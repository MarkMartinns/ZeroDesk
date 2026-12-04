package com.zerodesk.app

import android.os.Handler
import android.os.Looper
import android.view.Choreographer
import android.view.HapticFeedbackConstants
import android.view.MotionEvent
import android.view.View
import kotlin.math.abs
import kotlin.math.exp
import kotlin.math.hypot

/**
 * Dual-mode ultra-low-latency touch controller with VSync-synced smooth zoom tracking:
 *  - TRACKPAD mode: continuous smooth velocity curve (zero staircase jumps!), 1-finger tap = left click,
 *    double-tap-hold-drag = left drag, 2-finger tap = right click, 2-finger drag = scroll,
 *    2-finger pinch = smooth edge-clamped zoom (up to 5x) following the cursor at display VSync (60/120Hz)!
 *  - DIRECT TOUCH mode: tap anywhere = exact desktop pixel click, long-press = right click, drag = drag & drop.
 *  - SCREENSHOT FRIENDLY: never intercepts 3-finger / palm-swipe OS screenshot gestures!
 */
class TouchController(
    private val videoView: View,
    private val sendInput: (ByteArray, Boolean) -> Unit
) {
    enum class Mode { TRACKPAD, DIRECT }

    var mode: Mode = Mode.TRACKPAD
    var screenWidth: Int = 1366
    var screenHeight: Int = 768
    var trackpadSensitivity: Float = 0.60f
    var scrollSensitivity: Float = 0.85f
    var zoomFollowsCursor: Boolean = true

    // Viewport geometry (in rootRemote pixels)
    private var viewportWidth = 0f
    private var viewportHeight = 0f
    private var topInsetPx = 0f
    private var imeBottomPx = 0f

    // Zoom & VSync-smoothed pan state applied directly on videoView (TextureView)
    private var zoomScale = 1.0f
    private var targetPanX = 0f
    private var targetPanY = 0f
    private var renderedPanX = 0f
    private var renderedPanY = 0f

    // VSync Choreographer driver (zero jitter, 0% idle CPU, 0ms start latency!)
    private var vsyncRunning = false
    private var lastFrameNanos = 0L
    private val frameCallback = object : Choreographer.FrameCallback {
        override fun doFrame(frameTimeNanos: Long) {
            if (!vsyncRunning) return
            val dtSec = if (lastFrameNanos > 0L) {
                ((frameTimeNanos - lastFrameNanos) / 1_000_000_000f).coerceIn(1f / 240f, 1f / 20f)
            } else {
                1f / 60f
            }
            lastFrameNanos = frameTimeNanos

            val dx = targetPanX - renderedPanX
            val dy = targetPanY - renderedPanY
            if (abs(dx) < 0.35f && abs(dy) < 0.35f) {
                renderedPanX = targetPanX
                renderedPanY = targetPanY
                applyVisualTransform()
                vsyncRunning = false
                lastFrameNanos = 0L
                return
            }

            // Critically-damped exponential approach (k = 45 -> ~53% on frame 1 @ 60Hz, 90% in 2 frames):
            // zero start latency, completely eliminates micro-tremor & network jitter!
            val alpha = (1f - exp(-dtSec * 45f)).coerceIn(0.18f, 1f)
            renderedPanX += dx * alpha
            renderedPanY += dy * alpha
            applyVisualTransform()
            Choreographer.getInstance().postFrameCallback(this)
        }
    }

    // Tracked remote cursor position (0..1)
    private var cursorNormX = 0.5f
    private var cursorNormY = 0.5f
    private var moveRemX = 0f
    private var moveRemY = 0f
    private var lastLocalMoveMs = 0L

    // Single-finger gesture state
    private var downX = 0f
    private var downY = 0f
    private var lastX = 0f
    private var lastY = 0f
    private var downTime = 0L
    private var moved = false
    private var lastTapTime = 0L
    private var lastTapX = 0f
    private var lastTapY = 0f
    private var isDoubleTapDragging = false
    private var isDirectDragging = false
    private var longPressFired = false
    private var pendingLeftUpActive = false

    private val pendingLeftUpRunnable = Runnable {
        if (pendingLeftUpActive) {
            pendingLeftUpActive = false
            sendInput(Protocol.mouseButton(0, false), true)
        }
    }

    // Two-finger gesture state (with clean cumulative pinch vs scroll lock!)
    private var twoFingerActive = false
    private var twoFingerStartTime = 0L
    private var twoFingerMoved = false
    private var initialPinchDist = 0f
    private var initialMidX = 0f
    private var initialMidY = 0f
    private var lastPinchDist = 0f
    private var lastMidX = 0f
    private var lastMidY = 0f
    private var twoFingerGestureKind = 0 // 0=undecided, 1=pinch zoom, 2=scroll/pan
    private var scrollAccumY = 0f
    private var scrollAccumX = 0f

    private val handler = Handler(Looper.getMainLooper())
    private val longPressRunnable = Runnable {
        if (mode == Mode.DIRECT && !moved && !twoFingerActive) {
            longPressFired = true
            val (nx, ny) = viewToNormalizedDesktop(downX, downY)
            cursorNormX = nx / 65535f
            cursorNormY = ny / 65535f
            sendInput(Protocol.mouseMoveAbs(nx, ny), false)
            sendInput(Protocol.mouseButton(1, true), true)
            handler.postDelayed({ sendInput(Protocol.mouseButton(1, false), true) }, 40)
            updateTransformForCursor(instant = false)
        }
    }

    fun release() {
        vsyncRunning = false
        handler.removeCallbacks(longPressRunnable)
        handler.removeCallbacks(pendingLeftUpRunnable)
        if (pendingLeftUpActive) {
            pendingLeftUpActive = false
            sendInput(Protocol.mouseButton(0, false), true)
        }
        try { Choreographer.getInstance().removeFrameCallback(frameCallback) } catch (_: Exception) {}
    }

    fun resetZoom() {
        zoomScale = 1.0f
        targetPanX = 0f
        targetPanY = 0f
        updateTransformForCursor(instant = true)
    }

    /** Called by RemoteActivity whenever layout, HUD height, or soft keyboard (IME) changes. */
    fun updateViewport(rootW: Int, rootH: Int, hudBottomPx: Int, keyboardBottomInsetPx: Int) {
        viewportWidth = rootW.toFloat()
        viewportHeight = rootH.toFloat()
        topInsetPx = hudBottomPx.toFloat()
        imeBottomPx = keyboardBottomInsetPx.toFloat()
        updateTransformForCursor(instant = true)
    }

    /** Called when Windows/Android Host reports real cursor coordinates (0..65535). */
    fun updateRemoteCursor(normX: Int, normY: Int) {
        if (isDirectDragging) return
        val rx = (normX.toFloat() / 65535f).coerceIn(0f, 1f)
        val ry = (normY.toFloat() / 65535f).coerceIn(0f, 1f)

        val now = System.currentTimeMillis()
        if (now - lastLocalMoveMs <= 160L) {
            // While user's finger is actively moving in Trackpad mode, avoid snapping backward to slightly older
            // network echoes; only gently correct true drift (> 2.5%) for rock-steady, tremor-free panning!
            val dx = rx - cursorNormX
            val dy = ry - cursorNormY
            if (abs(dx) > 0.025f || abs(dy) > 0.025f) {
                cursorNormX = (cursorNormX + dx * 0.25f).coerceIn(0f, 1f)
                cursorNormY = (cursorNormY + dy * 0.25f).coerceIn(0f, 1f)
                updateTransformForCursor(instant = false)
            }
            return
        }

        cursorNormX = rx
        cursorNormY = ry
        updateTransformForCursor(instant = false)
    }

    /**
     * Viewport-clamped zoom & keyboard-aware transform:
     *  - Keeps the remote desktop centered cleanly inside the viewport whenever its scaled axis
     *    fits inside the visible area.
     *  - Whenever a scaled axis exceeds the visible viewport, locks the mouse arrow to the exact
     *    middle of the screen and clamps ONLY when the desktop border hits the screen edge (or
     *    above the open keyboard), so the arrow only leaves center when reaching screen corners/edges!
     */
    fun updateTransformForCursor(instant: Boolean = false) {
        val vw = videoView.width.toFloat()
        val vh = videoView.height.toFloat()
        if (vw <= 1f || vh <= 1f) return

        val pw = if (viewportWidth > 1f) viewportWidth else vw
        val ph = if (viewportHeight > 1f) viewportHeight else vh
        val vcx = videoView.left + vw * 0.5f
        val vcy = videoView.top + vh * 0.5f

        val keyboardOpen = imeBottomPx > 1f
        val visLeft = 0f
        val visRight = pw
        val visTop = if (keyboardOpen) topInsetPx.coerceIn(0f, ph * 0.45f) else 0f
        val visBottom = if (keyboardOpen) (ph - imeBottomPx).coerceAtLeast(visTop + 60f) else ph
        val visW = (visRight - visLeft).coerceAtLeast(1f)
        val visH = (visBottom - visTop).coerceAtLeast(1f)
        val targetX = (visLeft + visRight) * 0.5f
        val targetY = (visTop + visBottom) * 0.5f

        if (zoomScale <= 1.02f) {
            zoomScale = 1.0f
        }

        val scaledW = vw * zoomScale
        val scaledH = vh * zoomScale

        if (scaledW <= visW) {
            targetPanX = targetX - vcx
        } else {
            val minPanX = visRight - vcx - scaledW * 0.5f
            val maxPanX = visLeft - vcx + scaledW * 0.5f
            if (zoomFollowsCursor || zoomScale <= 1.02f) {
                val desiredPanX = targetX - vcx - (cursorNormX - 0.5f) * scaledW
                targetPanX = desiredPanX.coerceIn(minPanX, maxPanX)
            } else {
                targetPanX = targetPanX.coerceIn(minPanX, maxPanX)
            }
        }

        if (scaledH <= visH) {
            targetPanY = targetY - vcy
        } else {
            val minPanY = visBottom - vcy - scaledH * 0.5f
            val maxPanY = visTop - vcy + scaledH * 0.5f
            if (zoomFollowsCursor || keyboardOpen) {
                val desiredPanY = targetY - vcy - (cursorNormY - 0.5f) * scaledH
                targetPanY = desiredPanY.coerceIn(minPanY, maxPanY)
            } else {
                targetPanY = targetPanY.coerceIn(minPanY, maxPanY)
            }
        }

        if (instant) {
            renderedPanX = targetPanX
            renderedPanY = targetPanY
            stopVsync()
            applyVisualTransform()
        } else {
            ensureVsyncRunning()
        }
    }

    private fun ensureVsyncRunning() {
        if (!vsyncRunning) {
            vsyncRunning = true
            lastFrameNanos = 0L
            Choreographer.getInstance().postFrameCallback(frameCallback)
        }
    }

    private fun stopVsync() {
        if (vsyncRunning) {
            vsyncRunning = false
            lastFrameNanos = 0L
            try { Choreographer.getInstance().removeFrameCallback(frameCallback) } catch (_: Exception) {}
        }
    }

    private fun cancelActiveGestures() {
        handler.removeCallbacks(longPressRunnable)
        if (isDoubleTapDragging) {
            sendInput(Protocol.mouseButton(0, false), true)
            isDoubleTapDragging = false
        }
        if (isDirectDragging) {
            sendInput(Protocol.mouseButton(0, false), true)
            isDirectDragging = false
        }
        twoFingerActive = false
        twoFingerGestureKind = 0
    }

    fun onTouch(v: View, ev: MotionEvent): Boolean {
        val action = ev.actionMasked
        val count = ev.pointerCount

        // Never block 3-finger swipe or palm-swipe OS screenshot gestures!
        if (count >= 3 || (count == 1 && ev.getToolType(0) == MotionEvent.TOOL_TYPE_ERASER)) {
            cancelActiveGestures()
            return false
        }

        if (count == 2) {
            handler.removeCallbacks(longPressRunnable)
            if (isDoubleTapDragging) {
                sendInput(Protocol.mouseButton(0, false), true)
                isDoubleTapDragging = false
            }
            if (isDirectDragging) {
                sendInput(Protocol.mouseButton(0, false), true)
                isDirectDragging = false
            }

            val x0 = ev.getX(0); val y0 = ev.getY(0)
            val x1 = ev.getX(1); val y1 = ev.getY(1)
            val dist = hypot((x1 - x0).toDouble(), (y1 - y0).toDouble()).toFloat()
            val midX = (x0 + x1) * 0.5f
            val midY = (y0 + y1) * 0.5f

            if (action == MotionEvent.ACTION_POINTER_DOWN || !twoFingerActive) {
                twoFingerActive = true
                twoFingerStartTime = System.currentTimeMillis()
                twoFingerMoved = false
                twoFingerGestureKind = 0
                initialPinchDist = dist
                initialMidX = midX
                initialMidY = midY
                lastPinchDist = dist
                lastMidX = midX
                lastMidY = midY
                scrollAccumY = 0f
                scrollAccumX = 0f
                return true
            }

            if (action == MotionEvent.ACTION_MOVE) {
                val dDist = dist - lastPinchDist
                val dMidX = midX - lastMidX
                val dMidY = midY - lastMidY

                val totalPinchDelta = abs(dist - initialPinchDist)
                val totalMidDelta = hypot((midX - initialMidX).toDouble(), (midY - initialMidY).toDouble()).toFloat()

                if (totalPinchDelta > 8f || totalMidDelta > 8f) {
                    twoFingerMoved = true
                }

                if (twoFingerGestureKind == 0 && (totalPinchDelta > 20f || totalMidDelta > 20f)) {
                    twoFingerGestureKind = if (initialPinchDist > 35f && totalPinchDelta >= totalMidDelta * 0.72f) {
                        1 // Pinch zoom!
                    } else {
                        2 // 2-finger scroll / pan!
                    }
                }

                if (twoFingerGestureKind == 1) {
                    if (lastPinchDist > 20f && abs(dDist) > 0.25f) {
                        val ratio = (dist / lastPinchDist).coerceIn(0.82f, 1.22f)
                        zoomScale = (zoomScale * ratio).coerceIn(1.0f, 5.0f)
                        if (zoomScale <= 1.02f) {
                            zoomScale = 1.0f
                            targetPanX = 0f
                            targetPanY = 0f
                        }
                        // Instant 1:1 response during pinch gesture
                        updateTransformForCursor(instant = true)
                    }
                } else if (twoFingerGestureKind == 2) {
                    if (zoomScale > 1.02f && mode == Mode.DIRECT && !zoomFollowsCursor) {
                        targetPanX += dMidX
                        targetPanY += dMidY
                        clampTargetPan()
                        renderedPanX = targetPanX
                        renderedPanY = targetPanY
                        applyVisualTransform()
                    } else {
                        scrollAccumY += dMidY * 1.9f * scrollSensitivity
                        scrollAccumX -= dMidX * 1.5f * scrollSensitivity
                        val stepY = scrollAccumY.toInt()
                        val stepX = scrollAccumX.toInt()
                        if (abs(stepY) >= 24 || abs(stepX) >= 24) {
                            sendInput(Protocol.mouseWheel(stepY, stepX), false)
                            scrollAccumY -= stepY
                            scrollAccumX -= stepX
                        }
                    }
                }

                lastPinchDist = dist
                lastMidX = midX
                lastMidY = midY
                return true
            }

            if (action == MotionEvent.ACTION_POINTER_UP) {
                val dt = System.currentTimeMillis() - twoFingerStartTime
                if (!twoFingerMoved && dt < 280) {
                    sendInput(Protocol.mouseButton(1, true), true)
                    handler.postDelayed({ sendInput(Protocol.mouseButton(1, false), true) }, 35)
                }
                return true
            }
            return true
        }

        // Single finger actions
        when (action) {
            MotionEvent.ACTION_DOWN -> {
                twoFingerActive = false
                twoFingerGestureKind = 0
                downX = ev.x
                downY = ev.y
                lastX = ev.x
                lastY = ev.y
                downTime = System.currentTimeMillis()
                moved = false
                longPressFired = false
                isDirectDragging = false
                moveRemX = 0f
                moveRemY = 0f

                val tapGap = downTime - lastTapTime
                val tapDist = hypot((ev.x - lastTapX).toDouble(), (ev.y - lastTapY).toDouble())
                val isQuickSecondTap = tapGap in 1L..360L && tapDist < 160.0

                if (mode == Mode.TRACKPAD) {
                    // 2 quick taps keeping the 2nd finger pressed = hold Left Mouse Button to drag items/windows/text!
                    if (isQuickSecondTap) {
                        isDoubleTapDragging = true
                        if (pendingLeftUpActive) {
                            // Cancel pending tap-1 release so button stays continuously held down!
                            handler.removeCallbacks(pendingLeftUpRunnable)
                            pendingLeftUpActive = false
                        } else {
                            sendInput(Protocol.mouseButton(0, true), true)
                        }
                        try { v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK) } catch (_: Exception) {}
                    }
                } else {
                    if (isQuickSecondTap) {
                        isDoubleTapDragging = true
                        if (pendingLeftUpActive) {
                            handler.removeCallbacks(pendingLeftUpRunnable)
                            pendingLeftUpActive = false
                        }
                        val (nx, ny) = viewToNormalizedDesktop(ev.x, ev.y)
                        cursorNormX = nx / 65535f
                        cursorNormY = ny / 65535f
                        sendInput(Protocol.mouseMoveAbs(nx, ny), false)
                        sendInput(Protocol.mouseButton(0, true), true)
                        try { v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK) } catch (_: Exception) {}
                    } else {
                        handler.postDelayed(longPressRunnable, 420)
                    }
                }
            }

            MotionEvent.ACTION_MOVE -> {
                if (twoFingerActive) return true
                val dx = ev.x - lastX
                val dy = ev.y - lastY
                val totalDist = hypot((ev.x - downX).toDouble(), (ev.y - downY).toDouble())
                if (totalDist > 9.0) {
                    moved = true
                    handler.removeCallbacks(longPressRunnable)
                }

                if (mode == Mode.TRACKPAD) {
                    // Continuous smooth velocity curve (ZERO abrupt step jumps!)
                    val speed = hypot(dx.toDouble(), dy.toDouble()).toFloat()
                    val normSpeed = (speed / 24f).coerceIn(0f, 1.0f)
                    val curve = 0.48f + (normSpeed * normSpeed) * 0.72f
                    // Gentle precision scaling when zoomed in
                    val zoomFactor = 1f / (1f + (zoomScale - 1f) * 0.30f)
                    moveRemX += dx * curve * trackpadSensitivity * zoomFactor
                    moveRemY += dy * curve * trackpadSensitivity * zoomFactor
                    val rx = moveRemX.toInt()
                    val ry = moveRemY.toInt()
                    if (rx != 0 || ry != 0) {
                        moveRemX -= rx
                        moveRemY -= ry
                        lastLocalMoveMs = System.currentTimeMillis()
                        sendInput(Protocol.mouseMoveRel(rx, ry), false)
                        // 1:1 linear match with Windows pixel-exact MouseMoveRel -> silky smooth VSync pan!
                        cursorNormX = (cursorNormX + rx.toFloat() / screenWidth.coerceAtLeast(1)).coerceIn(0f, 1f)
                        cursorNormY = (cursorNormY + ry.toFloat() / screenHeight.coerceAtLeast(1)).coerceIn(0f, 1f)
                        updateTransformForCursor(instant = false)
                    }
                } else if (!longPressFired) {
                    if (isDoubleTapDragging) {
                        val (nx, ny) = viewToNormalizedDesktop(ev.x, ev.y)
                        cursorNormX = nx / 65535f
                        cursorNormY = ny / 65535f
                        sendInput(Protocol.mouseMoveAbs(nx, ny), false)
                    } else {
                        if (moved && !isDirectDragging) {
                            isDirectDragging = true
                            val (nx0, ny0) = viewToNormalizedDesktop(downX, downY)
                            cursorNormX = nx0 / 65535f
                            cursorNormY = ny0 / 65535f
                            sendInput(Protocol.mouseMoveAbs(nx0, ny0), false)
                            sendInput(Protocol.mouseButton(0, true), true)
                        }
                        if (isDirectDragging) {
                            val (nx, ny) = viewToNormalizedDesktop(ev.x, ev.y)
                            cursorNormX = nx / 65535f
                            cursorNormY = ny / 65535f
                            sendInput(Protocol.mouseMoveAbs(nx, ny), false)
                        }
                    }
                }

                lastX = ev.x
                lastY = ev.y
            }

            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                handler.removeCallbacks(longPressRunnable)
                if (twoFingerActive) {
                    twoFingerActive = false
                    twoFingerGestureKind = 0
                    return true
                }

                if (isDoubleTapDragging) {
                    sendInput(Protocol.mouseButton(0, false), true)
                    isDoubleTapDragging = false
                    lastTapTime = 0L
                    return true
                }

                if (isDirectDragging) {
                    sendInput(Protocol.mouseButton(0, false), true)
                    isDirectDragging = false
                    updateTransformForCursor(instant = false)
                    return true
                }

                val dt = System.currentTimeMillis() - downTime
                if (!moved && !longPressFired && dt < 300) {
                    lastTapTime = System.currentTimeMillis()
                    lastTapX = ev.x
                    lastTapY = ev.y
                    if (mode == Mode.TRACKPAD) {
                        sendInput(Protocol.mouseButton(0, true), true)
                        pendingLeftUpActive = true
                        handler.removeCallbacks(pendingLeftUpRunnable)
                        handler.postDelayed(pendingLeftUpRunnable, 28)
                    } else {
                        val (nx, ny) = viewToNormalizedDesktop(ev.x, ev.y)
                        cursorNormX = nx / 65535f
                        cursorNormY = ny / 65535f
                        sendInput(Protocol.mouseMoveAbs(nx, ny), false)
                        sendInput(Protocol.mouseButton(0, true), true)
                        pendingLeftUpActive = true
                        handler.removeCallbacks(pendingLeftUpRunnable)
                        handler.postDelayed(pendingLeftUpRunnable, 32)
                        updateTransformForCursor(instant = false)
                    }
                }
            }
        }
        return true
    }

    private fun clampTargetPan() {
        val vw = videoView.width.toFloat()
        val vh = videoView.height.toFloat()
        if (vw <= 1f || vh <= 1f) return
        val pw = if (viewportWidth > 1f) viewportWidth else vw
        val ph = if (viewportHeight > 1f) viewportHeight else vh
        val vcx = videoView.left + vw * 0.5f
        val vcy = videoView.top + vh * 0.5f
        val keyboardOpen = imeBottomPx > 1f
        val visTop = if (keyboardOpen) topInsetPx.coerceIn(0f, ph * 0.45f) else 0f
        val visBottom = if (keyboardOpen) (ph - imeBottomPx).coerceAtLeast(visTop + 60f) else ph
        val visH = (visBottom - visTop).coerceAtLeast(1f)
        val scaledW = vw * zoomScale
        val scaledH = vh * zoomScale

        targetPanX = if (scaledW <= pw) pw * 0.5f - vcx else targetPanX.coerceIn(pw - vcx - scaledW * 0.5f, -vcx + scaledW * 0.5f)
        targetPanY = if (scaledH <= visH) (visTop + visBottom) * 0.5f - vcy else targetPanY.coerceIn(visBottom - vcy - scaledH * 0.5f, visTop - vcy + scaledH * 0.5f)
    }

    private fun applyVisualTransform() {
        val vw = videoView.width.toFloat()
        val vh = videoView.height.toFloat()
        if (vw <= 1f || vh <= 1f) return

        videoView.pivotX = vw * 0.5f
        videoView.pivotY = vh * 0.5f
        videoView.scaleX = zoomScale
        videoView.scaleY = zoomScale
        videoView.translationX = renderedPanX
        videoView.translationY = renderedPanY
    }

    private fun viewToNormalizedDesktop(touchX: Float, touchY: Float): Pair<Int, Int> {
        val vw = videoView.width.coerceAtLeast(1).toFloat()
        val vh = videoView.height.coerceAtLeast(1).toFloat()

        val localX = touchX - videoView.left
        val localY = touchY - videoView.top

        val cx = vw * 0.5f
        val cy = vh * 0.5f
        val unscaledX = (localX - cx - renderedPanX) / zoomScale + cx
        val unscaledY = (localY - cy - renderedPanY) / zoomScale + cy

        val rx = (unscaledX / vw).coerceIn(0f, 1f)
        val ry = (unscaledY / vh).coerceIn(0f, 1f)
        return Pair((rx * 65535f).toInt(), (ry * 65535f).toInt())
    }
}
