package com.zerodesk.app

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder

/**
 * Persistent ultra-lightweight background service started automatically on Android boot
 * (BOOT_COMPLETED / MY_PACKAGE_REPLACED) and app launch.
 * Keeps ZeroDesk warm in background (START_STICKY, ~0% CPU/battery) with a quiet status
 * notification offering instant 1-tap access to open or share this device's screen.
 */
class BackgroundHostService : Service() {

    companion object {
        const val ACTION_START = "com.zerodesk.app.BG_START"
        const val ACTION_STOP = "com.zerodesk.app.BG_STOP"
        const val ACTION_PAUSE_SOCKETS = "com.zerodesk.app.BG_PAUSE"
        const val ACTION_RESUME_SOCKETS = "com.zerodesk.app.BG_RESUME"

        private const val CHANNEL_ID = "zerodesk_bg_channel"
        private const val NOTIF_ID = 7002

        @Volatile var isRunning = false
            private set

        fun ensureRunning(context: Context) {
            val prefs = AppPrefs(context)
            if (!prefs.autoStartBackground) return
            try {
                val intent = Intent(context, BackgroundHostService::class.java).apply {
                    action = ACTION_START
                }
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                    context.startForegroundService(intent)
                } else {
                    context.startService(intent)
                }
            } catch (_: Exception) {}
        }

        fun stop(context: Context) {
            try {
                val intent = Intent(context, BackgroundHostService::class.java).apply {
                    action = ACTION_STOP
                }
                context.startService(intent)
            } catch (_: Exception) {}
        }

        fun notifyScreenShareState(context: Context, sharingActive: Boolean) {
            if (!isRunning) return
            try {
                val intent = Intent(context, BackgroundHostService::class.java).apply {
                    action = if (sharingActive) ACTION_PAUSE_SOCKETS else ACTION_RESUME_SOCKETS
                }
                context.startService(intent)
            } catch (_: Exception) {}
        }
    }

    private lateinit var prefs: AppPrefs

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        prefs = AppPrefs(this)
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                isRunning = false
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
                    stopForeground(STOP_FOREGROUND_REMOVE)
                } else {
                    @Suppress("DEPRECATION")
                    stopForeground(true)
                }
                stopSelf()
                return START_NOT_STICKY
            }
            ACTION_PAUSE_SOCKETS, ACTION_RESUME_SOCKETS -> {
                return START_STICKY
            }
        }

        if (!prefs.autoStartBackground) {
            stopSelf()
            return START_NOT_STICKY
        }

        startForegroundQuiet()
        isRunning = true
        return START_STICKY
    }

    private fun startForegroundQuiet() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val ch = NotificationChannel(
                CHANNEL_ID,
                "ZeroDesk Segundo Plano",
                NotificationManager.IMPORTANCE_MIN
            ).apply {
                setShowBadge(false)
            }
            val nm = getSystemService(NotificationManager::class.java)
            nm.createNotificationChannel(ch)
        }

        val openPi = PendingIntent.getActivity(
            this, 10, Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val sharePi = PendingIntent.getActivity(
            this, 11, Intent(this, ShareScreenActivity::class.java),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        val builder = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            Notification.Builder(this, CHANNEL_ID)
        } else {
            @Suppress("DEPRECATION")
            Notification.Builder(this)
        }

        val notif = builder
            .setContentTitle("ZeroDesk ativo em segundo plano")
            .setContentText("ID: ${prefs.androidHostId} • Toque para conectar ou compartilhar tela")
            .setSmallIcon(R.drawable.ic_launcher_zd)
            .setContentIntent(openPi)
            .addAction(Notification.Action.Builder(null as android.graphics.drawable.Icon?, "Compartilhar Tela", sharePi).build())
            .setOngoing(true)
            .build()

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            startForeground(NOTIF_ID, notif, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE)
        } else if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            startForeground(NOTIF_ID, notif, 0)
        } else {
            startForeground(NOTIF_ID, notif)
        }
    }

    override fun onDestroy() {
        isRunning = false
        super.onDestroy()
    }
}
