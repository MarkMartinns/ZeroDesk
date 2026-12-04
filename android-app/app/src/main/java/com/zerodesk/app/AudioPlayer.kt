package com.zerodesk.app

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTrack
import android.os.Build

/**
 * Low-latency Stereo IMA-ADPCM decoder & AudioTrack player matching Windows AudioCapture.cs.
 */
class AudioPlayer {
    private var track: AudioTrack? = null
    private var currentSampleRate = 0
    @Volatile var muted: Boolean = false
    private var pcmScratch = ShortArray(2048)

    companion object {
        private val STEP_TABLE = intArrayOf(
            7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
            50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143, 157, 173, 190, 209, 230,
            253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658, 724, 796, 876, 963,
            1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024, 3327,
            3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487,
            12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
        )
        private val INDEX_TABLE = intArrayOf(
            -1, -1, -1, -1, 2, 4, 6, 8,
            -1, -1, -1, -1, 2, 4, 6, 8
        )
    }

    @Synchronized
    private fun ensureTrack(sampleRate: Int) {
        if (track != null && currentSampleRate == sampleRate) return
        releaseTrack()
        val rate = if (sampleRate in 8000..96000) sampleRate else 48000
        val minBuf = AudioTrack.getMinBufferSize(
            rate,
            AudioFormat.CHANNEL_OUT_STEREO,
            AudioFormat.ENCODING_PCM_16BIT
        ).coerceAtLeast(3840)

        val attrs = AudioAttributes.Builder()
            .setUsage(AudioAttributes.USAGE_MEDIA)
            .setContentType(AudioAttributes.CONTENT_TYPE_MOVIE)
            .build()
        val fmt = AudioFormat.Builder()
            .setSampleRate(rate)
            .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO)
            .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
            .build()

        val builder = AudioTrack.Builder()
            .setAudioAttributes(attrs)
            .setAudioFormat(fmt)
            .setBufferSizeInBytes(minBuf)
            .setTransferMode(AudioTrack.MODE_STREAM)

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            builder.setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
        }

        track = builder.build().apply { play() }
        currentSampleRate = rate
    }

    fun playAdpcmPacket(pkt: ByteArray) {
        if (muted || pkt.size < 11) return
        val sampleRate = Protocol.readU16(pkt, 0)
        val pairCount = Protocol.readU16(pkt, 2)
        if (pairCount <= 0 || 10 + pairCount > pkt.size) return

        var predL = Protocol.readI16(pkt, 4)
        var idxL = (pkt[6].toInt() and 0xFF).coerceIn(0, 88)
        var predR = Protocol.readI16(pkt, 7)
        var idxR = (pkt[9].toInt() and 0xFF).coerceIn(0, 88)

        val totalShorts = pairCount * 2
        if (pcmScratch.size < totalShorts) {
            pcmScratch = ShortArray(totalShorts)
        }

        for (i in 0 until pairCount) {
            val packed = pkt[10 + i].toInt() and 0xFF
            val nl = packed and 0x0F
            val nr = (packed ushr 4) and 0x0F

            // Decode Left
            var step = STEP_TABLE[idxL]
            var diff = step ushr 3
            if ((nl and 4) != 0) diff += step
            if ((nl and 2) != 0) diff += step ushr 1
            if ((nl and 1) != 0) diff += step ushr 2
            predL = if ((nl and 8) != 0) predL - diff else predL + diff
            predL = predL.coerceIn(-32768, 32767)
            idxL = (idxL + INDEX_TABLE[nl]).coerceIn(0, 88)

            // Decode Right
            step = STEP_TABLE[idxR]
            diff = step ushr 3
            if ((nr and 4) != 0) diff += step
            if ((nr and 2) != 0) diff += step ushr 1
            if ((nr and 1) != 0) diff += step ushr 2
            predR = if ((nr and 8) != 0) predR - diff else predR + diff
            predR = predR.coerceIn(-32768, 32767)
            idxR = (idxR + INDEX_TABLE[nr]).coerceIn(0, 88)

            pcmScratch[i * 2] = predL.toShort()
            pcmScratch[i * 2 + 1] = predR.toShort()
        }

        try {
            ensureTrack(sampleRate)
            track?.write(pcmScratch, 0, totalShorts, AudioTrack.WRITE_NON_BLOCKING)
        } catch (_: Exception) {}
    }

    @Synchronized
    private fun releaseTrack() {
        try {
            track?.pause()
            track?.flush()
            track?.release()
        } catch (_: Exception) {}
        track = null
        currentSampleRate = 0
    }

    fun release() = releaseTrack()
}
