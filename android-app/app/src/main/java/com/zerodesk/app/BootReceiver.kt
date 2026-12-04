package com.zerodesk.app

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

/**
 * Automatically starts ZeroDesk's background standby service when the Android phone or
 * Android TV / Projector boots up, or immediately after an in-app auto-update completes.
 */
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent?) {
        val action = intent?.action ?: return
        if (action == Intent.ACTION_BOOT_COMPLETED ||
            action == Intent.ACTION_LOCKED_BOOT_COMPLETED ||
            action == Intent.ACTION_MY_PACKAGE_REPLACED ||
            action == "android.intent.action.QUICKBOOT_POWERON"
        ) {
            BackgroundHostService.ensureRunning(context.applicationContext)
        }
    }
}
