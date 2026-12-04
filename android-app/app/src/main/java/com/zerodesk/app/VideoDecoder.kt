package com.zerodesk.app

import android.media.MediaCodec
import android.media.MediaFormat
import android.os.Build
import android.view.Surface
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger

/**
 * Hardware-accelerated H.264 decoder directly targeting a SurfaceView Surface.
 * Configured for absolute minimum glass-to-glass latency (KEY_LOW_LATENCY, zero jitter buffer,
 * immediate render on vsync, drops P-frames cleanly until first IDR arrives).
 */
class VideoDecoder(
    private val onVideoSizeChanged: (Int, Int) -> Unit,
    private val onFrameRendered: () -> Unit
) {
    private val lock = Any()
    private var codec: MediaCodec? = null
    private var surface: Surface? = null
    private var curWidth = 1366
    private var curHeight = 768
    private var drainThread: Thread? = null
    private val running = AtomicBoolean(false)
    private var gotFirstKeyframe = false
    private var ptsCounter = 0L
    val decodedFrames = AtomicInteger(0)

    fun start(targetSurface: Surface, width: Int, height: Int) {
        synchronized(lock) {
            stopInternal()
            surface = targetSurface
            curWidth = if (width > 0) width else 1366
            curHeight = if (height > 0) height else 768
            initCodecLocked(targetSurface, curWidth, curHeight)
        }
    }

    fun reconfigure(width: Int, height: Int) {
        synchronized(lock) {
            val s = surface ?: return
            if (width == curWidth && height == curHeight && codec != null) return
            curWidth = if (width > 0) width else curWidth
            curHeight = if (height > 0) height else curHeight
            stopInternal()
            initCodecLocked(s, curWidth, curHeight)
        }
    }

    private fun initCodecLocked(targetSurface: Surface, w: Int, h: Int) {
        gotFirstKeyframe = false
        ptsCounter = 0L

        val format = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, w, h)
        format.setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, maxOf(w * h, 512 * 1024))
        format.setInteger(MediaFormat.KEY_PRIORITY, 0) // Realtime priority
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
            format.setInteger(MediaFormat.KEY_OPERATING_RATE, Short.MAX_VALUE.toInt())
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            format.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
        }
        // Vendor ultra-low-latency hints (Qualcomm Snapdragon / MediaTek / Exynos)
        format.setInteger("vendor.qti-ext-dec-low-latency.enable", 1)
        format.setInteger("vendor.low-latency.enable", 1)

        var mc: MediaCodec? = null
        try {
            mc = MediaCodec.createDecoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
            mc.configure(format, targetSurface, null, 0)
            mc.start()
        } catch (_: Exception) {
            // Fallback without vendor keys if device rejects unrecognized keys
            try { mc?.release() } catch (_: Exception) {}
            val safeFmt = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, w, h)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                safeFmt.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
            }
            mc = MediaCodec.createDecoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
            mc.configure(safeFmt, targetSurface, null, 0)
            mc.start()
        }

        codec = mc
        running.set(true)
        drainThread = Thread({ drainLoop(mc!!) }, "ZeroDesk-VideoDrain").apply {
            priority = Thread.MAX_PRIORITY
            isDaemon = true
            start()
        }
    }

    fun decodeFrame(h264Data: ByteArray, isKeyframe: Boolean) {
        if (!running.get() || h264Data.isEmpty()) return
        if (!gotFirstKeyframe) {
            if (!isKeyframe) return
            gotFirstKeyframe = true
        }

        val mc = codec ?: return
        try {
            val inIdx = mc.dequeueInputBuffer(8_000)
            if (inIdx >= 0) {
                val inBuf = mc.getInputBuffer(inIdx) ?: return
                inBuf.clear()
                if (h264Data.size > inBuf.capacity()) return
                inBuf.put(h264Data)
                val flags = if (isKeyframe) MediaCodec.BUFFER_FLAG_KEY_FRAME else 0
                val ptsUs = ptsCounter * 16_666L
                ptsCounter++
                mc.queueInputBuffer(inIdx, 0, h264Data.size, ptsUs, flags)
            }
        } catch (_: Exception) {
            // Reset keyframe wait on transient codec error
            gotFirstKeyframe = false
        }
    }

    private fun drainLoop(mc: MediaCodec) {
        val info = MediaCodec.BufferInfo()
        while (running.get()) {
            try {
                val outIdx = mc.dequeueOutputBuffer(info, 12_000)
                when {
                    outIdx >= 0 -> {
                        // Immediate render with NO presentation delay (zero jitter buffer!)
                        mc.releaseOutputBuffer(outIdx, true)
                        decodedFrames.incrementAndGet()
                        onFrameRendered()
                    }
                    outIdx == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED -> {
                        val fmt = mc.outputFormat
                        val w = if (fmt.containsKey(MediaFormat.KEY_WIDTH)) fmt.getInteger(MediaFormat.KEY_WIDTH) else curWidth
                        val h = if (fmt.containsKey(MediaFormat.KEY_HEIGHT)) fmt.getInteger(MediaFormat.KEY_HEIGHT) else curHeight
                        onVideoSizeChanged(w, h)
                    }
                }
            } catch (_: Exception) {
                if (!running.get()) break
                try { Thread.sleep(5) } catch (_: Exception) {}
            }
        }
    }

    private fun stopInternal() {
        running.set(false)
        val dt = drainThread
        drainThread = null
        try { dt?.join(150) } catch (_: Exception) {}
        val mc = codec
        codec = null
        if (mc != null) {
            try { mc.stop() } catch (_: Exception) {}
            try { mc.release() } catch (_: Exception) {}
        }
    }

    fun release() {
        synchronized(lock) {
            stopInternal()
            surface = null
        }
    }
}
