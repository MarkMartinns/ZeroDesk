package com.zerodesk.app

import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import org.json.JSONObject
import java.io.BufferedReader
import java.io.InputStreamReader
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.util.UUID
import java.util.concurrent.TimeUnit

data class HostOffer(
    val name: String,
    val lanIps: List<String>,
    val tcpPort: Int,
    val publicIp: String,
    val publicPort: Int,
    val tunnelUrl: String,
    val upnpMapped: Boolean
)

object NatClient {
    private val STUN_SERVERS = listOf(
        "stun.l.google.com" to 19302,
        "stun1.l.google.com" to 19302,
        "stun.cloudflare.com" to 3478
    )

    private const val SIGNALING_BASE = "https://ntfy.sh"

    private val http = OkHttpClient.Builder()
        .connectTimeout(6, TimeUnit.SECONDS)
        .readTimeout(12, TimeUnit.SECONDS)
        .writeTimeout(6, TimeUnit.SECONDS)
        .build()

    fun queryStun(udpSocket: DatagramSocket): InetSocketAddress? {
        for ((host, port) in STUN_SERVERS) {
            try {
                // Force IPv4 resolution: Android 4G/Wi-Fi dual-stack often returns IPv6 first,
                // which fails IPv4 STUN parsing and leaves P2P UDP without a public endpoint.
                val addr = InetAddress.getAllByName(host).firstOrNull { it is Inet4Address } ?: continue
                val txId = Crypto.randomBytes(12)
                val req = ByteArray(20)
                req[0] = 0x00; req[1] = 0x01
                req[4] = 0x21; req[5] = 0x12; req[6] = 0xA4.toByte(); req[7] = 0x42
                System.arraycopy(txId, 0, req, 8, 12)

                udpSocket.soTimeout = 1600
                udpSocket.send(DatagramPacket(req, req.size, addr, port))

                val buf = ByteArray(256)
                val dp = DatagramPacket(buf, buf.size)
                udpSocket.receive(dp)
                if (dp.length < 20) continue
                if (buf[0] != 0x01.toByte() || buf[1] != 0x01.toByte()) continue
                var txMatch = true
                for (i in 0 until 12) if (buf[8 + i] != txId[i]) { txMatch = false; break }
                if (!txMatch) continue

                val parsed = parseStunMapped(buf, dp.length)
                if (parsed != null) return parsed
            } catch (_: Exception) {}
        }
        return null
    }

    private fun parseStunMapped(data: ByteArray, length: Int): InetSocketAddress? {
        val msgLen = ((data[2].toInt() and 0xFF) shl 8) or (data[3].toInt() and 0xFF)
        val end = minOf(length, 20 + msgLen)
        var pos = 20
        while (pos + 4 <= end) {
            val attrType = ((data[pos].toInt() and 0xFF) shl 8) or (data[pos + 1].toInt() and 0xFF)
            val attrLen = ((data[pos + 2].toInt() and 0xFF) shl 8) or (data[pos + 3].toInt() and 0xFF)
            pos += 4
            if (pos + attrLen > end) break

            if (attrType == 0x0020 && attrLen >= 8 && data[pos + 1] == 0x01.toByte()) {
                val xport = (((data[pos + 2].toInt() and 0xFF) shl 8) or (data[pos + 3].toInt() and 0xFF)) xor 0x2112
                val ip = byteArrayOf(
                    (data[pos + 4].toInt() xor 0x21).toByte(),
                    (data[pos + 5].toInt() xor 0x12).toByte(),
                    (data[pos + 6].toInt() xor 0xA4).toByte(),
                    (data[pos + 7].toInt() xor 0x42).toByte()
                )
                return InetSocketAddress(InetAddress.getByAddress(ip), xport)
            }
            if (attrType == 0x0001 && attrLen >= 8 && data[pos + 1] == 0x01.toByte()) {
                val port = ((data[pos + 2].toInt() and 0xFF) shl 8) or (data[pos + 3].toInt() and 0xFF)
                val ip = data.copyOfRange(pos + 4, pos + 8)
                return InetSocketAddress(InetAddress.getByAddress(ip), port)
            }
            pos += (attrLen + 3) and 3.inv()
        }
        return null
    }

    /**
     * Exchanges encrypted STUN/tunnel offer with the Windows Host via zero-config ntfy.sh signaling.
     * Payload is AES-256-CBC + HMAC-SHA256 encrypted with (HostID + PIN).
     */
    fun requestHostOffer(
        hostId: String,
        pin: String,
        clientPubIp: String,
        clientPubPort: Int,
        timeoutMs: Long = 7000L
    ): HostOffer? {
        val topic = Crypto.computeRendezvousTopic(hostId)
        val reqId = UUID.randomUUID().toString().substring(0, 8)

        var offer: HostOffer? = null
        val subUrl = "$SIGNALING_BASE/$topic-h2c/json?since=2s"
        val subCall = http.newCall(Request.Builder().url(subUrl).get().build())

        // Start listening on -h2c in a helper thread before posting CONNECT to -c2h
        val latch = java.util.concurrent.CountDownLatch(1)
        val listenerThread = Thread({
            try {
                subCall.execute().use { resp ->
                    val body = resp.body ?: return@use
                    val reader = BufferedReader(InputStreamReader(body.byteStream(), Charsets.UTF_8))
                    while (true) {
                        val line = reader.readLine() ?: break
                        if (line.length < 10) continue
                        val msg = try {
                            JSONObject(line).optString("message", "")
                        } catch (_: Exception) { "" }
                        if (msg.isEmpty()) continue
                        val plain = Crypto.decryptSignaling(msg, hostId, pin) ?: continue
                        val parts = plain.split('|')
                        if (parts.size >= 9 && parts[0] == "OFFER" && parts[1] == reqId) {
                            offer = HostOffer(
                                name = parts[2],
                                lanIps = parts[3].split(',').filter { it.isNotBlank() },
                                tcpPort = parts[4].toIntOrNull() ?: 59000,
                                publicIp = parts[5],
                                publicPort = parts[6].toIntOrNull() ?: 0,
                                tunnelUrl = parts[7],
                                upnpMapped = parts[8] == "1"
                            )
                            latch.countDown()
                            break
                        }
                    }
                }
            } catch (_: Exception) {
            } finally {
                latch.countDown()
            }
        }, "ZeroDesk-SigSub")
        listenerThread.isDaemon = true
        listenerThread.start()

        // Brief pause so SSE stream opens before host publishes OFFER
        try { Thread.sleep(250) } catch (_: Exception) {}

        // Post encrypted CONNECT request to -c2h
        try {
            val connectPlain = "CONNECT|$reqId|$clientPubIp|$clientPubPort"
            val enc = Crypto.encryptSignaling(connectPlain, hostId, pin)
            val postReq = Request.Builder()
                .url("$SIGNALING_BASE/$topic-c2h")
                .post(enc.toRequestBody("text/plain".toMediaType()))
                .build()
            http.newCall(postReq).execute().close()
        } catch (_: Exception) {
            subCall.cancel()
            return null
        }

        latch.await(timeoutMs, TimeUnit.MILLISECONDS)
        subCall.cancel()
        return offer
    }
}
