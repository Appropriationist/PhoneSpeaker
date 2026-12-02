package com.phonespeaker.app

import android.app.Application
import android.content.Context

/**
 * 进程级初始化。
 *
 * MulticastLock 和 Discovery 必须跟着进程活，不能挂在 Activity 上
 * —— Activity 会因为旋转、跳转、切后台被销毁重建，
 * 一旦跟着它释放，就会出现「一直显示正在搜索电脑」。
 */
class App : Application() {

    private var multicastLock: android.net.wifi.WifiManager.MulticastLock? = null

    override fun onCreate() {
        super.onCreate()

        // 收 UDP 广播必须持有 MulticastLock，且要在整个进程生命周期内保持
        try {
            val wm = getSystemService(Context.WIFI_SERVICE) as android.net.wifi.WifiManager
            multicastLock = wm.createMulticastLock("PhoneSpeakerDiscover").apply {
                setReferenceCounted(false)
                acquire()
            }
        } catch (_: Exception) {}

        // 提前启动发现，页面一打开就有结果
        Discovery.start()
        Discovery.poke()
    }

    override fun onTerminate() {
        try { multicastLock?.release() } catch (_: Exception) {}
        multicastLock = null
        Discovery.stop()
        super.onTerminate()
    }
}
