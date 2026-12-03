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
            startPlayback(pc.url)
        }

        binding.btnToggle.setOnClickListener {
            if (AudioService.isRunning) {
                stopPlayback()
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
                getSharedPreferences("settings", Context.MODE_PRIVATE)
                    .edit().putString("url", url).apply()
                startPlayback(url)
            }
            true
        }

        refreshList()

        // 自动重连上次的地址
        val saved = getSavedUrl()
        if (saved.isNotEmpty() && !AudioService.isRunning) {
            startPlayback(saved)
        }
    }

    private fun bind(pc: Discovery.FoundPC) {
        getSharedPreferences("settings", Context.MODE_PRIVATE)
            .edit().putString("url", pc.url).apply()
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
