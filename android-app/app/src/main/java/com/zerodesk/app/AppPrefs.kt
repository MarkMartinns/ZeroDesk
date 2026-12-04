package com.zerodesk.app

import android.content.Context

class AppPrefs(context: Context) {
    private val prefs = context.getSharedPreferences("zerodesk_settings_v1", Context.MODE_PRIVATE)

    var trackpadSensitivity: Float
        get() = prefs.getFloat("trackpad_sens", 0.60f).coerceIn(0.20f, 2.00f)
        set(value) = prefs.edit().putFloat("trackpad_sens", value.coerceIn(0.20f, 2.00f)).apply()

    var scrollSensitivity: Float
        get() = prefs.getFloat("scroll_sens", 0.85f).coerceIn(0.30f, 2.00f)
        set(value) = prefs.edit().putFloat("scroll_sens", value.coerceIn(0.30f, 2.00f)).apply()

    var zoomFollowsCursor: Boolean
        get() = prefs.getBoolean("zoom_follows_cursor", true)
        set(value) = prefs.edit().putBoolean("zoom_follows_cursor", value).apply()

    var defaultQuality: Int
        get() = prefs.getInt("default_quality", 0).coerceIn(0, 2)
        set(value) = prefs.edit().putInt("default_quality", value.coerceIn(0, 2)).apply()

    var autoStartBackground: Boolean
        get() = prefs.getBoolean("auto_start_bg", true)
        set(value) = prefs.edit().putBoolean("auto_start_bg", value).apply()

    // Persistent ID & PIN when sharing THIS Android device's screen (Reverse Control Host Mode)
    var androidHostId: String
        get() {
            var id = prefs.getString("android_host_id", "") ?: ""
            if (id.isBlank()) {
                val b = Crypto.randomBytes(4)
                val n1 = (((b[0].toInt() and 0xFF) shl 8) or (b[1].toInt() and 0xFF)) % 9000 + 1000
                val n2 = (((b[2].toInt() and 0xFF) shl 8) or (b[3].toInt() and 0xFF)) % 9000 + 1000
                id = "ZD-$n1-$n2"
                prefs.edit().putString("android_host_id", id).apply()
            }
            return id
        }
        set(value) = prefs.edit().putString("android_host_id", Crypto.normalizeHostId(value)).apply()

    var androidHostPin: String
        get() {
            var p = prefs.getString("android_host_pin", "") ?: ""
            if (p.length < 4) {
                val b = Crypto.randomBytes(4)
                val num = (((b[0].toLong() and 0xFF) shl 24) or ((b[1].toLong() and 0xFF) shl 16) or ((b[2].toLong() and 0xFF) shl 8) or (b[3].toLong() and 0xFF)) % 900000L + 100000L
                p = String.format("%06d", num)
                prefs.edit().putString("android_host_pin", p).apply()
            }
            return p
        }
        set(value) = prefs.edit().putString("android_host_pin", value.trim()).apply()
}
