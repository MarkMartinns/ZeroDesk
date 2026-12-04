package com.zerodesk.app

import android.content.Context
import org.json.JSONArray
import org.json.JSONObject

data class SavedHost(
    val hostId: String,
    val name: String,
    val pin: String,
    val lastLanIp: String = "",
    val tcpPort: Int = 59000,
    val udpPort: Int = 59001
)

class HostStore(context: Context) {
    private val prefs = context.getSharedPreferences("zerodesk_hosts_v1", Context.MODE_PRIVATE)

    fun loadAll(): MutableList<SavedHost> {
        val raw = prefs.getString("hosts_json", "[]") ?: "[]"
        val list = mutableListOf<SavedHost>()
        try {
            val arr = JSONArray(raw)
            for (i in 0 until arr.length()) {
                val o = arr.getJSONObject(i)
                list.add(
                    SavedHost(
                        hostId = o.optString("hostId", ""),
                        name = o.optString("name", "Notebook"),
                        pin = o.optString("pin", ""),
                        lastLanIp = o.optString("lastLanIp", ""),
                        tcpPort = o.optInt("tcpPort", 59000),
                        udpPort = o.optInt("udpPort", 59001)
                    )
                )
            }
        } catch (_: Exception) {}
        return list
    }

    fun saveOrUpdate(host: SavedHost) {
        val all = loadAll()
        val normId = Crypto.normalizeHostId(host.hostId)
        val idx = all.indexOfFirst {
            (normId.isNotEmpty() && Crypto.normalizeHostId(it.hostId) == normId) ||
                (normId.isEmpty() && it.lastLanIp.isNotEmpty() && it.lastLanIp == host.lastLanIp)
        }
        val cleaned = host.copy(hostId = normId)
        if (idx >= 0) all[idx] = cleaned else all.add(0, cleaned)
        persist(all)
    }

    fun remove(host: SavedHost) {
        val all = loadAll()
        val normId = Crypto.normalizeHostId(host.hostId)
        all.removeAll {
            (normId.isNotEmpty() && Crypto.normalizeHostId(it.hostId) == normId) ||
                (normId.isEmpty() && it.lastLanIp == host.lastLanIp)
        }
        persist(all)
    }

    private fun persist(list: List<SavedHost>) {
        val arr = JSONArray()
        for (h in list) {
            val o = JSONObject()
            o.put("hostId", h.hostId)
            o.put("name", h.name)
            o.put("pin", h.pin)
            o.put("lastLanIp", h.lastLanIp)
            o.put("tcpPort", h.tcpPort)
            o.put("udpPort", h.udpPort)
            arr.put(o)
        }
        prefs.edit().putString("hosts_json", arr.toString()).apply()
    }
}
