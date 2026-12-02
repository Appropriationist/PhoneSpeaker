package com.phonespeaker.app

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.os.Build
import androidx.core.content.ContextCompat

/** 开机自启：系统启动后自动拉起播放服务。 */
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != Intent.ACTION_BOOT_COMPLETED) return

        val prefs = context.getSharedPreferences("settings", Context.MODE_PRIVATE)
        val url = prefs.getString("url", null) ?: return
        val autoStart = prefs.getBoolean("autostart", true)
        if (!autoStart) return

        val svc = Intent(context, AudioService::class.java).apply {
            action = AudioService.ACTION_START
            putExtra("url", url)
        }
        try {
            ContextCompat.startForegroundService(context, svc)
        } catch (_: Exception) {}
    }
}
