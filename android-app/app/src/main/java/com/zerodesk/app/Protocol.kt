package com.zerodesk.app

import java.nio.charset.StandardCharsets

object Protocol {
    val MAGIC_TCP = byteArrayOf('Z'.code.toByte(), 'D'.code.toByte(), '0'.code.toByte(), '1'.code.toByte())

    const val MSG_VIDEO: Byte = 0x01
    const val MSG_AUDIO: Byte = 0x02
    const val MSG_INPUT: Byte = 0x03
    const val MSG_CTRL: Byte = 0x04
    const val MSG_PING: Byte = 0x05
    const val MSG_PONG: Byte = 0x06
    const val MSG_AUTH_CHALLENGE: Byte = 0x10
    const val MSG_AUTH_RESPONSE: Byte = 0x11
    const val MSG_AUTH_OK: Byte = 0x12
    const val MSG_AUTH_FAIL: Byte = 0x13
    const val MSG_REQ_IDR: Byte = 0x14
    const val MSG_UDP_PUNCH: Byte = 0x15
    const val MSG_UDP_ACK: Byte = 0x16

    const val FLAG_KEYFRAME: Byte = 0x01
    const val FLAG_ENCRYPTED: Byte = 0x02

    const val INPUT_MOUSE_MOVE_ABS: Byte = 0x01
    const val INPUT_MOUSE_MOVE_REL: Byte = 0x02
    const val INPUT_MOUSE_BTN: Byte = 0x03
    const val INPUT_MOUSE_WHEEL: Byte = 0x04
    const val INPUT_KEY_VK: Byte = 0x05
    const val INPUT_KEY_UNICODE: Byte = 0x06
    const val INPUT_COMBO: Byte = 0x07
    const val INPUT_ANDROID_NAV: Byte = 0x08

    const val CTRL_SET_QUALITY: Byte = 0x01
    const val CTRL_SET_AUDIO: Byte = 0x02
    const val CTRL_SCREEN_INFO: Byte = 0x03
    const val CTRL_CURSOR_POS: Byte = 0x04
    const val CTRL_CLIPBOARD: Byte = 0x05

    const val UDP_HEADER_SIZE = 16

    fun writeU16(buf: ByteArray, off: Int, v: Int) {
        buf[off] = ((v ushr 8) and 0xFF).toByte()
        buf[off + 1] = (v and 0xFF).toByte()
    }

    fun writeI16(buf: ByteArray, off: Int, v: Int) = writeU16(buf, off, v and 0xFFFF)

    fun writeU32(buf: ByteArray, off: Int, v: Long) {
        buf[off] = ((v ushr 24) and 0xFF).toByte()
        buf[off + 1] = ((v ushr 16) and 0xFF).toByte()
        buf[off + 2] = ((v ushr 8) and 0xFF).toByte()
        buf[off + 3] = (v and 0xFF).toByte()
    }

    fun writeI64(buf: ByteArray, off: Int, v: Long) {
        writeU32(buf, off, v ushr 32)
        writeU32(buf, off + 4, v and 0xFFFFFFFFL)
    }

    fun readU16(buf: ByteArray, off: Int): Int {
        return ((buf[off].toInt() and 0xFF) shl 8) or (buf[off + 1].toInt() and 0xFF)
    }

    fun readI16(buf: ByteArray, off: Int): Int {
        return readU16(buf, off).toShort().toInt()
    }

    fun readU32(buf: ByteArray, off: Int): Long {
        return ((buf[off].toLong() and 0xFF) shl 24) or
            ((buf[off + 1].toLong() and 0xFF) shl 16) or
            ((buf[off + 2].toLong() and 0xFF) shl 8) or
            (buf[off + 3].toLong() and 0xFF)
    }

    fun readI64(buf: ByteArray, off: Int): Long {
        return (readU32(buf, off) shl 32) or readU32(buf, off + 4)
    }

    fun buildStreamFrame(msgType: Byte, flags: Byte, frameId: Long, payload: ByteArray): ByteArray {
        val frame = ByteArray(10 + payload.size)
        frame[0] = msgType
        frame[1] = flags
        writeU32(frame, 2, frameId)
        writeU32(frame, 6, payload.size.toLong())
        if (payload.isNotEmpty()) {
            System.arraycopy(payload, 0, frame, 10, payload.size)
        }
        return frame
    }

    fun mouseMoveAbs(nx: Int, ny: Int): ByteArray {
        val b = ByteArray(5)
        b[0] = INPUT_MOUSE_MOVE_ABS
        writeU16(b, 1, nx.coerceIn(0, 65535))
        writeU16(b, 3, ny.coerceIn(0, 65535))
        return b
    }

    fun mouseMoveRel(dx: Int, dy: Int): ByteArray {
        val b = ByteArray(5)
        b[0] = INPUT_MOUSE_MOVE_REL
        writeI16(b, 1, dx.coerceIn(-32000, 32000))
        writeI16(b, 3, dy.coerceIn(-32000, 32000))
        return b
    }

    fun mouseButton(btn: Int, down: Boolean): ByteArray {
        return byteArrayOf(INPUT_MOUSE_BTN, btn.toByte(), if (down) 1 else 0)
    }

    fun mouseWheel(dy: Int, dx: Int = 0): ByteArray {
        val b = ByteArray(5)
        b[0] = INPUT_MOUSE_WHEEL
        writeI16(b, 1, dy.coerceIn(-32000, 32000))
        writeI16(b, 3, dx.coerceIn(-32000, 32000))
        return b
    }

    fun keyVk(vk: Int, down: Boolean, extended: Boolean = false): ByteArray {
        val b = ByteArray(5)
        b[0] = INPUT_KEY_VK
        writeU16(b, 1, vk)
        b[3] = if (down) 1 else 0
        b[4] = if (extended) 1 else 0
        return b
    }

    fun keyUnicode(text: String): ByteArray {
        val utf16 = text.toByteArray(StandardCharsets.UTF_16LE)
        val b = ByteArray(3 + utf16.size)
        b[0] = INPUT_KEY_UNICODE
        writeU16(b, 1, utf16.size)
        System.arraycopy(utf16, 0, b, 3, utf16.size)
        return b
    }

    fun keyCombo(vararg vks: Int): ByteArray {
        val b = ByteArray(2 + vks.size * 2)
        b[0] = INPUT_COMBO
        b[1] = vks.size.toByte()
        for (i in vks.indices) {
            writeU16(b, 2 + i * 2, vks[i])
        }
        return b
    }

    fun androidNav(action: Int): ByteArray = byteArrayOf(INPUT_ANDROID_NAV, action.toByte())

    fun clipboardPayload(text: String, maxBytes: Int): ByteArray? {
        if (text.isEmpty()) return null
        val utf8 = text.toByteArray(StandardCharsets.UTF_8)
        var len = utf8.size
        if (len > maxBytes) {
            len = maxBytes
            while (len > 0 && (utf8[len - 1].toInt() and 0xC0) == 0x80) len--
            if (len > 0 && (utf8[len - 1].toInt() and 0x80) != 0) len--
            if (len <= 0) return null
        }
        val b = ByteArray(1 + len)
        b[0] = CTRL_CLIPBOARD
        System.arraycopy(utf8, 0, b, 1, len)
        return b
    }
}
