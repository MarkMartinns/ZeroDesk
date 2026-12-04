package com.zerodesk.app

import android.os.Handler
import android.os.Looper
import android.view.MotionEvent
import android.view.View
import kotlin.math.abs
import kotlin.math.hypot

/**
 * Dual-mode low-latency touch controller:
 *  - TRACKPAD mode: 1-finger move cursor (with smooth acceleration), 1-finger tap = left click,
 *    double-tap-hold-drag = left button drag, 2-finger tap = right click, 2-finger drag = scroll,
 *    2-finger pinch = zoom video Surface!
 *  - DIRECT TOUCH mode: tap anywhere = move cursor & left click at exact desktop pixel,
 *    long-press = right click, drag = drag & drop, 2-finger pinch/pan = zoom & scroll!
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

    // Zoom & pan state applied directly on videoView
    private var zoomScale = 1.0f
    private var panX = 0f
    private var panY = 0f

    // Tracked remote cursor position (0..1) so zoom always follows the mouse!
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

    // Two-finger gesture state
    private var twoFingerActive = false
    private var twoFingerStartTime = 0L
    private var twoFingerMoved = false
    private var lastPinchDist = 0f
    private var lastMidX = 0f
    private var lastMidY = 0f
    private var scrollAccumY = 0f
    private var scrollAccumX = 0f

    private val handler = Handler(Looper.getMainLooper())
    private val longPressRunnable = Runnable {
        if (mode == Mode.DIRECT && !moved && !twoFingerActive) {
            longPressFired = true
            val (nx, ny) = viewToNormalizedDesktop(downX, downY)
            sendInput(Protocol.mouseMoveAbs(nx, ny), false)
            sendInput(Protocol.mouseButton(1, true), true)
            handler.postDelayed({ sendInput(Protocol.mouseButton(1, false), true) }, 40)
        }
    }

    fun resetZoom() {
        zoomScale = 1.0f
        panX = 0f
        panY = 0f
        applyTransform()
    }

    /** Called when Windows Host reports real cursor coordinates (0..65535). */
    fun updateRemoteCursor(normX: Int, normY: Int) {
        cursorNormX = (normX.toFloat() / 65535f).coerceIn(0f, 1f)
        cursorNormY = (normY.toFloat() / 65535f).coerceIn(0f, 1f)
        if (zoomFollowsCursor && zoomScale > 1.05f) {
            centerZoomOnCursor()
        }
    }

    private fun centerZoomOnCursor() {
        val vw = videoView.width.toFloat()
        val vh = videoView.height.toFloat()
        if (vw <= 1f || vh <= 1f) return
        // Target pan that centers (cursorNormX, cursorNormY) in the zoomed SurfaceView
        panX = (0.5f - cursorNormX) * vw * zoomScale
        panY = (0.5f - cursorNormY) * vh * zoomScale
        applyTransform()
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

                if (abs(dDist) > 6f || hypot(dMidX.toDouble(), dMidY.toDouble()) > 6f) {
                    twoFingerMoved = true
                }

                // Pinch to zoom if finger spread changes noticeably
                if (lastPinchDist > 40f && abs(dDist) > 10f && abs(dDist) > hypot(dMidX.toDouble(), dMidY.toDouble()) * 0.7f) {
                    val ratio = dist / lastPinchDist
                    zoomScale = (zoomScale * ratio).coerceIn(1.0f, 3.5f)
                    if (zoomScale <= 1.02f) {
                        zoomScale = 1.0f; panX = 0f; panY = 0f
                        applyTransform()
                    } else if (zoomFollowsCursor) {
                        centerZoomOnCursor()
                    } else {
                        applyTransform()
                    }
                } else if (zoomScale > 1.05f && mode == Mode.DIRECT && !zoomFollowsCursor) {
                    // Pan while zoomed in Direct mode when auto-follow is off
                    panX += dMidX
                    panY += dMidY
                    applyTransform()
                } else {
                    // Smooth 2-finger scroll wheel scaled by user scrollSensitivity!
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
                        // Instant local cursor estimate for zero-latency zoom follow while waiting for host CTRL_CURSOR_POS
                        cursorNormX = (cursorNormX + rx.toFloat() / screenWidth.coerceAtLeast(1)).coerceIn(0f, 1f)
                        cursorNormY = (cursorNormY + ry.toFloat() / screenHeight.coerceAtLeast(1)).coerceIn(0f, 1f)
                        if (zoomFollowsCursor && zoomScale > 1.05f) {
                            centerZoomOnCursor()
                        }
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
                        if (zoomFollowsCursor && zoomScale > 1.05f) {
                            centerZoomOnCursor()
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
                        sendInput(Protocol.mouseMoveAbs(nx, ny), false)
                        sendInput(Protocol.mouseButton(0, true), true)
                        handler.postDelayed({ sendInput(Protocol.mouseButton(0, false), true) }, 35)
                    }
                }
            }
        }
        return true
    }

    private fun applyTransform() {
        val maxPanX = (videoView.width * (zoomScale - 1f)) * 0.5f
        val maxPanY = (videoView.height * (zoomScale - 1f)) * 0.5f
        panX = panX.coerceIn(-maxPanX, maxPanX)
        panY = panY.coerceIn(-maxPanY, maxPanY)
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
