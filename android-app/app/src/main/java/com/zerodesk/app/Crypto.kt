package com.zerodesk.app

import android.util.Base64
import java.nio.charset.StandardCharsets
import java.security.MessageDigest
import java.security.SecureRandom
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.IvParameterSpec
import javax.crypto.spec.SecretKeySpec

object Crypto {
    private val rng = SecureRandom()

    fun randomBytes(count: Int): ByteArray {
        val b = ByteArray(count)
        rng.nextBytes(b)
        return b
    }

    fun normalizeHostId(hostId: String): String = hostId.trim().uppercase()

    fun computeRendezvousTopic(hostId: String): String {
        val norm = normalizeHostId(hostId)
        val hash = hmacSha256(
            "zerodesk-topic-v1".toByteArray(StandardCharsets.UTF_8),
            norm.toByteArray(StandardCharsets.UTF_8)
        )
        val sb = StringBuilder("zd-")
        for (i in 0 until 12) {
            sb.append(String.format("%02x", hash[i].toInt() and 0xFF))
        }
        return sb.toString()
    }

    fun sha256String(s: String): ByteArray {
        val md = MessageDigest.getInstance("SHA-256")
        return md.digest(s.toByteArray(StandardCharsets.UTF_8))
    }

    fun hmacSha256(key: ByteArray, data: ByteArray): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(key, "HmacSHA256"))
        return mac.doFinal(data)
    }

    fun computeAuthHmac(pin: String, serverNonce: ByteArray, clientNonce: ByteArray): ByteArray {
        val tag = "ZD_AUTH_V1".toByteArray(StandardCharsets.UTF_8)
        val msg = ByteArray(serverNonce.size + clientNonce.size + tag.size)
        System.arraycopy(serverNonce, 0, msg, 0, serverNonce.size)
        System.arraycopy(clientNonce, 0, msg, serverNonce.size, clientNonce.size)
        System.arraycopy(tag, 0, msg, serverNonce.size + clientNonce.size, tag.size)
        return hmacSha256(pin.toByteArray(StandardCharsets.UTF_8), msg)
    }

    fun deriveStreamKey(pin: String, serverNonce: ByteArray, clientNonce: ByteArray): ByteArray {
        val tag = "ZD_STREAM_KEY_V1".toByteArray(StandardCharsets.UTF_8)
        val msg = ByteArray(serverNonce.size + clientNonce.size + tag.size)
        System.arraycopy(serverNonce, 0, msg, 0, serverNonce.size)
        System.arraycopy(clientNonce, 0, msg, serverNonce.size, clientNonce.size)
        System.arraycopy(tag, 0, msg, serverNonce.size + clientNonce.size, tag.size)
        return hmacSha256(pin.toByteArray(StandardCharsets.UTF_8), msg)
    }

    fun constantTimeEquals(a: ByteArray, b: ByteArray): Boolean {
        if (a.size != b.size) return false
        var diff = 0
        for (i in a.indices) diff = diff or (a[i].toInt() xor b[i].toInt())
        return diff == 0
    }

    // Encrypt-then-MAC: Base64(IV[16] || AES-256-CBC(plaintext) || HMAC-SHA256(IV || ciphertext)[32])
    fun encryptSignaling(plaintext: String, hostId: String, pin: String): String {
        val norm = normalizeHostId(hostId)
        val encKey = sha256String("enc:$norm:$pin:zerodesk-v1")
        val macKey = sha256String("mac:$norm:$pin:zerodesk-v1")
        val iv = randomBytes(16)

        val cipher = Cipher.getInstance("AES/CBC/PKCS5Padding")
        cipher.init(Cipher.ENCRYPT_MODE, SecretKeySpec(encKey, "AES"), IvParameterSpec(iv))
        val cipherBytes = cipher.doFinal(plaintext.toByteArray(StandardCharsets.UTF_8))

        val ivAndCipher = ByteArray(16 + cipherBytes.size)
        System.arraycopy(iv, 0, ivAndCipher, 0, 16)
        System.arraycopy(cipherBytes, 0, ivAndCipher, 16, cipherBytes.size)

        val mac = hmacSha256(macKey, ivAndCipher)
        val combined = ByteArray(ivAndCipher.size + 32)
        System.arraycopy(ivAndCipher, 0, combined, 0, ivAndCipher.size)
        System.arraycopy(mac, 0, combined, ivAndCipher.size, 32)
        return Base64.encodeToString(combined, Base64.NO_WRAP)
    }

    fun decryptSignaling(base64Payload: String, hostId: String, pin: String): String? {
        return try {
            val combined = Base64.decode(base64Payload.trim(), Base64.DEFAULT)
            if (combined.size < 16 + 16 + 32) return null

            val norm = normalizeHostId(hostId)
            val encKey = sha256String("enc:$norm:$pin:zerodesk-v1")
            val macKey = sha256String("mac:$norm:$pin:zerodesk-v1")

            val dataLen = combined.size - 32
            val ivAndCipher = combined.copyOfRange(0, dataLen)
            val recvMac = combined.copyOfRange(dataLen, combined.size)
            val expectedMac = hmacSha256(macKey, ivAndCipher)
            if (!constantTimeEquals(recvMac, expectedMac)) return null

            val iv = ivAndCipher.copyOfRange(0, 16)
            val cipherBytes = ivAndCipher.copyOfRange(16, dataLen)
            val cipher = Cipher.getInstance("AES/CBC/PKCS5Padding")
            cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(encKey, "AES"), IvParameterSpec(iv))
            val plain = cipher.doFinal(cipherBytes)
            String(plain, StandardCharsets.UTF_8)
        } catch (_: Exception) {
            null
        }
    }

    // Fast RFC 7539 ChaCha20 XOR in-place (exact mirror of C# Crypto.ChaCha20Xor)
    fun chaCha20Xor(key32: ByteArray, nonce64: Long, data: ByteArray, offset: Int, length: Int) {
        val state = IntArray(16)
        val working = IntArray(16)
        val block = ByteArray(64)

        state[0] = 0x61707865
        state[1] = 0x3320646e
        state[2] = 0x79622d32
        state[3] = 0x6b206574
        for (i in 0 until 8) {
            state[4 + i] = (key32[i * 4].toInt() and 0xFF) or
                ((key32[i * 4 + 1].toInt() and 0xFF) shl 8) or
                ((key32[i * 4 + 2].toInt() and 0xFF) shl 16) or
                ((key32[i * 4 + 3].toInt() and 0xFF) shl 24)
        }
        state[12] = 1
        state[13] = 0
        state[14] = (nonce64 and 0xFFFFFFFFL).toInt()
        state[15] = ((nonce64 ushr 32) and 0xFFFFFFFFL).toInt()

        var pos = 0
        while (pos < length) {
            System.arraycopy(state, 0, working, 0, 16)
            for (r in 0 until 10) {
                qr(working, 0, 4, 8, 12)
                qr(working, 1, 5, 9, 13)
                qr(working, 2, 6, 10, 14)
                qr(working, 3, 7, 11, 15)
                qr(working, 0, 5, 10, 15)
                qr(working, 1, 6, 11, 12)
                qr(working, 2, 7, 8, 13)
                qr(working, 3, 4, 9, 14)
            }
            for (i in 0 until 16) {
                val v = working[i] + state[i]
                block[i * 4] = (v and 0xFF).toByte()
                block[i * 4 + 1] = ((v ushr 8) and 0xFF).toByte()
                block[i * 4 + 2] = ((v ushr 16) and 0xFF).toByte()
                block[i * 4 + 3] = ((v ushr 24) and 0xFF).toByte()
            }
            state[12] = state[12] + 1

            val n = minOf(64, length - pos)
            for (i in 0 until n) {
                data[offset + pos + i] = (data[offset + pos + i].toInt() xor block[i].toInt()).toByte()
            }
            pos += n
        }
    }

    private fun qr(x: IntArray, a: Int, b: Int, c: Int, d: Int) {
        x[a] += x[b]; x[d] = Integer.rotateLeft(x[d] xor x[a], 16)
        x[c] += x[d]; x[b] = Integer.rotateLeft(x[b] xor x[c], 12)
        x[a] += x[b]; x[d] = Integer.rotateLeft(x[d] xor x[a], 8)
        x[c] += x[d]; x[b] = Integer.rotateLeft(x[b] xor x[c], 7)
    }
}
