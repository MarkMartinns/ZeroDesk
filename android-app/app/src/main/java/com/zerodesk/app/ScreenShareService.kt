package com.zerodesk.app

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import org.json.JSONObject
import java.io.BufferedReader
import java.io.DataInputStream
import java.io.InputStreamReader
import java.io.OutputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.net.ServerSocket
import java.net.Socket
import java.nio.charset.StandardCharsets
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

/**
 * Android Reverse Host Service:
 * Captures this Android screen at 60 FPS using MediaProjection + hardware MediaCodec H.264,
 * and serves it over the exact same ZeroDesk protocol (LAN Discovery + Raw TCP + Internet STUN P2P UDP)
 * so Windows ZeroDesk Viewer OR another Android phone can view & control this Android!
 */
class ScreenShareService : Service() {

    companion object {
        const val ACTION_START = "com.zerodesk.app.SHARE_START"
        const val ACTION_STOP = "com.zerodesk.app.SHARE_STOP"
        const val EXTRA_RESULT_CODE = "result_code"
        const val EXTRA_RESULT_DATA = "result_data"

        private const val CHANNEL_ID = "zerodesk_share_channel"
        private const val NOTIF_ID = 7001

        @Volatile var isRunning = false
            private set
        @Volatile var statusText = "Desligado"
            private set
        @Volatile var onStatusListener: ((String) -> Unit)? = null
    }

    private lateinit var prefs: AppPrefs
    private val mainHandler = Handler(Looper.getMainLooper())
    private var clipboardManager: ClipboardManager? = null
    @Volatile private var lastSyncedClipboard = ""
    private val clipboardListener = ClipboardManager.OnPrimaryClipChangedListener {
        try {
            val cm = clipboardManager ?: return@OnPrimaryClipChangedListener
            val clip = cm.primaryClip ?: return@OnPrimaryClipChangedListener
            if (clip.itemCount <= 0) return@OnPrimaryClipChangedListener
            val txt = clip.getItemAt(0)?.coerceToText(this)?.toString() ?: return@OnPrimaryClipChangedListener
            if (txt.isNotEmpty() && txt != lastSyncedClipboard) {
                lastSyncedClipboard = txt
                sendClipboardToViewer(txt)
            }
        } catch (_: Exception) {}
    }
    private val stopped = AtomicBoolean(false)

    private var projection: MediaProjection? = null
    private var virtualDisplay: VirtualDisplay? = null
    private var encoder: MediaCodec? = null
    private var cachedSpsPps: ByteArray? = null
    private var encW = 540
    private var encH = 960

    private var serverSocket: ServerSocket? = null
    private var udpSocket: DatagramSocket? = null
    private var discSocket: DatagramSocket? = null
    private val udpSendLock = Any()

    // Active viewer session
    private val sessionLock = Any()
    @Volatile private var activeTcp: Socket? = null
    @Volatile private var activeTcpOut: OutputStream? = null
    private val tcpWriteLock = Any()

    @Volatile private var activeUdpPeer: InetSocketAddress? = null
    @Volatile private var activeUdpToken: Long = 0L
    @Volatile private var activeStreamKey: ByteArray? = null

    private val frameSeq = AtomicLong(1)
    @Volatile private var publicIp = ""
    @Volatile private var publicPort = 0

    private val http = OkHttpClient.Builder()
        .connectTimeout(8, TimeUnit.SECONDS)
        .readTimeout(65, TimeUnit.SECONDS)
        .build()

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        prefs = AppPrefs(this)
        try {
            val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
            clipboardManager = cm
            cm.addPrimaryClipChangedListener(clipboardListener)
        } catch (_: Exception) {}
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP) {
            stopAll()
            stopSelf()
            return START_NOT_STICKY
        }

        val resultCode = intent?.getIntExtra(EXTRA_RESULT_CODE, 0) ?: 0
        @Suppress("DEPRECATION")
        val data = intent?.getParcelableExtra<Intent>(EXTRA_RESULT_DATA)
        if (resultCode == 0 || data == null) {
            stopSelf()
            return START_NOT_STICKY
        }

        startForegroundNotification()
        stopped.set(false)
        isRunning = true

        val mgr = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
        val proj = try {
            mgr.getMediaProjection(resultCode, data)
        } catch (_: Exception) { null }
        if (proj == null) {
            emitStatus("Erro: não foi possível obter permissão de tela.")
            stopAll()
            stopSelf()
            return START_NOT_STICKY
        }
        projection = proj
        proj.registerCallback(object : MediaProjection.Callback() {
            override fun onStop() {
                stopAll()
                stopSelf()
            }
        }, Handler(Looper.getMainLooper()))

        if (!startMediaEncoder(proj)) {
            stopAll()
            stopSelf()
            return START_NOT_STICKY
        }
        startNetworkHost()
        emitStatus("● Ativo • Aguardando conexão (Wi-Fi / P2P)")
        return START_NOT_STICKY
    }

    private fun startForegroundNotification() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val ch = NotificationChannel(CHANNEL_ID, "ZeroDesk Compartilhamento", NotificationManager.IMPORTANCE_LOW)
            val nm = getSystemService(NotificationManager::class.java)
            nm.createNotificationChannel(ch)
        }
        val stopIntent = Intent(this, ScreenShareService::class.java).apply { action = ACTION_STOP }
        val stopPi = PendingIntent.getService(
            this, 0, stopIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val openPi = PendingIntent.getActivity(
            this, 1, Intent(this, ShareScreenActivity::class.java),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val builder = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            Notification.Builder(this, CHANNEL_ID)
        } else {
            @Suppress("DEPRECATION")
            Notification.Builder(this)
        }
        val notif = builder
            .setContentTitle("ZeroDesk — Compartilhando Tela")
            .setContentText("ID: ${prefs.androidHostId} • Toque para gerenciar")
            .setSmallIcon(R.drawable.ic_launcher_zd)
            .setContentIntent(openPi)
            .addAction(Notification.Action.Builder(null as android.graphics.drawable.Icon?, "Parar", stopPi).build())
            .setOngoing(true)
            .build()

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            startForeground(NOTIF_ID, notif, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)
        } else {
            startForeground(NOTIF_ID, notif)
        }
    }

    private fun startMediaEncoder(proj: MediaProjection): Boolean {
        val dm = resources.displayMetrics
        val rawW = dm.widthPixels.coerceAtLeast(360)
        val rawH = dm.heightPixels.coerceAtLeast(360)
        val maxDim = 1280
        val scale = minOf(1.0f, maxDim.toFloat() / maxOf(rawW, rawH).toFloat())
        encW = ((rawW * scale).toInt() and 15.inv()).coerceAtLeast(320)
        encH = ((rawH * scale).toInt() and 15.inv()).coerceAtLeast(320)

        var mc: MediaCodec? = null
        try {
            val fmt = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, encW, encH).apply {
                setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
                setInteger(MediaFormat.KEY_BIT_RATE, 3_500_000)
                setInteger(MediaFormat.KEY_FRAME_RATE, 60)
                setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 2)
                setInteger(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, 100_000)
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                    setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
                }
            }
            mc = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
            mc.configure(fmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
        } catch (_: Exception) {
            // Safe fallback for Android TV / projector chipsets that reject 60fps or KEY_LOW_LATENCY
            try { mc?.release() } catch (_: Exception) {}
            try {
                val safeW = (encW.coerceAtMost(960) and 15.inv()).coerceAtLeast(320)
                val safeH = ((safeW.toFloat() * encH / encW).toInt() and 15.inv()).coerceAtLeast(320)
                encW = safeW
                encH = safeH
                val fallbackFmt = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, encW, encH).apply {
                    setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
                    setInteger(MediaFormat.KEY_BIT_RATE, 2_000_000)
                    setInteger(MediaFormat.KEY_FRAME_RATE, 30)
                    setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 2)
                }
                mc = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
                mc.configure(fallbackFmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            } catch (e: Exception) {
                try { mc?.release() } catch (_: Exception) {}
                emitStatus("Erro no encoder de vídeo: ${e.message}")
                return false
            }
        }

        val activeMc = mc ?: return false
        return try {
            val inputSurface = activeMc.createInputSurface()
            activeMc.start()
            encoder = activeMc

            virtualDisplay = proj.createVirtualDisplay(
                "ZeroDeskVirtualDisplay",
                encW, encH, dm.densityDpi,
                DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR,
                inputSurface, null, null
            )

            Thread({ encoderDrainLoop(activeMc) }, "ZeroDesk-AndEnc").apply {
                priority = Thread.MAX_PRIORITY
                isDaemon = true
                start()
            }
            true
        } catch (e: Exception) {
            try { activeMc.release() } catch (_: Exception) {}
            emitStatus("Erro ao iniciar captura de tela: ${e.message}")
            false
        }
    }

    private fun requestEncoderKeyframe() {
        try {
            val b = Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0) }
            encoder?.setParameters(b)
        } catch (_: Exception) {}
    }

    private fun encoderDrainLoop(mc: MediaCodec) {
        val info = MediaCodec.BufferInfo()
        while (!stopped.get()) {
            try {
                val idx = mc.dequeueOutputBuffer(info, 20_000)
                if (idx >= 0) {
                    val buf = mc.getOutputBuffer(idx)
                    if (buf != null && info.size > 0) {
                        buf.position(info.offset)
                        buf.limit(info.offset + info.size)
                        val bytes = ByteArray(info.size)
                        buf.get(bytes)

                        val isConfig = (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0
                        val isKey = (info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0

                        if (isConfig) {
                            cachedSpsPps = bytes
                        } else {
                            var outFrame = bytes
                            val cfg = cachedSpsPps
                            if (isKey && cfg != null && !startsWithSps(bytes)) {
                                outFrame = ByteArray(cfg.size + bytes.size)
                                System.arraycopy(cfg, 0, outFrame, 0, cfg.size)
                                System.arraycopy(bytes, 0, outFrame, cfg.size, bytes.size)
                            }
                            broadcastVideoFrame(outFrame, isKey)
                        }
                    }
                    mc.releaseOutputBuffer(idx, false)
                }
            } catch (_: Exception) {
                if (stopped.get()) break
                try { Thread.sleep(10) } catch (_: Exception) {}
            }
        }
    }

    private fun startsWithSps(data: ByteArray): Boolean {
        if (data.size < 5) return false
        return data[0].toInt() == 0 && data[1].toInt() == 0 &&
            ((data[2].toInt() == 1 && (data[3].toInt() and 0x1F) == 7) ||
                (data[2].toInt() == 0 && data[3].toInt() == 1 && (data[4].toInt() and 0x1F) == 7))
    }

    private fun broadcastVideoFrame(data: ByteArray, isKey: Boolean) {
        val fid = frameSeq.incrementAndGet()
        val fl = if (isKey) Protocol.FLAG_KEYFRAME else 0.toByte()

        val out = activeTcpOut
        if (out != null) {
            val frame = Protocol.buildStreamFrame(Protocol.MSG_VIDEO, fl, fid, data)
            try {
                synchronized(tcpWriteLock) {
                    out.write(frame)
                    out.flush()
                }
            } catch (_: Exception) {
                clearActiveClient()
            }
            return
        }

        val us = udpSocket
        val peer = activeUdpPeer
        val tok = activeUdpToken
        if (us != null && peer != null && tok != 0L) {
            val maxChunk = 1180
            val frags = (data.size + maxChunk - 1) / maxChunk
            if (frags <= 0 || frags > 600) return
            val sfl = (fl.toInt() or Protocol.FLAG_ENCRYPTED.toInt()).toByte()
            for (i in 0 until frags) {
                val off = i * maxChunk
                val len = minOf(maxChunk, data.size - off)
                sendUdpPacket(us, peer, tok, Protocol.MSG_VIDEO, sfl, fid, i, frags, data, off, len, activeStreamKey)
            }
        }
    }

    private fun startNetworkHost() {
        // 1. Raw TCP server (port 59000)
        Thread({
            try {
                val ss = ServerSocket()
                ss.reuseAddress = true
                ss.bind(InetSocketAddress(59000))
                serverSocket = ss
                while (!stopped.get()) {
                    val client = ss.accept()
                    client.tcpNoDelay = true
                    Thread({ handleTcpClient(client) }, "ZeroDesk-AndTcpClient").apply { isDaemon = true; start() }
                }
            } catch (_: Exception) {}
        }, "ZeroDesk-AndTcpAccept").apply { isDaemon = true; start() }

        // 2. LAN UDP Discovery Responder (port 59002)
        Thread({
            try {
                val ds = DatagramSocket(null)
                ds.reuseAddress = true
                ds.bind(InetSocketAddress(59002))
                discSocket = ds
                val buf = ByteArray(256)
                while (!stopped.get()) {
                    val dp = DatagramPacket(buf, buf.size)
                    ds.receive(dp)
                    val msg = String(dp.data, 0, dp.length, StandardCharsets.UTF_8)
                    if (msg.startsWith("ZD_DISCOVER")) {
                        val name = Build.MODEL.replace("|", "").ifBlank { "Android" }
                        val reply = "ZD_HOST|${prefs.androidHostId}|$name|59000|59001|$encW|$encH|AND"
                        val rb = reply.toByteArray(StandardCharsets.UTF_8)
                        ds.send(DatagramPacket(rb, rb.size, dp.address, dp.port))
                    }
                }
            } catch (_: Exception) {}
        }, "ZeroDesk-AndDisc").apply { isDaemon = true; start() }

        // 3. UDP P2P Media + STUN + Encrypted Signaling (port 59001)
        Thread({
            try {
                val us = DatagramSocket(null)
                us.reuseAddress = true
                us.bind(InetSocketAddress(59001))
                udpSocket = us
                startStunAndSignaling(us)
                udpReceiveLoop(us)
            } catch (_: Exception) {}
        }, "ZeroDesk-AndUdp").apply { isDaemon = true; start() }
    }

    private fun handleTcpClient(sock: Socket) {
        try {
            sock.soTimeout = 8000
            val inp = DataInputStream(sock.getInputStream())
            val out = sock.getOutputStream()

            val magic = ByteArray(4)
            inp.readFully(magic)
            if (!magic.contentEquals(Protocol.MAGIC_TCP)) { sock.close(); return }

            val sNonce = Crypto.randomBytes(16)
            val chal = ByteArray(22)
            System.arraycopy(sNonce, 0, chal, 0, 16)
            Protocol.writeU16(chal, 16, encW)
            Protocol.writeU16(chal, 18, encH)
            chal[20] = 60
            chal[21] = 0
            out.write(Protocol.buildStreamFrame(Protocol.MSG_AUTH_CHALLENGE, 0, 0, chal))
            out.flush()

            val rh = ByteArray(10)
            inp.readFully(rh)
            if (rh[0] != Protocol.MSG_AUTH_RESPONSE) { sock.close(); return }
            val rLen = Protocol.readU32(rh, 6).toInt()
            val rp = ByteArray(rLen)
            inp.readFully(rp)
            if (rLen < 48) { sock.close(); return }

            val cNonce = rp.copyOfRange(0, 16)
            val cHmac = rp.copyOfRange(16, 48)
            val expected = Crypto.computeAuthHmac(prefs.androidHostPin, sNonce, cNonce)
            if (!Crypto.constantTimeEquals(cHmac, expected)) {
                out.write(Protocol.buildStreamFrame(Protocol.MSG_AUTH_FAIL, 0, 0, ByteArray(0)))
                out.flush()
                sock.close()
                return
            }

            val tok = Protocol.readU32(Crypto.randomBytes(4), 0).let { if (it == 0L) 1L else it }
            val ok = ByteArray(14)
            Protocol.writeU32(ok, 0, tok)
            Protocol.writeU16(ok, 4, encW)
            Protocol.writeU16(ok, 6, encH)
            Protocol.writeU16(ok, 8, encW)
            Protocol.writeU16(ok, 10, encH)
            ok[12] = 60
            ok[13] = 0
            out.write(Protocol.buildStreamFrame(Protocol.MSG_AUTH_OK, 0, 0, ok))
            out.flush()

            synchronized(sessionLock) {
                clearActiveClient()
                activeTcp = sock
                activeTcpOut = out
            }
            emitStatus("● Conectado via Wi-Fi (${sock.inetAddress.hostAddress})")
            ZeroDeskAccessibilityService.instance?.showCursorAtCenter()
            sendCursorPosition(out, null, 0L)
            requestEncoderKeyframe()

            sock.soTimeout = 15000
            val hdr = ByteArray(10)
            while (!stopped.get() && activeTcp === sock) {
                inp.readFully(hdr)
                val mt = hdr[0]
                val fid = Protocol.readU32(hdr, 2)
                val len = Protocol.readU32(hdr, 6).toInt()
                if (len < 0 || len > 1024 * 1024) break
                val pay = if (len > 0) ByteArray(len).also { inp.readFully(it) } else ByteArray(0)
                handleViewerMessage(mt, fid, pay, out, null, 0L)
            }
        } catch (_: Exception) {
        } finally {
            if (activeTcp === sock) clearActiveClient()
            try { sock.close() } catch (_: Exception) {}
        }
    }

    private fun startStunAndSignaling(us: DatagramSocket) {
        // Periodic STUN keepalive
        Thread({
            while (!stopped.get()) {
                val mapped = queryStunOnShared(us)
                if (mapped != null) {
                    publicIp = mapped.address.hostAddress ?: ""
                    publicPort = mapped.port
                }
                for (i in 0 until 22) {
                    if (stopped.get()) break
                    try { Thread.sleep(1000) } catch (_: Exception) {}
                }
            }
        }, "ZeroDesk-AndStun").apply { isDaemon = true; start() }

        // Encrypted ntfy.sh signaling listener
        Thread({
            val topic = Crypto.computeRendezvousTopic(prefs.androidHostId)
            while (!stopped.get()) {
                try {
                    val req = Request.Builder().url("https://ntfy.sh/$topic-c2h/json?since=5s").get().build()
                    http.newCall(req).execute().use { resp ->
                        val body = resp.body ?: return@use
                        val reader = BufferedReader(InputStreamReader(body.byteStream(), Charsets.UTF_8))
                        while (!stopped.get()) {
                            val line = reader.readLine() ?: break
                            if (line.length < 10) continue
                            val msg = try { JSONObject(line).optString("message", "") } catch (_: Exception) { "" }
                            if (msg.isEmpty()) continue
                            val plain = Crypto.decryptSignaling(msg, prefs.androidHostId, prefs.androidHostPin) ?: continue
                            val parts = plain.split('|')
                            if (parts.size >= 4 && parts[0] == "CONNECT") {
                                val reqId = parts[1]
                                val cIp = parts[2]
                                val cPort = parts[3].toIntOrNull() ?: 0
                                val lanCsv = getLocalIpv4s().joinToString(",")
                                val name = Build.MODEL.replace("|", "").ifBlank { "Android" }
                                val offer = "OFFER|$reqId|$name|$lanCsv|59000|$publicIp|$publicPort||0"
                                val encOffer = Crypto.encryptSignaling(offer, prefs.androidHostId, prefs.androidHostPin)
                                val post = Request.Builder()
                                    .url("https://ntfy.sh/$topic-h2c")
                                    .post(encOffer.toRequestBody("text/plain".toMediaType()))
                                    .build()
                                try { http.newCall(post).execute().close() } catch (_: Exception) {}

                                if (cIp.isNotBlank() && cPort > 0) {
                                    startUdpPunch(us, cIp, cPort)
                                }
                            }
                        }
                    }
                } catch (_: Exception) {
                    for (i in 0 until 3) if (!stopped.get()) try { Thread.sleep(1000) } catch (_: Exception) {}
                }
            }
        }, "ZeroDesk-AndSig").apply { isDaemon = true; start() }
    }

    private fun startUdpPunch(us: DatagramSocket, cIp: String, cPort: Int) {
        Thread({
            try {
                val peer = InetSocketAddress(InetAddress.getByName(cIp), cPort)
                for (i in 0 until 30) {
                    if (stopped.get()) break
                    sendUdpPacket(us, peer, 0L, Protocol.MSG_UDP_PUNCH, 0, 0, 0, 1, Protocol.MAGIC_TCP, 0, 4, null)
                    Thread.sleep(100)
                }
            } catch (_: Exception) {}
        }, "ZeroDesk-AndPunch").apply { isDaemon = true; start() }
    }

    private fun queryStunOnShared(us: DatagramSocket): InetSocketAddress? {
        return try {
            val addr = InetAddress.getByName("stun.l.google.com")
            val req = ByteArray(20)
            req[0] = 0x00; req[1] = 0x01
            req[4] = 0x21; req[5] = 0x12; req[6] = 0xA4.toByte(); req[7] = 0x42
            System.arraycopy(Crypto.randomBytes(12), 0, req, 8, 12)
            synchronized(udpSendLock) { us.send(DatagramPacket(req, req.size, addr, 19302)) }
            null // response is parsed directly in udpReceiveLoop!
        } catch (_: Exception) { null }
    }

    private fun udpReceiveLoop(us: DatagramSocket) {
        val challenges = mutableMapOf<String, ByteArray>()
        val buf = ByteArray(2048)
        while (!stopped.get()) {
            try {
                val dp = DatagramPacket(buf, buf.size)
                us.receive(dp)
                val len = dp.length
                if (len < 4) continue

                // STUN Binding Response
                if (len >= 20 && buf[0].toInt() == 1 && buf[1].toInt() == 1 && buf[4].toInt() == 0x21 && buf[5].toInt() == 0x12) {
                    parseStunAddr(buf, len)?.let {
                        publicIp = it.address.hostAddress ?: ""
                        publicPort = it.port
                    }
                    continue
                }

                if (len < Protocol.UDP_HEADER_SIZE) continue
                val peer = InetSocketAddress(dp.address, dp.port)
                val epKey = peer.toString()
                val token = Protocol.readU32(buf, 0)
                val mt = buf[4]
                val fl = buf[5]
                val fid = Protocol.readU32(buf, 6)
                val plen = Protocol.readU16(buf, 14)
                if (Protocol.UDP_HEADER_SIZE + plen > len) continue

                if (mt == Protocol.MSG_UDP_PUNCH) {
                    val nonce = challenges.getOrPut(epKey) { Crypto.randomBytes(16) }
                    val chal = ByteArray(22)
                    System.arraycopy(nonce, 0, chal, 0, 16)
                    Protocol.writeU16(chal, 16, encW)
                    Protocol.writeU16(chal, 18, encH)
                    chal[20] = 60; chal[21] = 0
                    sendUdpPacket(us, peer, 0L, Protocol.MSG_AUTH_CHALLENGE, 0, 0, 0, 1, chal, 0, chal.size, null)
                    continue
                }

                if (mt == Protocol.MSG_AUTH_RESPONSE && plen >= 48) {
                    val sNonce = challenges[epKey] ?: continue
                    val cNonce = buf.copyOfRange(Protocol.UDP_HEADER_SIZE, Protocol.UDP_HEADER_SIZE + 16)
                    val cHmac = buf.copyOfRange(Protocol.UDP_HEADER_SIZE + 16, Protocol.UDP_HEADER_SIZE + 48)
                    val expected = Crypto.computeAuthHmac(prefs.androidHostPin, sNonce, cNonce)
                    if (!Crypto.constantTimeEquals(cHmac, expected)) {
                        sendUdpPacket(us, peer, 0L, Protocol.MSG_AUTH_FAIL, 0, 0, 0, 1, ByteArray(0), 0, 0, null)
                        continue
                    }
                    val newTok = Protocol.readU32(Crypto.randomBytes(4), 0).let { if (it == 0L) 1L else it }
                    val sKey = Crypto.deriveStreamKey(prefs.androidHostPin, sNonce, cNonce)
                    synchronized(sessionLock) {
                        clearActiveClient()
                        activeUdpPeer = peer
                        activeUdpToken = newTok
                        activeStreamKey = sKey
                    }
                    val ok = ByteArray(14)
                    Protocol.writeU32(ok, 0, newTok)
                    Protocol.writeU16(ok, 4, encW)
                    Protocol.writeU16(ok, 6, encH)
                    Protocol.writeU16(ok, 8, encW)
                    Protocol.writeU16(ok, 10, encH)
                    ok[12] = 60; ok[13] = 0
                    sendUdpPacket(us, peer, newTok, Protocol.MSG_AUTH_OK, 0, 0, 0, 1, ok, 0, ok.size, null)
                    sendUdpPacket(us, peer, newTok, Protocol.MSG_AUTH_OK, 0, 0, 0, 1, ok, 0, ok.size, null)
                    emitStatus("● Conectado via P2P UDP (${peer.address.hostAddress})")
                    ZeroDeskAccessibilityService.instance?.showCursorAtCenter()
                    sendCursorPosition(null, peer, newTok)
                    requestEncoderKeyframe()
                    continue
                }

                if (token == 0L || token != activeUdpToken) continue
                activeUdpPeer = peer
                val pay = buf.copyOfRange(Protocol.UDP_HEADER_SIZE, Protocol.UDP_HEADER_SIZE + plen)
                if ((fl.toInt() and Protocol.FLAG_ENCRYPTED.toInt()) != 0) {
                    activeStreamKey?.let { sk ->
                        val n64 = ((mt.toLong() and 0xFF) shl 56) or ((fid and 0xFFFFFFFFL) shl 16)
                        Crypto.chaCha20Xor(sk, n64, pay, 0, pay.size)
                    }
                }
                if ((mt == Protocol.MSG_INPUT || mt == Protocol.MSG_CTRL) && fid != 0L) {
                    val ack = ByteArray(4)
                    Protocol.writeU32(ack, 0, fid)
                    sendUdpPacket(us, peer, token, Protocol.MSG_UDP_ACK, 0, fid, 0, 1, ack, 0, 4, null)
                }
                handleViewerMessage(mt, fid, pay, null, peer, token)
            } catch (_: Exception) {
                if (stopped.get()) break
            }
        }
    }

    private fun handleViewerMessage(mt: Byte, fid: Long, pay: ByteArray, tcpOut: OutputStream?, udpPeer: InetSocketAddress?, udpTok: Long) {
        when (mt) {
            Protocol.MSG_INPUT -> {
                ZeroDeskAccessibilityService.instance?.handleInputPacket(pay)
                if (pay.isNotEmpty() && (pay[0] == Protocol.INPUT_MOUSE_MOVE_REL || pay[0] == Protocol.INPUT_MOUSE_MOVE_ABS)) {
                    sendCursorPosition(tcpOut, udpPeer, udpTok)
                }
            }
            Protocol.MSG_REQ_IDR -> {
                requestEncoderKeyframe()
            }
            Protocol.MSG_CTRL -> {
                if (pay.size >= 2 && pay[0] == Protocol.CTRL_CLIPBOARD) {
                    val txt = try { String(pay, 1, pay.size - 1, Charsets.UTF_8) } catch (_: Exception) { "" }
                    if (txt.isNotEmpty() && txt != lastSyncedClipboard) {
                        lastSyncedClipboard = txt
                        mainHandler.post {
                            try {
                                clipboardManager?.setPrimaryClip(ClipData.newPlainText("ZeroDesk", txt))
                            } catch (_: Exception) {}
                        }
                    }
                }
            }
            Protocol.MSG_PING -> {
                if (tcpOut != null) {
                    try {
                        synchronized(tcpWriteLock) {
                            tcpOut.write(Protocol.buildStreamFrame(Protocol.MSG_PONG, 0, fid, pay))
                            tcpOut.flush()
                        }
                    } catch (_: Exception) {}
                } else if (udpPeer != null) {
                    udpSocket?.let { sendUdpPacket(it, udpPeer, udpTok, Protocol.MSG_PONG, 0, fid, 0, 1, pay, 0, pay.size, null) }
                }
            }
        }
    }

    private fun sendClipboardToViewer(text: String) {
        val out = activeTcpOut
        if (out != null) {
            val pay = Protocol.clipboardPayload(text, 65536) ?: return
            Thread {
                try {
                    synchronized(tcpWriteLock) {
                        out.write(Protocol.buildStreamFrame(Protocol.MSG_CTRL, 0, 0, pay))
                        out.flush()
                    }
                } catch (_: Exception) {}
            }.apply { isDaemon = true; start() }
            return
        }
        val peer = activeUdpPeer
        val tok = activeUdpToken
        if (peer != null && tok != 0L) {
            val pay = Protocol.clipboardPayload(text, 1080) ?: return
            Thread {
                udpSocket?.let {
                    sendUdpPacket(it, peer, tok, Protocol.MSG_CTRL, Protocol.FLAG_ENCRYPTED, 0, 0, 1, pay, 0, pay.size, activeStreamKey)
                }
            }.apply { isDaemon = true; start() }
        }
    }

    private fun sendCursorPosition(tcpOut: OutputStream?, udpPeer: InetSocketAddress?, udpTok: Long) {
        val pos = ZeroDeskAccessibilityService.instance?.getNormalizedCursor() ?: return
        val cp = ByteArray(5)
        cp[0] = Protocol.CTRL_CURSOR_POS
        Protocol.writeU16(cp, 1, pos.first)
        Protocol.writeU16(cp, 3, pos.second)
        if (tcpOut != null) {
            try {
                synchronized(tcpWriteLock) {
                    tcpOut.write(Protocol.buildStreamFrame(Protocol.MSG_CTRL, 0, 0, cp))
                    tcpOut.flush()
                }
            } catch (_: Exception) {}
        } else if (udpPeer != null) {
            udpSocket?.let {
                sendUdpPacket(it, udpPeer, udpTok, Protocol.MSG_CTRL, Protocol.FLAG_ENCRYPTED, 0, 0, 1, cp, 0, cp.size, activeStreamKey)
            }
        }
    }

    private fun sendUdpPacket(
        us: DatagramSocket, peer: InetSocketAddress, tok: Long, mt: Byte, fl: Byte,
        fid: Long, fidx: Int, fcnt: Int, pay: ByteArray, off: Int, len: Int, key: ByteArray?
    ) {
        try {
            val pkt = ByteArray(Protocol.UDP_HEADER_SIZE + len)
            Protocol.writeU32(pkt, 0, tok)
            pkt[4] = mt; pkt[5] = fl
            Protocol.writeU32(pkt, 6, fid)
            Protocol.writeU16(pkt, 10, fidx)
            Protocol.writeU16(pkt, 12, fcnt)
            Protocol.writeU16(pkt, 14, len)
            if (len > 0) {
                System.arraycopy(pay, off, pkt, Protocol.UDP_HEADER_SIZE, len)
                if ((fl.toInt() and Protocol.FLAG_ENCRYPTED.toInt()) != 0 && key != null) {
                    val n64 = ((mt.toLong() and 0xFF) shl 56) or ((fid and 0xFFFFFFFFL) shl 16) or (fidx.toLong() and 0xFFFF)
                    Crypto.chaCha20Xor(key, n64, pkt, Protocol.UDP_HEADER_SIZE, len)
                }
            }
            synchronized(udpSendLock) { us.send(DatagramPacket(pkt, pkt.size, peer)) }
        } catch (_: Exception) {}
    }

    private fun parseStunAddr(data: ByteArray, len: Int): InetSocketAddress? {
        val end = minOf(len, 20 + (((data[2].toInt() and 0xFF) shl 8) or (data[3].toInt() and 0xFF)))
        var pos = 20
        while (pos + 4 <= end) {
            val at = ((data[pos].toInt() and 0xFF) shl 8) or (data[pos + 1].toInt() and 0xFF)
            val al = ((data[pos + 2].toInt() and 0xFF) shl 8) or (data[pos + 3].toInt() and 0xFF)
            pos += 4
            if (pos + al > end) break
            if (at == 0x0020 && al >= 8 && data[pos + 1].toInt() == 1) {
                val p = (((data[pos + 2].toInt() and 0xFF) shl 8) or (data[pos + 3].toInt() and 0xFF)) xor 0x2112
                val ip = byteArrayOf(
                    (data[pos + 4].toInt() xor 0x21).toByte(),
                    (data[pos + 5].toInt() xor 0x12).toByte(),
                    (data[pos + 6].toInt() xor 0xA4).toByte(),
                    (data[pos + 7].toInt() xor 0x42).toByte()
                )
                return InetSocketAddress(InetAddress.getByAddress(ip), p)
            }
            pos += (al + 3) and 3.inv()
        }
        return null
    }

    private fun getLocalIpv4s(): List<String> {
        val list = mutableListOf<String>()
        try {
            val ifs = NetworkInterface.getNetworkInterfaces()
            while (ifs.hasMoreElements()) {
                val ni = ifs.nextElement()
                if (!ni.isUp || ni.isLoopback) continue
                val addrs = ni.inetAddresses
                while (addrs.hasMoreElements()) {
                    val a = addrs.nextElement()
                    if (a is Inet4Address && !a.isLoopbackAddress) {
                        a.hostAddress?.let { list.add(it) }
                    }
                }
            }
        } catch (_: Exception) {}
        return list
    }

    private fun clearActiveClient() {
        try { activeTcp?.close() } catch (_: Exception) {}
        activeTcp = null
        activeTcpOut = null
        activeUdpPeer = null
        activeUdpToken = 0L
        activeStreamKey = null
        ZeroDeskAccessibilityService.instance?.hideCursor()
        if (!stopped.get()) emitStatus("Ativo • Aguardando conexão (Wi-Fi / P2P)")
    }

    private fun emitStatus(s: String) {
        statusText = s
        onStatusListener?.invoke(s)
    }

    private fun stopAll() {
        stopped.set(true)
        isRunning = false
        clearActiveClient()
        try { serverSocket?.close() } catch (_: Exception) {}
        try { udpSocket?.close() } catch (_: Exception) {}
        try { discSocket?.close() } catch (_: Exception) {}
        try { virtualDisplay?.release() } catch (_: Exception) {}
        try { encoder?.stop(); encoder?.release() } catch (_: Exception) {}
        try { projection?.stop() } catch (_: Exception) {}
        serverSocket = null; udpSocket = null; discSocket = null
        virtualDisplay = null; encoder = null; projection = null
        emitStatus("Desligado")
    }

    override fun onDestroy() {
        try { clipboardManager?.removePrimaryClipChangedListener(clipboardListener) } catch (_: Exception) {}
        stopAll()
        super.onDestroy()
    }
}
