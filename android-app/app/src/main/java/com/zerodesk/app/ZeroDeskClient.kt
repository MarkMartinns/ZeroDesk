package com.zerodesk.app

import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString
import okio.ByteString.Companion.toByteString
import java.io.DataInputStream
import java.io.OutputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CountDownLatch
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong

interface ClientCallbacks {
    fun onStatus(message: String)
    fun onConnected(transportLabel: String, screenW: Int, screenH: Int, encW: Int, encH: Int, audioOn: Boolean, discoveredLanIp: String?)
    fun onScreenInfo(screenW: Int, screenH: Int, encW: Int, encH: Int)
    fun onCursorPosition(normX: Int, normY: Int)
    fun onClipboardReceived(text: String)
    fun onVideoFrame(data: ByteArray, isKeyframe: Boolean)
    fun onAudioPacket(data: ByteArray)
    fun onTelemetry(rttMs: Long)
    fun onError(reason: String)
    fun onDisconnected()
}

/**
 * 3-Tier Ultra-Low-Latency Smart Client:
 *   Tier 1: Direct LAN / USB Raw TCP (TCP_NODELAY) -> ~10-25ms
 *   Tier 2: Direct Internet P2P UDP Hole Punching (STUN + ChaCha20) -> ~25-55ms (No VPN!)
 *   Tier 3: Automatic Cloudflare Quick Tunnel (WSS WebSocket) -> pierces 100% CGNAT (No VPN!)
 */
class ZeroDeskClient(
    private val host: SavedHost,
    private val cb: ClientCallbacks
) {
    private val stopped = AtomicBoolean(false)
    private var mainThread: Thread? = null

    // Active transport state
    @Volatile private var tcpSocket: Socket? = null
    @Volatile private var tcpOut: OutputStream? = null
    private val tcpWriteLock = Any()

    @Volatile private var udpSocket: DatagramSocket? = null
    @Volatile private var udpPeer: InetSocketAddress? = null
    @Volatile private var udpToken: Long = 0
    @Volatile private var streamKey: ByteArray? = null

    @Volatile private var ws: WebSocket? = null
    private val wsHttp = OkHttpClient.Builder()
        .connectTimeout(7, TimeUnit.SECONDS)
        .readTimeout(0, TimeUnit.MILLISECONDS)
        .pingInterval(15, TimeUnit.SECONDS)
        .build()

    // Reliable UDP input tracking
    private val inputSeq = AtomicInteger(1)
    private val pendingAcks = ConcurrentHashMap<Long, ByteArray>()
    private val lastIdrReqMs = AtomicLong(0)

    fun start() {
        stopped.set(false)
        mainThread = Thread({ connectCascade() }, "ZeroDesk-Client").apply {
            isDaemon = true
            start()
        }
    }

    fun disconnect() {
        if (!stopped.compareAndSet(false, true)) return
        try { tcpSocket?.close() } catch (_: Exception) {}
        try { udpSocket?.close() } catch (_: Exception) {}
        try { ws?.close(1000, "bye") } catch (_: Exception) {}
        tcpSocket = null
        tcpOut = null
        udpSocket = null
        ws = null
    }

    fun sendInput(payload: ByteArray, reliable: Boolean = true) {
        if (stopped.get()) return
        val seq = if (reliable) inputSeq.incrementAndGet().toLong() else 0L

        val out = tcpOut
        if (out != null) {
            val frame = Protocol.buildStreamFrame(Protocol.MSG_INPUT, 0, seq, payload)
            ThreadPool.exec(reliable) {
                try {
                    synchronized(tcpWriteLock) {
                        out.write(frame)
                        out.flush()
                    }
                } catch (_: Exception) {}
            }
            return
        }

        val w = ws
        if (w != null) {
            val frame = Protocol.buildStreamFrame(Protocol.MSG_INPUT, 0, seq, payload)
            w.send(frame.toByteString())
            return
        }

        val us = udpSocket
        val peer = udpPeer
        if (us != null && peer != null && udpToken != 0L) {
            val pkt = buildUdpPacket(udpToken, Protocol.MSG_INPUT, Protocol.FLAG_ENCRYPTED, seq, 0, 1, payload, streamKey)
            if (reliable) pendingAcks[seq] = pkt
            ThreadPool.exec {
                try { us.send(DatagramPacket(pkt, pkt.size, peer)) } catch (_: Exception) {}
                if (reliable) {
                    // Retry up to 3 times if no ACK arrives
                    for (attempt in 0 until 3) {
                        try { Thread.sleep(35) } catch (_: Exception) { break }
                        if (!pendingAcks.containsKey(seq) || stopped.get()) break
                        try { us.send(DatagramPacket(pkt, pkt.size, peer)) } catch (_: Exception) {}
                    }
                    pendingAcks.remove(seq)
                }
            }
        }
    }

    fun sendQualityPreset(preset: Int) {
        sendControl(byteArrayOf(Protocol.CTRL_SET_QUALITY, preset.toByte()))
    }

    fun sendAudioToggle(enabled: Boolean) {
        sendControl(byteArrayOf(Protocol.CTRL_SET_AUDIO, if (enabled) 1 else 0))
    }

    fun sendClipboard(text: String) {
        val maxBytes = if (tcpOut == null && ws == null) 1080 else 65536
        val pay = Protocol.clipboardPayload(text, maxBytes) ?: return
        sendControl(pay)
    }

    fun requestKeyframe() {
        val now = System.currentTimeMillis()
        if (now - lastIdrReqMs.get() < 280) return
        lastIdrReqMs.set(now)
        sendRawMessage(Protocol.MSG_REQ_IDR, 0, ByteArray(0))
    }

    private fun sendControl(payload: ByteArray) {
        val seq = inputSeq.incrementAndGet().toLong()
        sendRawMessage(Protocol.MSG_CTRL, seq, payload)
    }

    private fun sendRawMessage(msgType: Byte, frameId: Long, payload: ByteArray) {
        if (stopped.get()) return
        val out = tcpOut
        if (out != null) {
            val frame = Protocol.buildStreamFrame(msgType, 0, frameId, payload)
            ThreadPool.exec(true) {
                try {
                    synchronized(tcpWriteLock) {
                        out.write(frame)
                        out.flush()
                    }
                } catch (_: Exception) {}
            }
            return
        }
        val w = ws
        if (w != null) {
            val frame = Protocol.buildStreamFrame(msgType, 0, frameId, payload)
            w.send(frame.toByteString())
            return
        }
        val us = udpSocket
        val peer = udpPeer
        if (us != null && peer != null && udpToken != 0L) {
            val encFlag = if (payload.isNotEmpty()) Protocol.FLAG_ENCRYPTED else 0.toByte()
            val pkt = buildUdpPacket(udpToken, msgType, encFlag, frameId, 0, 1, payload, if (encFlag.toInt() != 0) streamKey else null)
            ThreadPool.exec {
                try { us.send(DatagramPacket(pkt, pkt.size, peer)) } catch (_: Exception) {}
            }
        }
    }

    private fun connectCascade() {
        // === TIER 1: Direct LAN / USB Raw TCP ===
        if (host.lastLanIp.isNotBlank()) {
            cb.onStatus("Conectando no Wi-Fi Local (${host.lastLanIp})...")
            val res = tryConnectRawTcp(host.lastLanIp, host.tcpPort, 1200, "⚡ Wi-Fi Local")
            if (res == ConnectOutcome.AUTH_FAILED) {
                cb.onError("PIN incorreto! Verifique o PIN no ZeroDesk Host do notebook.")
                return
            }
            if (res == ConnectOutcome.CONNECTED) return
        }

        if (stopped.get()) return

        if (host.hostId.isBlank()) {
            cb.onError("Não foi possível alcançar ${host.lastLanIp}. Informe o ID do Notebook para conectar pela internet.")
            return
        }

        // === TIER 2: Encrypted Zero-Config Signaling + Direct P2P UDP Hole Punching ===
        cb.onStatus("Localizando dispositivo ${host.hostId} pela internet...")
        val punchSock = DatagramSocket()
        val myStun = NatClient.queryStun(punchSock)
        val cIp = myStun?.address?.hostAddress ?: ""
        val cPort = myStun?.port ?: 0

        val offer = NatClient.requestHostOffer(host.hostId, host.pin, cIp, cPort, 7500)
        if (stopped.get()) {
            punchSock.close()
            return
        }
        if (offer == null) {
            punchSock.close()
            cb.onError("Dispositivo offline ou PIN incorreto.\nNo Windows, abra o ZeroDesk Host.\nNo Android/Projetor, clique em 'Iniciar Compartilhamento de Tela'.")
            return
        }

        // Tier 1b: Maybe notebook changed local Wi-Fi IP — try offer's LAN IPs quickly (600ms)!
        for (lanIp in offer.lanIps) {
            if (stopped.get()) { punchSock.close(); return }
            if (lanIp == host.lastLanIp) continue
            cb.onStatus("Testando Wi-Fi Local ($lanIp)...")
            val r = tryConnectRawTcp(lanIp, offer.tcpPort, 650, "⚡ Wi-Fi Local")
            if (r == ConnectOutcome.AUTH_FAILED) {
                punchSock.close()
                cb.onError("PIN incorreto!")
                return
            }
            if (r == ConnectOutcome.CONNECTED) {
                punchSock.close()
                return
            }
        }

        // Tier 2: Direct P2P UDP Hole Punching to host's STUN public IP:port!
        if (offer.publicIp.isNotBlank() && offer.publicPort > 0) {
            cb.onStatus("Conectando P2P Direto (UDP sem VPN)...")
            val udpRes = tryConnectP2pUdp(punchSock, offer.publicIp, offer.publicPort, offer.lanIps.firstOrNull())
            if (udpRes == ConnectOutcome.AUTH_FAILED) {
                punchSock.close()
                cb.onError("PIN incorreto!")
                return
            }
            if (udpRes == ConnectOutcome.CONNECTED) return
        }
        try { punchSock.close() } catch (_: Exception) {}

        if (stopped.get()) return

        // Tier 2b: If router mapped UPnP TCP, try direct public TCP!
        if (offer.upnpMapped && offer.publicIp.isNotBlank()) {
            cb.onStatus("Conectando P2P Direto (UPnP TCP)...")
            val r = tryConnectRawTcp(offer.publicIp, offer.tcpPort, 1800, "🌐 P2P Direto")
            if (r == ConnectOutcome.AUTH_FAILED) { cb.onError("PIN incorreto!"); return }
            if (r == ConnectOutcome.CONNECTED) return
        }

        // === TIER 3: Zero-Config Cloudflare Quick Tunnel (WSS WebSocket — pierces 100% of CGNATs!) ===
        if (offer.tunnelUrl.isNotBlank()) {
            cb.onStatus("Conectando via Túnel 4G/CGNAT (sem VPN)...")
            var wsRes = tryConnectWebSocket(offer.tunnelUrl, offer.lanIps.firstOrNull())
            if (wsRes == ConnectOutcome.UNREACHABLE && !stopped.get()) {
                // Fresh trycloudflare.com subdomains can take ~2s for global DNS propagation
                cb.onStatus("Aguardando Túnel 4G/CGNAT propagar...")
                try { Thread.sleep(2200) } catch (_: Exception) {}
                if (!stopped.get()) {
                    wsRes = tryConnectWebSocket(offer.tunnelUrl, offer.lanIps.firstOrNull())
                }
            }
            if (wsRes == ConnectOutcome.AUTH_FAILED) { cb.onError("PIN incorreto!"); return }
            if (wsRes == ConnectOutcome.CONNECTED) return
        }

        if (!stopped.get()) {
            cb.onError("Rede restrita (CGNAT duplo) bloqueou P2P direto.\nNo PC, ative o 'Túnel 4G/CGNAT' no ZeroDesk Host.\nNo Android/Projetor, aguarde 'Túnel 4G/CGNAT: Ativo' na tela de compartilhamento e tente novamente.")
        }
    }

    private enum class ConnectOutcome { CONNECTED, AUTH_FAILED, UNREACHABLE }

    // ================= TIER 1: RAW TCP =================

    private fun tryConnectRawTcp(ip: String, port: Int, connectTimeoutMs: Int, label: String): ConnectOutcome {
        var sock: Socket? = null
        try {
            sock = Socket()
            sock.tcpNoDelay = true
            sock.receiveBufferSize = 256 * 1024
            sock.sendBufferSize = 65536
            sock.connect(InetSocketAddress(ip, port), connectTimeoutMs)
            sock.soTimeout = 6000

            val out = sock.getOutputStream()
            val inp = DataInputStream(sock.getInputStream())

            // Send magic "ZD01"
            out.write(Protocol.MAGIC_TCP)
            out.flush()

            // Read AUTH_CHALLENGE
            val chalHdr = ByteArray(10)
            inp.readFully(chalHdr)
            if (chalHdr[0] != Protocol.MSG_AUTH_CHALLENGE) { sock.close(); return ConnectOutcome.UNREACHABLE }
            val chalLen = Protocol.readU32(chalHdr, 6).toInt()
            val chalPay = ByteArray(chalLen)
            inp.readFully(chalPay)
            if (chalLen < 16) { sock.close(); return ConnectOutcome.UNREACHABLE }

            val serverNonce = chalPay.copyOfRange(0, 16)
            val clientNonce = Crypto.randomBytes(16)
            val hmac = Crypto.computeAuthHmac(host.pin, serverNonce, clientNonce)
            val respPay = ByteArray(48)
            System.arraycopy(clientNonce, 0, respPay, 0, 16)
            System.arraycopy(hmac, 0, respPay, 16, 32)
            out.write(Protocol.buildStreamFrame(Protocol.MSG_AUTH_RESPONSE, 0, 0, respPay))
            out.flush()

            // Read AUTH_OK or AUTH_FAIL
            val okHdr = ByteArray(10)
            inp.readFully(okHdr)
            if (okHdr[0] == Protocol.MSG_AUTH_FAIL) { sock.close(); return ConnectOutcome.AUTH_FAILED }
            if (okHdr[0] != Protocol.MSG_AUTH_OK) { sock.close(); return ConnectOutcome.UNREACHABLE }
            val okLen = Protocol.readU32(okHdr, 6).toInt()
            val okPay = ByteArray(okLen)
            inp.readFully(okPay)

            val screenW = Protocol.readU16(okPay, 4)
            val screenH = Protocol.readU16(okPay, 6)
            val encW = Protocol.readU16(okPay, 8)
            val encH = Protocol.readU16(okPay, 10)
            val audioOn = okPay.size > 13 && okPay[13].toInt() != 0

            tcpSocket = sock
            tcpOut = out
            sock.soTimeout = 15000

            cb.onConnected(label, screenW, screenH, encW, encH, audioOn, ip)
            startPingLoop()

            // Read loop on this thread until disconnected
            val hdr = ByteArray(10)
            while (!stopped.get()) {
                inp.readFully(hdr)
                val mt = hdr[0]
                val flags = hdr[1]
                val len = Protocol.readU32(hdr, 6).toInt()
                if (len < 0 || len > 4 * 1024 * 1024) break
                val payload = if (len > 0) ByteArray(len).also { inp.readFully(it) } else ByteArray(0)
                dispatchIncoming(mt, flags, payload)
            }
            cb.onDisconnected()
            return ConnectOutcome.CONNECTED
        } catch (_: Exception) {
            try { sock?.close() } catch (_: Exception) {}
            if (tcpSocket != null) {
                tcpSocket = null
                tcpOut = null
                cb.onDisconnected()
                return ConnectOutcome.CONNECTED
            }
            return ConnectOutcome.UNREACHABLE
        }
    }

    // ================= TIER 2: P2P DIRECT UDP (HOLE PUNCHING) =================

    private fun tryConnectP2pUdp(sock: DatagramSocket, pubIp: String, pubPort: Int, discoveredLanIp: String?): ConnectOutcome {
        try {
            val resolvedIp = InetAddress.getAllByName(pubIp).firstOrNull { it is Inet4Address } ?: InetAddress.getByName(pubIp)
            val peer = InetSocketAddress(resolvedIp, pubPort)
            sock.receiveBufferSize = 512 * 1024
            sock.sendBufferSize = 256 * 1024
            sock.soTimeout = 150

            val punchPkt = buildUdpPacket(0, Protocol.MSG_UDP_PUNCH, 0, 0, 0, 1, Protocol.MAGIC_TCP, null)
            val recvBuf = ByteArray(2048)

            var serverNonce: ByteArray? = null
            val punchDeadline = System.currentTimeMillis() + 2600
            while (!stopped.get() && System.currentTimeMillis() < punchDeadline && serverNonce == null) {
                sock.send(DatagramPacket(punchPkt, punchPkt.size, peer))
                try {
                    val dp = DatagramPacket(recvBuf, recvBuf.size)
                    sock.receive(dp)
                    if (dp.length >= Protocol.UDP_HEADER_SIZE) {
                        val mt = recvBuf[4]
                        val plen = Protocol.readU16(recvBuf, 14)
                        if (mt == Protocol.MSG_AUTH_CHALLENGE && plen >= 16) {
                            serverNonce = recvBuf.copyOfRange(Protocol.UDP_HEADER_SIZE, Protocol.UDP_HEADER_SIZE + 16)
                        }
                    }
                } catch (_: Exception) {}
            }

            val sNonce = serverNonce ?: return ConnectOutcome.UNREACHABLE

            // Send AUTH_RESPONSE
            val cNonce = Crypto.randomBytes(16)
            val hmac = Crypto.computeAuthHmac(host.pin, sNonce, cNonce)
            val respPay = ByteArray(48)
            System.arraycopy(cNonce, 0, respPay, 0, 16)
            System.arraycopy(hmac, 0, respPay, 16, 32)
            val authPkt = buildUdpPacket(0, Protocol.MSG_AUTH_RESPONSE, 0, 0, 0, 1, respPay, null)

            var okPay: ByteArray? = null
            val authDeadline = System.currentTimeMillis() + 2000
            while (!stopped.get() && System.currentTimeMillis() < authDeadline && okPay == null) {
                sock.send(DatagramPacket(authPkt, authPkt.size, peer))
                try {
                    val dp = DatagramPacket(recvBuf, recvBuf.size)
                    sock.receive(dp)
                    if (dp.length >= Protocol.UDP_HEADER_SIZE) {
                        val mt = recvBuf[4]
                        val plen = Protocol.readU16(recvBuf, 14)
                        if (mt == Protocol.MSG_AUTH_FAIL) return ConnectOutcome.AUTH_FAILED
                        if (mt == Protocol.MSG_AUTH_OK && plen >= 14) {
                            okPay = recvBuf.copyOfRange(Protocol.UDP_HEADER_SIZE, Protocol.UDP_HEADER_SIZE + plen)
                        }
                    }
                } catch (_: Exception) {}
            }

            val ok = okPay ?: return ConnectOutcome.UNREACHABLE

            val token = Protocol.readU32(ok, 0)
            val screenW = Protocol.readU16(ok, 4)
            val screenH = Protocol.readU16(ok, 6)
            val encW = Protocol.readU16(ok, 8)
            val encH = Protocol.readU16(ok, 10)
            val audioOn = ok.size > 13 && ok[13].toInt() != 0

            udpSocket = sock
            udpPeer = peer
            udpToken = token
            streamKey = Crypto.deriveStreamKey(host.pin, sNonce, cNonce)
            sock.soTimeout = 5000

            cb.onConnected("🌐 P2P Direto (UDP)", screenW, screenH, encW, encH, audioOn, discoveredLanIp)
            startPingLoop()

            // Zero-jitter-buffer UDP frame reassembler
            var curFrameId = -1L
            var curFrameFlags: Byte = 0
            var curFragCount = 0
            var curFragsRecv = 0
            var curFrags: Array<ByteArray?>? = null
            var curTotalBytes = 0
            var lastPacketMs = System.currentTimeMillis()

            while (!stopped.get()) {
                try {
                    val dp = DatagramPacket(recvBuf, recvBuf.size)
                    sock.receive(dp)
                    lastPacketMs = System.currentTimeMillis()
                    if (dp.length < Protocol.UDP_HEADER_SIZE) continue
                    val pktToken = Protocol.readU32(recvBuf, 0)
                    if (pktToken != token) continue

                    val mt = recvBuf[4]
                    val flags = recvBuf[5]
                    val frameId = Protocol.readU32(recvBuf, 6)
                    val fragIdx = Protocol.readU16(recvBuf, 10)
                    val fragCnt = Protocol.readU16(recvBuf, 12)
                    val plen = Protocol.readU16(recvBuf, 14)
                    if (Protocol.UDP_HEADER_SIZE + plen > dp.length) continue

                    val payload = recvBuf.copyOfRange(Protocol.UDP_HEADER_SIZE, Protocol.UDP_HEADER_SIZE + plen)
                    if ((flags.toInt() and Protocol.FLAG_ENCRYPTED.toInt()) != 0) {
                        val sk = streamKey
                        if (sk != null) {
                            val nonce64 = ((mt.toLong() and 0xFF) shl 56) or ((frameId and 0xFFFFFFFFL) shl 16) or (fragIdx.toLong() and 0xFFFF)
                            Crypto.chaCha20Xor(sk, nonce64, payload, 0, payload.size)
                        }
                    }

                    if (mt == Protocol.MSG_UDP_ACK) {
                        if (payload.size >= 4) pendingAcks.remove(Protocol.readU32(payload, 0))
                        continue
                    }

                    if (mt != Protocol.MSG_VIDEO) {
                        dispatchIncoming(mt, flags, payload)
                        continue
                    }

                    // Video frame fragment reassembly
                    if (fragCnt <= 0 || fragIdx >= fragCnt) continue
                    if (frameId < curFrameId) continue // drop late packet from already-passed frame

                    if (frameId > curFrameId) {
                        if (curFrameId >= 0 && curFragsRecv < curFragCount) {
                            // Previous frame lost a packet -> immediately ask host for fresh IDR!
                            requestKeyframe()
                        }
                        curFrameId = frameId
                        curFrameFlags = flags
                        curFragCount = fragCnt
                        curFragsRecv = 0
                        curTotalBytes = 0
                        curFrags = arrayOfNulls(fragCnt)
                    }

                    val arr = curFrags ?: continue
                    if (arr[fragIdx] == null) {
                        arr[fragIdx] = payload
                        curFragsRecv++
                        curTotalBytes += payload.size
                    }

                    if (curFragsRecv == curFragCount) {
                        val full = ByteArray(curTotalBytes)
                        var pos = 0
                        for (part in arr) {
                            if (part != null) {
                                System.arraycopy(part, 0, full, pos, part.size)
                                pos += part.size
                            }
                        }
                        val isKey = (curFrameFlags.toInt() and Protocol.FLAG_KEYFRAME.toInt()) != 0
                        cb.onVideoFrame(full, isKey)
                        curFrags = null
                    }
                } catch (_: java.net.SocketTimeoutException) {
                    if (System.currentTimeMillis() - lastPacketMs > 15000) break
                }
            }
            cb.onDisconnected()
            return ConnectOutcome.CONNECTED
        } catch (_: Exception) {
            if (udpSocket != null) {
                cb.onDisconnected()
                return ConnectOutcome.CONNECTED
            }
            return ConnectOutcome.UNREACHABLE
        }
    }

    // ================= TIER 3: WEBSOCKET TUNNEL (WSS) =================

    private fun tryConnectWebSocket(tunnelUrl: String, discoveredLanIp: String?): ConnectOutcome {
        val openLatch = CountDownLatch(1)
        val closeLatch = CountDownLatch(1)
        var outcome = ConnectOutcome.UNREACHABLE
        val authDone = AtomicBoolean(false)

        val listener = object : WebSocketListener() {
            override fun onMessage(webSocket: WebSocket, bytes: ByteString) {
                val raw = bytes.toByteArray()
                if (raw.size < 10) return
                val mt = raw[0]
                val flags = raw[1]
                val innerLen = Protocol.readU32(raw, 6).toInt()
                if (10 + innerLen > raw.size) return
                val payload = raw.copyOfRange(10, 10 + innerLen)

                if (!authDone.get()) {
                    if (mt == Protocol.MSG_AUTH_CHALLENGE && payload.size >= 16) {
                        val sNonce = payload.copyOfRange(0, 16)
                        val cNonce = Crypto.randomBytes(16)
                        val hmac = Crypto.computeAuthHmac(host.pin, sNonce, cNonce)
                        val resp = ByteArray(48)
                        System.arraycopy(cNonce, 0, resp, 0, 16)
                        System.arraycopy(hmac, 0, resp, 16, 32)
                        webSocket.send(Protocol.buildStreamFrame(Protocol.MSG_AUTH_RESPONSE, 0, 0, resp).toByteString())
                    } else if (mt == Protocol.MSG_AUTH_FAIL) {
                        outcome = ConnectOutcome.AUTH_FAILED
                        openLatch.countDown()
                        webSocket.close(1000, "auth_fail")
                    } else if (mt == Protocol.MSG_AUTH_OK && payload.size >= 14) {
                        authDone.set(true)
                        ws = webSocket
                        outcome = ConnectOutcome.CONNECTED
                        val sw = Protocol.readU16(payload, 4)
                        val sh = Protocol.readU16(payload, 6)
                        val ew = Protocol.readU16(payload, 8)
                        val eh = Protocol.readU16(payload, 10)
                        val audioOn = payload[13].toInt() != 0
                        cb.onConnected("☁️ Túnel 4G/CGNAT", sw, sh, ew, eh, audioOn, discoveredLanIp)
                        startPingLoop()
                        openLatch.countDown()
                    }
                    return
                }

                dispatchIncoming(mt, flags, payload)
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                openLatch.countDown()
                closeLatch.countDown()
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                openLatch.countDown()
                closeLatch.countDown()
            }
        }

        val req = Request.Builder().url(tunnelUrl).build()
        val socket = wsHttp.newWebSocket(req, listener)
        openLatch.await(10, TimeUnit.SECONDS)

        if (outcome != ConnectOutcome.CONNECTED) {
            socket.cancel()
            return outcome
        }

        // Wait until closed
        while (!stopped.get() && closeLatch.count > 0) {
            closeLatch.await(500, TimeUnit.MILLISECONDS)
        }
        cb.onDisconnected()
        return ConnectOutcome.CONNECTED
    }

    // ================= DISPATCH & TELEMETRY =================

    private fun dispatchIncoming(mt: Byte, flags: Byte, payload: ByteArray) {
        when (mt) {
            Protocol.MSG_VIDEO -> {
                val isKey = (flags.toInt() and Protocol.FLAG_KEYFRAME.toInt()) != 0
                cb.onVideoFrame(payload, isKey)
            }
            Protocol.MSG_AUDIO -> {
                cb.onAudioPacket(payload)
            }
            Protocol.MSG_PONG -> {
                if (payload.size >= 8) {
                    val sentNs = Protocol.readI64(payload, 0)
                    val rttMs = ((System.nanoTime() - sentNs) / 1_000_000L).coerceAtLeast(1L)
                    cb.onTelemetry(rttMs)
                }
            }
            Protocol.MSG_CTRL -> {
                if (payload.size >= 9 && payload[0] == Protocol.CTRL_SCREEN_INFO) {
                    val sw = Protocol.readU16(payload, 1)
                    val sh = Protocol.readU16(payload, 3)
                    val ew = Protocol.readU16(payload, 5)
                    val eh = Protocol.readU16(payload, 7)
                    cb.onScreenInfo(sw, sh, ew, eh)
                } else if (payload.size >= 5 && payload[0] == Protocol.CTRL_CURSOR_POS) {
                    val nx = Protocol.readU16(payload, 1)
                    val ny = Protocol.readU16(payload, 3)
                    cb.onCursorPosition(nx, ny)
                } else if (payload.size >= 2 && payload[0] == Protocol.CTRL_CLIPBOARD) {
                    val txt = try { String(payload, 1, payload.size - 1, Charsets.UTF_8) } catch (_: Exception) { "" }
                    if (txt.isNotEmpty()) cb.onClipboardReceived(txt)
                }
            }
        }
    }

    private fun startPingLoop() {
        Thread({
            var seq = 1L
            while (!stopped.get()) {
                val pay = ByteArray(8)
                Protocol.writeI64(pay, 0, System.nanoTime())
                sendRawMessage(Protocol.MSG_PING, seq++, pay)
                try { Thread.sleep(1000) } catch (_: InterruptedException) { break }
            }
        }, "ZeroDesk-Ping").apply {
            isDaemon = true
            start()
        }
    }

    private fun buildUdpPacket(
        token: Long,
        msgType: Byte,
        flags: Byte,
        frameId: Long,
        fragIdx: Int,
        fragCnt: Int,
        payload: ByteArray,
        key: ByteArray?
    ): ByteArray {
        val pkt = ByteArray(Protocol.UDP_HEADER_SIZE + payload.size)
        Protocol.writeU32(pkt, 0, token)
        pkt[4] = msgType
        pkt[5] = flags
        Protocol.writeU32(pkt, 6, frameId)
        Protocol.writeU16(pkt, 10, fragIdx)
        Protocol.writeU16(pkt, 12, fragCnt)
        Protocol.writeU16(pkt, 14, payload.size)
        if (payload.isNotEmpty()) {
            System.arraycopy(payload, 0, pkt, Protocol.UDP_HEADER_SIZE, payload.size)
            if ((flags.toInt() and Protocol.FLAG_ENCRYPTED.toInt()) != 0 && key != null) {
                val nonce64 = ((msgType.toLong() and 0xFF) shl 56) or ((frameId and 0xFFFFFFFFL) shl 16) or (fragIdx.toLong() and 0xFFFF)
                Crypto.chaCha20Xor(key, nonce64, pkt, Protocol.UDP_HEADER_SIZE, payload.size)
            }
        }
        return pkt
    }

    private object ThreadPool {
        private val queue = LinkedBlockingQueue<Runnable>(256)
        init {
            Thread({
                while (true) {
                    try { queue.take().run() } catch (_: Exception) {}
                }
            }, "ZeroDesk-SendWorker").apply {
                priority = Thread.MAX_PRIORITY
                isDaemon = true
                start()
            }
        }
        fun exec(highPriority: Boolean = false, r: Runnable) {
            if (!queue.offer(r)) {
                if (highPriority) {
                    queue.poll()
                    queue.offer(r)
                }
            }
        }
    }
}
