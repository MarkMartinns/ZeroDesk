package com.zerodesk.app

import android.os.Handler
import android.os.Looper
import android.view.MotionEvent
import android.view.View
import kotlin.math.abs
import kotlin.math.hypot

/**
 * Dual-mode low-latency touch controller:
 *  - TRACKPAD mode: 1-finger move cursor (smooth precision curve), 1-finger tap = left click,
 *    double-tap-hold-drag = left button drag, 2-finger tap = right click, 2-finger drag = scroll,
 *    2-finger pinch = smooth zoom locked onto the mouse arrow in the exact middle of the screen!
 *  - DIRECT TOUCH mode: tap anywhere = move cursor & left click at exact desktop pixel,
 *    long-press = right click, drag = drag & drop, 2-finger pinch/pan = zoom & scroll!
 *  - KEYBOARD AWARE: whenever the soft keyboard (IME) is open, automatically shifts the video
 *    viewport so the mouse arrow is NEVER covered by the keyboard or top toolbar!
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

    // Zoom & pan state applied directly on videoView (TextureView)
    private var zoomScale = 1.0f
    private var panX = 0f
    private var panY = 0f

    // Tracked remote cursor position (0..1) so zoom & IME-shift ALWAYS track the mouse arrow!
    private var cursorNormX = 0.5f
    private var cursorNormY = 0.5f
    private var moveRemX = 0f
    private var moveRemY = 0f

    // Single-finger gesture state
    private var downX = 0f
    private var downY = 0f
    private var lastX = 0f
    private var lastY = 0f
    private var downTime = 0L
    private var moved = false
    private var lastTapTime = 0L
    private var isDoubleTapDragging = false
    private var isDirectDragging = false
    private var longPressFired = false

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
            updateTransformForCursor()
        }
    }

    fun resetZoom() {
        zoomScale = 1.0f
        panX = 0f
        panY = 0f
        updateTransformForCursor()
    }

    /** Called by RemoteActivity whenever layout, HUD height, or soft keyboard (IME) changes. */
    fun updateViewport(rootW: Int, rootH: Int, hudBottomPx: Int, keyboardBottomInsetPx: Int) {
        viewportWidth = rootW.toFloat()
        viewportHeight = rootH.toFloat()
        topInsetPx = hudBottomPx.toFloat()
        imeBottomPx = keyboardBottomInsetPx.toFloat()
        updateTransformForCursor()
    }

    /** Called when Windows Host reports real cursor coordinates (0..65535). */
    fun updateRemoteCursor(normX: Int, normY: Int) {
        cursorNormX = (normX.toFloat() / 65535f).coerceIn(0f, 1f)
        cursorNormY = (normY.toFloat() / 65535f).coerceIn(0f, 1f)
        if (!isDirectDragging) {
            updateTransformForCursor()
        }
    }

    /**
     * Unified viewport transform:
     *  1. When zoomed & zoomFollowsCursor is ON -> mouse arrow stays ALWAYS locked in the exact
     *     center of the visible viewport (even near screen corners, and above the keyboard if open!).
     *  2. When soft keyboard (IME) is open -> automatically shifts the video screen upward/centered
     *     so the keyboard NEVER covers the mouse arrow (both at 1x zoom and while zoomed!).
     *  3. When 1x zoom & keyboard closed -> video stays centered in the middle of the screen!
     */
    fun updateTransformForCursor() {
        val vw = videoView.width.toFloat()
        val vh = videoView.height.toFloat()
        if (vw <= 1f || vh <= 1f) return

        val pw = if (viewportWidth > 1f) viewportWidth else vw
        val ph = if (viewportHeight > 1f) viewportHeight else vh

        val vcx = videoView.left + vw * 0.5f
        val vcy = videoView.top + vh * 0.5f

        val keyboardOpen = imeBottomPx > 1f
        val visTop = if (keyboardOpen) topInsetPx.coerceIn(0f, ph * 0.45f) else 0f
        val visBottom = if (keyboardOpen) (ph - imeBottomPx).coerceAtLeast(visTop + 40f) else ph
        val targetX = pw * 0.5f
        val targetY = (visTop + visBottom) * 0.5f

        if (zoomScale > 1.02f) {
            if (zoomFollowsCursor) {
                // Lock the mouse arrow dead-center inside the visible viewport!
                panX = targetX - vcx - (cursorNormX - 0.5f) * vw * zoomScale
                panY = targetY - vcy - (cursorNormY - 0.5f) * vh * zoomScale
            } else if (keyboardOpen) {
                // Even if user disabled zoom-follow, never let keyboard cover the mouse arrow!
                val screenCursorY = vcy + (cursorNormY - 0.5f) * vh * zoomScale + panY
                val safeBottom = visBottom - 36f
                val safeTop = visTop + 24f
                if (screenCursorY > safeBottom) {
                    panY -= (screenCursorY - safeBottom)
                } else if (screenCursorY < safeTop) {
                    panY += (safeTop - screenCursorY)
                }
            }
            applyTransform(allowOverPan = zoomFollowsCursor || keyboardOpen)
        } else {
            zoomScale = 1.0f
            panX = 0f
            if (!keyboardOpen) {
                panY = 0f
            } else {
                val availH = (visBottom - visTop).coerceAtLeast(60f)
                if (vh <= availH - 12f) {
                    // Whole remote screen fits cleanly above the keyboard (Portrait mode):
                    // Center the entire remote screen between the HUD and the keyboard!
                    panY = targetY - vcy
                } else {
                    // Remote screen taller than visible space above keyboard (Landscape mode):
                    // Shift vertically so the mouse cursor stays clearly visible above the keyboard!
                    val rawCursorY = vcy + (cursorNormY - 0.5f) * vh
                    val desiredPanY = targetY - rawCursorY
                    val minPanY = (visBottom - 36f) - (videoView.top + vh)
                    val maxPanY = (visTop + 24f) - videoView.top
                    panY = if (minPanY <= maxPanY) {
                        desiredPanY.coerceIn(minPanY, maxPanY)
                    } else {
                        desiredPanY
                    }
                }
            }
            applyTransform(allowOverPan = keyboardOpen)
        }
    }

    fun onTouch(v: View, ev: MotionEvent): Boolean {
        val action = ev.actionMasked
        val count = ev.pointerCount

        if (count >= 2) {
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

                // Decide cleanly between Pinch-to-Zoom vs 2-finger Scroll/Pan using cumulative motion
                if (twoFingerGestureKind == 0 && (totalPinchDelta > 20f || totalMidDelta > 20f)) {
                    twoFingerGestureKind = if (initialPinchDist > 35f && totalPinchDelta >= totalMidDelta * 0.72f) {
                        1 // Pinch zoom!
                    } else {
                        2 // 2-finger scroll / pan!
                    }
                }

                if (twoFingerGestureKind == 1) {
                    if (lastPinchDist > 20f && abs(dDist) > 0.25f) {
                        val ratio = (dist / lastPinchDist).coerceIn(0.8f, 1.25f)
                        zoomScale = (zoomScale * ratio).coerceIn(1.0f, 4.0f)
                        if (zoomScale <= 1.02f) {
                            zoomScale = 1.0f
                            panX = 0f
                            panY = 0f
                        }
                        updateTransformForCursor()
                    }
                } else if (twoFingerGestureKind == 2) {
                    if (zoomScale > 1.02f && mode == Mode.DIRECT && !zoomFollowsCursor) {
                        // Manual pan while zoomed in Direct mode when auto-follow is OFF
                        panX += dMidX
                        panY += dMidY
                        applyTransform(allowOverPan = imeBottomPx > 1f)
                    } else {
                        // Smooth 2-finger scroll wheel scaled by user scrollSensitivity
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

            if (action == MotionEvent.ACTION_POINTER_UP && count == 2) {
                val dt = System.currentTimeMillis() - twoFingerStartTime
                if (!twoFingerMoved && dt < 280) {
                    // Quick 2-finger tap = Right Click!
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

                if (mode == Mode.TRACKPAD) {
                    // Double-tap-and-hold initiates smooth window drag!
                    if (downTime - lastTapTime < 260) {
                        isDoubleTapDragging = true
                        sendInput(Protocol.mouseButton(0, true), true)
                    }
                } else {
                    handler.postDelayed(longPressRunnable, 420)
                }
            }

            MotionEvent.ACTION_MOVE -> {
                if (twoFingerActive) return true
                val dx = ev.x - lastX
                val dy = ev.y - lastY
                val totalDist = hypot((ev.x - downX).toDouble(), (ev.y - downY).toDouble())
                if (totalDist > 10.0) {
                    moved = true
                    handler.removeCallbacks(longPressRunnable)
                }

                if (mode == Mode.TRACKPAD) {
                    // Precision-first trackpad curve scaled by user sensitivity (calm default = 0.60x)
                    val speed = hypot(dx.toDouble(), dy.toDouble()).toFloat()
                    val curve = when {
                        speed < 5f -> 0.55f
                        speed < 20f -> 0.85f
                        else -> 1.25f
                    }
                    // Reduce speed gently when zoomed in so tiny UI clicks feel effortless
                    val zoomFactor = 1f / (1f + (zoomScale - 1f) * 0.35f)
                    moveRemX += dx * curve * trackpadSensitivity * zoomFactor
                    moveRemY += dy * curve * trackpadSensitivity * zoomFactor
                    val rx = moveRemX.toInt()
                    val ry = moveRemY.toInt()
                    if (rx != 0 || ry != 0) {
                        moveRemX -= rx
                        moveRemY -= ry
                        sendInput(Protocol.mouseMoveRel(rx, ry), false)
                        // Instant 0ms local cursor estimate while host CTRL_CURSOR_POS arrives (~2ms)
                        cursorNormX = (cursorNormX + rx.toFloat() / screenWidth.coerceAtLeast(1)).coerceIn(0f, 1f)
                        cursorNormY = (cursorNormY + ry.toFloat() / screenHeight.coerceAtLeast(1)).coerceIn(0f, 1f)
                        updateTransformForCursor()
                    }
                } else if (!longPressFired) {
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
                    updateTransformForCursor()
                    return true
                }

                val dt = System.currentTimeMillis() - downTime
                if (!moved && !longPressFired && dt < 300) {
                    if (mode == Mode.TRACKPAD) {
                        lastTapTime = System.currentTimeMillis()
                        sendInput(Protocol.mouseButton(0, true), true)
                        handler.postDelayed({ sendInput(Protocol.mouseButton(0, false), true) }, 30)
                    } else {
                        val (nx, ny) = viewToNormalizedDesktop(ev.x, ev.y)
                        cursorNormX = nx / 65535f
                        cursorNormY = ny / 65535f
                        sendInput(Protocol.mouseMoveAbs(nx, ny), false)
                        sendInput(Protocol.mouseButton(0, true), true)
                        handler.postDelayed({ sendInput(Protocol.mouseButton(0, false), true) }, 35)
                        updateTransformForCursor()
                    }
                }
            }
        }
        return true
    }

    private fun applyTransform(allowOverPan: Boolean) {
        val vw = videoView.width.toFloat()
        val vh = videoView.height.toFloat()
        if (vw <= 1f || vh <= 1f) return

        val pw = if (viewportWidth > 1f) viewportWidth else vw
        val ph = if (viewportHeight > 1f) viewportHeight else vh

        val maxPanX = if (allowOverPan) vw * zoomScale * 0.5f + pw * 0.5f else vw * (zoomScale - 1f) * 0.5f
        val maxPanY = if (allowOverPan) vh * zoomScale * 0.5f + ph * 0.5f else vh * (zoomScale - 1f) * 0.5f
        panX = panX.coerceIn(-maxPanX, maxPanX)
        panY = panY.coerceIn(-maxPanY, maxPanY)

        videoView.pivotX = vw * 0.5f
        videoView.pivotY = vh * 0.5f
        videoView.scaleX = zoomScale
        videoView.scaleY = zoomScale
        videoView.translationX = panX
        videoView.translationY = panY
    }

    private fun viewToNormalizedDesktop(touchX: Float, touchY: Float): Pair<Int, Int> {
        val vw = videoView.width.coerceAtLeast(1).toFloat()
        val vh = videoView.height.coerceAtLeast(1).toFloat()

        // Translate from full-screen touchOverlay coords into videoView's own layout frame
        val localX = touchX - videoView.left
        val localY = touchY - videoView.top

        // Invert scale and pan transforms applied to videoView around its center pivot
        val cx = vw * 0.5f
        val cy = vh * 0.5f
        val unscaledX = (localX - cx - panX) / zoomScale + cx
        val unscaledY = (localY - cy - panY) / zoomScale + cy

        // videoView is already sized to exact desktop aspect ratio by adjustSurfaceAspect()
        val rx = (unscaledX / vw).coerceIn(0f, 1f)
        val ry = (unscaledY / vh).coerceIn(0f, 1f)
        return Pair((rx * 65535f).toInt(), (ry * 65535f).toInt())
    }
}
