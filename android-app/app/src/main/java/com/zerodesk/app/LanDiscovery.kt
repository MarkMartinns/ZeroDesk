package com.zerodesk.app

import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.NetworkInterface
import java.nio.charset.StandardCharsets
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicBoolean

data class DiscoveredHost(
    val hostId: String,
    val name: String,
    val lanIp: String,
    val tcpPort: Int,
    val udpPort: Int,
    val screenW: Int,
    val screenH: Int,
    val lastSeenMs: Long,
    val platform: String = "WIN"
)

class LanDiscovery(
    private val onListUpdated: (List<DiscoveredHost>) -> Unit
) {
    private val running = AtomicBoolean(false)
    private val found = ConcurrentHashMap<String, DiscoveredHost>()
    private var thread: Thread? = null

    fun start() {
        if (!running.compareAndSet(false, true)) return
        thread = Thread({ loop() }, "ZeroDesk-LanDisc").apply {
            isDaemon = true
            start()
        }
    }

    fun stop() {
        running.set(false)
        thread?.interrupt()
        thread = null
    }

    private fun loop() {
        val payload = "ZD_DISCOVER".toByteArray(StandardCharsets.UTF_8)
        while (running.get()) {
            var sock: DatagramSocket? = null
            try {
                sock = DatagramSocket()
                sock.broadcast = true
                sock.soTimeout = 700

                // Send to global broadcast + all active Wi-Fi interface broadcast addresses
                val targets = mutableSetOf<InetAddress>()
                try { targets.add(InetAddress.getByName("255.255.255.255")) } catch (_: Exception) {}
                try {
                    val ifs = NetworkInterface.getNetworkInterfaces()
                    while (ifs.hasMoreElements()) {
                        val ni = ifs.nextElement()
                        if (!ni.isUp || ni.isLoopback) continue
                        for (ia in ni.interfaceAddresses) {
                            ia.broadcast?.let { targets.add(it) }
                        }
                    }
                } catch (_: Exception) {}

                for (addr in targets) {
                    try {
                        sock.send(DatagramPacket(payload, payload.size, addr, 59002))
                    } catch (_: Exception) {}
                }

                val buf = ByteArray(512)
                val endMs = System.currentTimeMillis() + 900
                while (running.get() && System.currentTimeMillis() < endMs) {
                    try {
                        val dp = DatagramPacket(buf, buf.size)
                        sock.receive(dp)
                        val txt = String(dp.data, 0, dp.length, StandardCharsets.UTF_8)
                        if (txt.startsWith("ZD_HOST|")) {
                            val parts = txt.split('|')
                            if (parts.size >= 7) {
                                val ip = dp.address.hostAddress ?: continue
                                val h = DiscoveredHost(
                                    hostId = parts[1],
                                    name = parts[2],
                                    lanIp = ip,
                                    tcpPort = parts[3].toIntOrNull() ?: 59000,
                                    udpPort = parts[4].toIntOrNull() ?: 59001,
                                    screenW = parts[5].toIntOrNull() ?: 1366,
                                    screenH = parts[6].toIntOrNull() ?: 768,
                                    lastSeenMs = System.currentTimeMillis(),
                                    platform = parts.getOrNull(7) ?: "WIN"
                                )
                                found[h.hostId] = h
                                emitSnapshot()
                            }
                        }
                    } catch (_: Exception) {
                        break
                    }
                }

                // Prune hosts unseen for > 8 seconds
                val cutoff = System.currentTimeMillis() - 8000
                var removed = false
                for (entry in found.entries) {
                    if (entry.value.lastSeenMs < cutoff) {
                        found.remove(entry.key)
                        removed = true
                    }
                }
                if (removed) emitSnapshot()
            } catch (_: Exception) {
            } finally {
                try { sock?.close() } catch (_: Exception) {}
            }

            try { Thread.sleep(1200) } catch (_: InterruptedException) { break }
        }
    }

    private fun emitSnapshot() {
        onListUpdated(found.values.sortedBy { it.name })
    }
}
