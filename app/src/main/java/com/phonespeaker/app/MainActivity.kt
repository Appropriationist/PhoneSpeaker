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
    private var multicastLock: android.net.wifi.WifiManager.MulticastLock? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityMainBinding.inflate(layoutInflater)
        setContentView(binding.root)

        window.addFlags(android.view.WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)

        requestNotificationPermission()

        // Android 需要 MulticastLock 才能收到 UDP 广播
        try {
            val wm = applicationContext.getSystemService(Context.WIFI_SERVICE) as android.net.wifi.WifiManager
            multicastLock = wm.createMulticastLock("PhoneSpeakerDiscover").apply {
                setReferenceCounted(false)
                acquire()
            }
        } catch (_: Exception) {}

        // 启动自动发现
        Discovery.onFound = { list ->
            handler.post {
                pcs = list
                refreshList()
            }
        }
        Discovery.start()
        Discovery.poke()

        // 列表点击 = 连接
        binding.listPc.setOnItemClickListener { _, _, pos, _ ->
            val pc = pcs.getOrNull(pos) ?: return@setOnItemClickListener
            bind(pc)
            startPlayback(pc.url)
        }

        binding.btnToggle.setOnClickListener {
            if (AudioService.isRunning) stopPlayback() else {
                val pc = pcs.firstOrNull()
                if (pc != null) {
                    bind(pc)
                    startPlayback(pc.url)
                } else {
                    Toast.makeText(this, "还没搜到电脑，请确认在同一 WiFi", Toast.LENGTH_SHORT).show()
                }
            }
        }

        // 手动输入
        binding.tvManual.setOnClickListener {
            val shown = binding.panelManual.visibility == View.VISIBLE
            binding.panelManual.visibility = if (shown) View.GONE else View.VISIBLE
        }
        binding.etUrl.setText(getSavedUrl())

        refreshList()

        // 如果之前连过，自动重连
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
        } else {
            binding.listPc.visibility = View.VISIBLE
            binding.tvEmpty.visibility = View.GONE
            val labels = pcs.map { it.display }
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
                val sb = StringBuilder()
                if (AudioService.isRunning) {
                    sb.append(if (AudioService.connected) "已连接" else "连接中…")
                    if (AudioService.latencyMs > 0) sb.append("  ·  ${AudioService.latencyMs} ms")
                } else {
                    sb.append(if (pcs.isEmpty()) "未发现电脑" else "发现 ${pcs.size} 台电脑，点击连接")
                }
                binding.tvStatus.text = sb.toString()
                binding.btnToggle.text = if (AudioService.isRunning) "停止" else "开始"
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
        Discovery.stop()
        try { multicastLock?.release() } catch (_: Exception) {}
        multicastLock = null
    }
}
