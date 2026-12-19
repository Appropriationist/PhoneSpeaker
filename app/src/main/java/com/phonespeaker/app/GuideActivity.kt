package com.phonespeaker.app

import android.content.Context
import android.content.Intent
import android.os.Bundle
import android.view.View
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import com.phonespeaker.app.databinding.ActivityGuideBinding

/**
 * 首次使用向导：3 步图文，带失败分支。
 * 只在第一次打开 APP 时显示，完成后不再出现。
 */
class GuideActivity : AppCompatActivity() {

    private lateinit var binding: ActivityGuideBinding
    private var step = 0
    private var foundPc: Discovery.FoundPC? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityGuideBinding.inflate(layoutInflater)
        setContentView(binding.root)

        showStep(0)

        binding.btnNext.setOnClickListener {
            when (step) {
                0 -> { showStep(1) }
                1 -> {
                    // 检查是否发现电脑
                    foundPc = Discovery.current().firstOrNull()
                    if (foundPc == null) {
                        // 没发现，给排查建议
                        showStep(3)
                    } else {
                        showStep(2)
                    }
                }
                2 -> finishGuide()
                3 -> { showStep(1); Discovery.poke() }
            }
        }

        binding.btnSkip.setOnClickListener { finishGuide() }

        // Discovery 由 App 管理，这里只是消费结果
        Discovery.onFound = { list ->
            runOnUiThread {
                val pc = list.firstOrNull()
                if (pc != null && step == 1) {
                    foundPc = pc
                    binding.tvStep2Detail.text = "✅ 已找到电脑：${pc.name}\n${pc.host}:${pc.port}"
                }
            }
        }
        Discovery.start()
        Discovery.poke()
    }

    private fun showStep(n: Int) {
        step = n
        binding.btnSkip.visibility = if (n < 2) View.VISIBLE else View.GONE

        when (n) {
            0 -> {
                binding.tvTitle.text = "欢迎使用手机音响"
                binding.tvIcon.text = "🔊"
                binding.tvBody.text = "把你的手机变成电脑的音响。\n\n不需要蓝牙，不需要电脑音箱，\n只要手机和电脑连同一个 WiFi。"
                binding.tvBody.visibility = View.VISIBLE
                binding.panelResult.visibility = View.GONE
                binding.tvStep2Detail.visibility = View.GONE
                binding.btnNext.text = "开始设置"
            }
            1 -> {
                binding.tvTitle.text = "确保连上同一个 WiFi"
                binding.tvIcon.text = "📶"
                binding.tvBody.text = "① 手机上打开 WLAN\n② 确认电脑和手机在同一个 WiFi（同一个路由器）\n\n正在搜索电脑…"
                binding.tvBody.visibility = View.VISIBLE
                binding.panelResult.visibility = View.GONE
                binding.tvStep2Detail.visibility = View.VISIBLE
                binding.tvStep2Detail.text = "🔍 正在搜索局域网内的电脑…"
                binding.btnNext.text = "下一步"
            }
            2 -> {
                binding.tvTitle.text = "找到了！"
                binding.tvIcon.text = "✅"
                binding.tvBody.text = "电脑已经找到，点击下面的按钮\n开始播放电脑的声音。"
                binding.tvBody.visibility = View.VISIBLE
                binding.panelResult.visibility = View.VISIBLE
                binding.tvStep2Detail.visibility = View.GONE
                val pc = foundPc
                binding.tvResult.text = if (pc != null)
                    "📻 ${pc.name}\n${pc.host}:${pc.port}" else "未找到"
                binding.btnNext.text = "开始使用"
            }
            3 -> {
                binding.tvTitle.text = "没找到电脑？"
                binding.tvIcon.text = "🤔"
                binding.tvBody.text = """按顺序检查：

1. 电脑上是否打开了「手机音响」？
   托盘里有个绿色喇叭图标

2. 手机和电脑是否连同一个 WiFi？
   手机设置 → WLAN，看网络名是否一致

3. Windows 防火墙是否拦了？
   第一次运行 exe 会弹「是否允许访问网络」，
   必须点「允许」

4. 路由器是否开了「访客网络」或 AP 隔离？
   换成主 WiFi 试试

⚡ WiFi 实在不行？用 USB 线

① 用数据线连电脑和手机
② 手机弹出「USB 连接方式」→ 选「USB 网络共享」
③ 点下面的「重新搜索」"""
                binding.tvBody.visibility = View.VISIBLE
                binding.panelResult.visibility = View.GONE
                binding.tvStep2Detail.visibility = View.GONE
                binding.btnNext.text = "重新搜索"
            }
        }
    }

    private fun finishGuide() {
        getSharedPreferences("settings", Context.MODE_PRIVATE)
            .edit().putBoolean("guide_done", true).apply()

        val pc = foundPc ?: Discovery.current().firstOrNull()
        if (pc != null) {
            getSharedPreferences("settings", Context.MODE_PRIVATE)
                .edit().putString("url", pc.streamUrl).putString("channel", pc.url).putBoolean("url_usb", pc.isUsb).apply()

            val intent = Intent(this, AudioService::class.java).apply {
                action = AudioService.ACTION_START
                putExtra("url", pc.streamUrl)
            }
            ContextCompat.startForegroundService(this, intent)
            Toast.makeText(this, "已开始播放", Toast.LENGTH_SHORT).show()
        }

        startActivity(Intent(this, MainActivity::class.java))
        finish()
    }

    // 注意：不要在 onDestroy 里 stop Discovery。
    // 主界面还要用它继续发现，stop 会导致「一直显示正在搜索电脑」。
    // Discovery 的生命周期由 MainActivity 管理。
}
