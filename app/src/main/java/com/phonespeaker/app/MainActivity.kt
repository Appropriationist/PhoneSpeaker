package com.phonespeaker.app

import android.Manifest
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.view.View
import android.widget.ArrayAdapter
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import androidx.core.app.ActivityCompat
import androidx.core.content.ContextCompat
import com.phonespeaker.app.databinding.ActivityMainBinding

class MainActivity : AppCompatActivity() {

    private lateinit var binding: ActivityMainBinding
    private val handler = android.os.Handler(android.os.Looper.getMainLooper())
    private var pcs: List<Discovery.FoundPC> = emptyList()
    private var adapter: ArrayAdapter<String>? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)

        // 首次启动 → 跳向导
        val prefs = getSharedPreferences("settings", Context.MODE_PRIVATE)
        if (!prefs.getBoolean("guide_done", false)) {
            startActivity(Intent(this, GuideActivity::class.java))
            finish()
            return
        }

        binding = ActivityMainBinding.inflate(layoutInflater)
        setContentView(binding.root)

        window.addFlags(android.view.WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)

        requestNotificationPermission()

        // Discovery 与 MulticastLock 由 App（Application）统一管理，
        // Activity 只负责消费结果，避免生命周期错乱导致发现停止。
        Discovery.onFound = { list ->
            handler.post {
                pcs = list
                refreshList()
            }
        }
        pcs = Discovery.current()
        Discovery.start()
        Discovery.poke()

        // 列表点击 = 连接
        binding.listPc.setOnItemClickListener { _, _, pos, _ ->
            val pc = pcs.getOrNull(pos) ?: return@setOnItemClickListener
            bind(pc)
            // 用户明确点了 WiFi 候选：本次运行尊重选择，不再自动切回 USB
            userPinned = !pc.isUsb
            startPlayback(pc.url)
        }

        binding.btnToggle.setOnClickListener {
            if (AudioService.isRunning) {
                stopPlayback()
                userPinned = false
            } else {
                val pc = pcs.firstOrNull()
                if (pc != null) {
                    bind(pc)
                    startPlayback(pc.url)
                } else {
                    val saved = getSavedUrl()
                    if (saved.isNotEmpty()) startPlayback(saved)
                    else Toast.makeText(this, "还没搜到电脑，请确认在同一 WiFi", Toast.LENGTH_SHORT).show()
                }
            }
        }

        // 手动输入
        binding.tvManual.setOnClickListener {
            val shown = binding.etUrl.visibility == View.VISIBLE
            binding.etUrl.visibility = if (shown) View.GONE else View.VISIBLE
            if (!shown) binding.etUrl.setText(getSavedUrl())
        }
        binding.etUrl.setOnEditorActionListener { v, _, _ ->
            val url = v.text.toString().trim()
            if (url.startsWith("ws://")) {
                saveManualUrl(url)
                switching = true
                restartPlayback(url)
                handler.postDelayed({ switching = false }, 1200)
            }
            true
        }

        refreshList()

        // 自动重连上次的地址；若 USB 候选已出现，preferUsbChannel() 会在 ticker 里切过去
        val saved = getSavedUrl()
        if (saved.isNotEmpty() && !AudioService.isRunning) {
            val usb = pcs.firstOrNull { it.isUsb }
            val savedCandidate = pcs.firstOrNull { it.url == saved }
            if (usb != null && savedCandidate != null && !savedCandidate.isUsb) {
                bind(usb)
                startPlayback(usb.url)
            } else {
                startPlayback(saved)
            }
        } else if (saved.isEmpty() && !AudioService.isRunning) {
            pcs.firstOrNull { it.isUsb }?.let {
                bind(it)
                startPlayback(it.url)
            }
        }
    }

    private fun bind(pc: Discovery.FoundPC) {
        getSharedPreferences("settings", Context.MODE_PRIVATE)
            .edit().putString("url", pc.url).putBoolean("url_usb", pc.isUsb).apply()
    }

    private fun saveManualUrl(url: String) {
        getSharedPreferences("settings", Context.MODE_PRIVATE)
            .edit().putString("url", url).putBoolean("url_usb", false).apply()
    }

    /**
     * USB 通道优先（由 ticker 每 400ms 调一次，避免发现回调里的竞态）：
     *  - 保存的地址是 WiFi 候选、同时出现了 USB 候选 → 切到 USB；
     *  - 保存的是 USB 地址但该候选消失（拔线/关闭共享）→ 退回 WiFi 候选；
     *  - 手动输入的地址不在候选里 → 保持不动。
     */
    private var switching = false
    private var userPinned = false

    private fun preferUsbChannel() {
        if (switching || userPinned) return
        val saved = getSavedUrl()
        // 从没连过：不动，等用户点（列表里 USB 已排第一）
        if (saved.isEmpty()) return

        val usb = pcs.firstOrNull { it.isUsb }
        val savedCandidate = pcs.firstOrNull { it.url == saved }
        val savedIsUsb = savedCandidate?.isUsb == true
        val savedWasUsb = getSharedPreferences("settings", Context.MODE_PRIVATE)
            .getBoolean("url_usb", false)

        // 情况一：当前是这台电脑的 WiFi 候选，同时出现了 USB 候选 → 切到 USB
        if (usb != null && saved != usb.url && savedCandidate != null && !savedIsUsb) {
            switching = true
            bind(usb)
            restartPlayback(usb.url)
            switching = false
            return
        }
        // 情况二：之前走的是 USB 候选，现在它消失了（拔线/关闭共享）→ 退回其他候选
        if (savedWasUsb && savedCandidate == null) {
            val fallback = pcs.firstOrNull { !it.isUsb } ?: pcs.firstOrNull() ?: return
            switching = true
            bind(fallback)
            restartPlayback(fallback.url)
            switching = false
        }
    }

    private fun restartPlayback(url: String) {
        // 服务端有 1 秒上报间隔，旧连接延后 600ms 关闭；这样新地址不会因为 isRunning 被忽略。
        if (AudioService.isRunning && AudioService.serverUrl == url) return
        val intent = Intent(this, AudioService::class.java).apply {
            action = AudioService.ACTION_RESTART
            putExtra("url", url)
        }
        ContextCompat.startForegroundService(this, intent)
    }

    private fun getSavedUrl(): String {
        val prefs = getSharedPreferences("settings", Context.MODE_PRIVATE)
        return prefs.getString("url", "") ?: ""
    }

    private fun refreshList() {
        val running = AudioService.isRunning
        binding.btnToggle.text = if (running) "停止" else "开始"

        if (pcs.isEmpty()) {
            binding.listPc.visibility = View.GONE
            binding.tvEmpty.visibility = View.VISIBLE
            binding.tvPcTitle.visibility = View.GONE
        } else {
            binding.listPc.visibility = View.VISIBLE
            binding.tvEmpty.visibility = View.GONE
            binding.tvPcTitle.visibility = View.VISIBLE
            val labels = pcs.map {
                val icon = if (it.isUsb) "🔌" else "📻"
                // 标注「电脑端」避免误解：这是 PC 的网卡类型，不是手机怎么连的
                val tag = if (it.linkType.isNotEmpty()) "  ·  电脑端：${it.linkType}" else ""
                "$icon  ${it.name}\n     ${it.host}:${it.port}$tag"
            }
            adapter = ArrayAdapter(this, android.R.layout.simple_list_item_1, labels).also {
                binding.listPc.adapter = it
            }
        }
    }

    private fun startPlayback(url: String) {
        if (url.isBlank()) return
        val intent = Intent(this, AudioService::class.java).apply {
            action = AudioService.ACTION_START
            putExtra("url", url)
        }
        ContextCompat.startForegroundService(this, intent)
        requestBatteryOptimization()
        handler.postDelayed({ refreshList() }, 300)
    }

    private fun stopPlayback() {
        val intent = Intent(this, AudioService::class.java).apply {
            action = AudioService.ACTION_STOP
        }
        startService(intent)
        handler.postDelayed({ refreshList() }, 300)
    }

    private fun requestNotificationPermission() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            if (ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS)
                != PackageManager.PERMISSION_GRANTED) {
                ActivityCompat.requestPermissions(
                    this, arrayOf(Manifest.permission.POST_NOTIFICATIONS), 1)
            }
        }
    }

    private fun requestBatteryOptimization() {
        try {
            val pm = getSystemService(Context.POWER_SERVICE) as android.os.PowerManager
            if (!pm.isIgnoringBatteryOptimizations(packageName)) {
                startActivity(Intent(android.provider.Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS,
                    android.net.Uri.parse("package:$packageName")))
            }
        } catch (_: Exception) {}
    }

    private val ticker = object : Runnable {
        override fun run() {
            if (!isFinishing) {
                preferUsbChannel()
                val running = AudioService.isRunning
                val connected = AudioService.connected

                when {
                    running && connected -> {
                        binding.tvBigStatus.text = "已连接"
                        binding.tvBigStatus.setTextColor(0xFF38E0A8.toInt())
                        binding.tvSubStatus.text = "电脑的声音正在这台手机上播放"
                        binding.panelLatency.visibility = View.VISIBLE
                        val lat = AudioService.latencyMs
                        binding.tvLatencyValue.text = if (lat > 0) lat.toString() else "—"
                        binding.tvLatencyValue.setTextColor(
                            when {
                                lat in 1..40 -> 0xFF38E0A8.toInt()
                                lat in 41..80 -> 0xFFFFB648.toInt()
                                lat > 80 -> 0xFFFF6E6E.toInt()
                                else -> 0xFF7D8798.toInt()
                            })
                    }
                    running -> {
                        binding.tvBigStatus.text = "连接中…"
                        binding.tvBigStatus.setTextColor(0xFFFFB648.toInt())
                        binding.tvSubStatus.text = "正在连接电脑"
                        binding.panelLatency.visibility = View.GONE
                    }
                    else -> {
                        binding.tvBigStatus.text = "未连接"
                        binding.tvBigStatus.setTextColor(0xFF7D8798.toInt())
                        binding.tvSubStatus.text = if (pcs.isEmpty())
                            "正在搜索电脑…" else "点击「开始」或选择下方电脑"
                        binding.panelLatency.visibility = View.GONE
                    }
                }

                binding.btnToggle.text = if (running) "停止" else "开始"
                handler.postDelayed(this, 400)
            }
        }
    }

    override fun onResume() {
        super.onResume()
        handler.removeCallbacks(ticker)
        handler.post(ticker)
        Discovery.poke()
    }

    override fun onPause() {
        super.onPause()
        handler.removeCallbacks(ticker)
    }

    override fun onDestroy() {
        super.onDestroy()
        // Discovery / MulticastLock 归 App 管理，这里什么都不做。
    }
}
