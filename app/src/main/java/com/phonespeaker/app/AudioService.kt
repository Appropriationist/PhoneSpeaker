package com.phonespeaker.app

import android.app.*
import android.content.Context
import android.content.Intent
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioTrack
import android.os.Build
import android.os.IBinder
import android.os.PowerManager
import android.util.Log
import androidx.core.app.NotificationCompat
import okhttp3.*
import okio.ByteString
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

/**
 * 前台服务：WebSocket 收 PCM + AudioTrack 低延迟播放。
 *
 * 关键设计：
 *  - AudioTrack 在独立线程跑，不受 UI/浏览器调度影响，息屏照常播放
 *  - 前台服务 + WakeLock，系统不会杀
 *  - 自带抖动缓冲，网络抖动不会断音
 */
class AudioService : Service() {

    companion object {
        private const val TAG = "PhoneSpeaker"
        private const val CHANNEL_ID = "phonespeaker_playback"
        private const val NOTIF_ID = 1

        const val SAMPLE_RATE = 48000
        const val CHANNELS = 2
        const val BYTES_PER_FRAME = 4          // 16bit 立体声
        const val BYTES_PER_MS = SAMPLE_RATE * BYTES_PER_FRAME / 1000

        // 播放循环里缓冲区不足时的最大等待轮数。
        // 每轮 Thread.sleep(2)，50 轮约 100ms。超过就判定为真的断流。
        const val MAX_WAIT_LOOPS = 50

        const val ACTION_START = "start"
        const val ACTION_STOP = "stop"

        @Volatile var isRunning = false
            private set
        @Volatile var serverUrl = ""
            private set
        @Volatile var latencyMs = 0
            private set
        @Volatile var connected = false
            private set
        @Volatile var underruns = 0L
            private set
        @Volatile var volumeScale = 1.0f
            private set
    }

    private var audioTrack: AudioTrack? = null
    private var webSocket: WebSocket? = null
    private var wakeLock: PowerManager.WakeLock? = null
    private val playing = AtomicBoolean(false)
    private val bytesReceived = AtomicLong(0)
    // 延迟回传线程：每秒把手机端播放缓冲延迟发给电脑端
    private var reportThread: Thread? = null

    private val ring by lazy { PcmRing(BYTES_PER_MS * 60) }
    private var playThread: Thread? = null
    private var netThread: Thread? = null
    // 跨 WebSocket 帧的残留字节，保证 4 字节帧对齐
    @Volatile private var pendingTail: ByteArray = ByteArray(0)

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        createNotificationChannel()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                stopPlayback()
                stopSelf()
                return START_NOT_STICKY
            }
            else -> {
                val url = intent?.getStringExtra("url") ?: ""
                if (url.isNotEmpty()) {
                    serverUrl = url
                    startPlayback(url)
                }
            }
        }
        return START_STICKY
    }

    private fun startPlayback(url: String) {
        if (isRunning) return
        isRunning = true

        startForeground(NOTIF_ID, buildNotification("正在连接…"))

        acquireWakeLock()

        // 播放线程：AudioTrack 独立消费
        playThread = Thread({ playLoop() }, "AudioPlay").apply {
            priority = Thread.MAX_PRIORITY
            start()
        }

        // 网络线程：WebSocket 收数据
        netThread = Thread({ connectLoop(url) }, "Net").apply {
            start()
        }

        // 延迟回传线程：每秒上报手机端缓冲延迟
        reportThread = Thread({ reportLoop() }, "Report").apply {
            start()
        }

        Log.i(TAG, "playback started, url=$url")
    }

    /**
     * 每秒把手机端当前缓冲延迟(ms)通过 WebSocket 文本帧回传给电脑端。
     * 电脑端收到后实时显示，这才是真正的端到端延迟。
     */
    private fun reportLoop() {
        while (isRunning) {
            try {
                Thread.sleep(1000)
                val ws = webSocket
                if (ws != null && connected) {
                    val ms = latencyMs
                    // 同时上报手机自己的网络类型，让电脑端显示真实链路
                    val net = networkType()
                    val json = "{\"type\":\"latency\",\"value\":$ms,\"net\":\"$net\"}"
                    ws.send(json)
                }
            } catch (_: Exception) {}
        }
    }

    /** 手机当前走的是什么网络。 */
    private fun networkType(): String {
        return try {
            val cm = getSystemService(Context.CONNECTIVITY_SERVICE) as
                android.net.ConnectivityManager
            val caps = cm.getNetworkCapabilities(cm.activeNetwork)
            when {
                caps == null -> "未知"
                caps.hasTransport(android.net.NetworkCapabilities.TRANSPORT_WIFI) -> "WiFi"
                caps.hasTransport(android.net.NetworkCapabilities.TRANSPORT_CELLULAR) -> "移动网络"
                caps.hasTransport(android.net.NetworkCapabilities.TRANSPORT_ETHERNET) -> "USB/有线"
                else -> "未知"
            }
        } catch (_: Exception) { "未知" }
    }

    private fun acquireWakeLock() {
        val pm = getSystemService(Context.POWER_SERVICE) as PowerManager
        wakeLock = pm.newWakeLock(
            PowerManager.PARTIAL_WAKE_LOCK, "PhoneSpeaker::Audio"
        ).apply {
            setReferenceCounted(false)
            acquire(24 * 60 * 60 * 1000L)  // 最长 24 小时
        }
    }

    private fun playLoop() {
        // 关键1：音频写入线程必须是 URGENT_AUDIO 优先级，
        // 否则会被系统调度抢占，导致 AudioTrack 的 FIFO 被抽空 → 爆音/电音。
        android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_URGENT_AUDIO)

        val minBuf = AudioTrack.getMinBufferSize(
            SAMPLE_RATE, AudioFormat.CHANNEL_OUT_STEREO, AudioFormat.ENCODING_PCM_16BIT
        )
        // 关键2：低延迟模式，但保留足够 buffer 防 underrun
        // 用 LOW_LATENCY 能让系统给 fast path（小 FIFO），配合 URGENT_AUDIO 优先级
        // 实际延迟取决于 ring 大小（60ms），AudioTrack buffer 只是防抖
        val bufSize = maxOf(minBuf * 2, BYTES_PER_MS * 80)

        val track = AudioTrack.Builder()
            .setAudioAttributes(
                AudioAttributes.Builder()
                    .setUsage(AudioAttributes.USAGE_MEDIA)
                    .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
                    .build()
            )
            .setAudioFormat(
                AudioFormat.Builder()
                    .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                    .setSampleRate(SAMPLE_RATE)
                    .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO)
                    .build()
            )
            .setBufferSizeInBytes(bufSize)
            .setTransferMode(AudioTrack.MODE_STREAM)
            .setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
            .build()

        audioTrack = track

        // 关键3：起播前预缓冲 40ms（ring 容量 60ms，预缓冲 40ms 足够防抖又低延迟）
        val preloadMs = 40
        val preloadBytes = BYTES_PER_MS * preloadMs
        val preloadDeadline = System.currentTimeMillis() + 3000
        while (playing.get() && ring.available < preloadBytes) {
            if (System.currentTimeMillis() > preloadDeadline) break
            Thread.sleep(2)
        }

        track.play()
        playing.set(true)

        val chunk = ByteArray(BYTES_PER_MS * 20)   // 单次最多写 20ms
        val silence = ByteArray(chunk.size)
        var emptyWriteCount = 0

        try {
            while (playing.get()) {
                val avail = ring.available

                // 按「实际有多少」读，而不是死等攒够 20ms。
                // PC 端每 10ms 发一块，硬等 20ms 会让播放节奏和到达节奏错位，
                // 表现就是周期性卡顿。只要有完整的一帧就立刻播出去。
                if (avail >= BYTES_PER_FRAME) {
                    val want = minOf(avail, chunk.size)
                    val n = ring.read(chunk, 0, want)
                    val aligned = (n / BYTES_PER_FRAME) * BYTES_PER_FRAME
                    if (aligned > 0) {
                        if (volumeScale != 1.0f) applyVolume(chunk, aligned)
                        track.write(chunk, 0, aligned)
                        emptyWriteCount = 0
                        latencyMs = ring.available / BYTES_PER_MS
                        continue
                    }
                }

                // 真的一点数据都没有了。
                // 先短暂让出 CPU 等下一块到达，不要立刻写静音 ——
                // 立刻补静音会把音频切成「有声 + 无声」交替，听感就是卡顿。
                if (emptyWriteCount < MAX_WAIT_LOOPS) {
                    emptyWriteCount++
                    Thread.sleep(2)
                    continue
                }

                // 连续约 100ms 没有任何数据：判定为断流。
                // 写静音维持 AudioTrack FIFO，避免 underrun 爆音。
                track.write(silence, 0, silence.size)
                emptyWriteCount++
                if (emptyWriteCount >= MAX_WAIT_LOOPS + 5) latencyMs = 0
            }
        } catch (e: Exception) {
            Log.e(TAG, "playLoop error", e)
        } finally {
            try { track.stop() } catch (_: Exception) {}
            try { track.release() } catch (_: Exception) {}
            audioTrack = null
            playing.set(false)
        }
    }

    private fun applyVolume(data: ByteArray, len: Int) {
        val s = volumeScale
        var i = 0
        while (i + 1 < len) {
            val v = ((data[i].toInt() and 0xFF) or (data[i + 1].toInt() shl 8)).toShort()
            val scaled = (v * s).toInt().coerceIn(-32768, 32767).toShort()
            data[i] = (scaled.toInt() and 0xFF).toByte()
            data[i + 1] = ((scaled.toInt() shr 8) and 0xFF).toByte()
            i += 2
        }
    }

    private fun connectLoop(url: String) {
        val client = OkHttpClient.Builder()
            .readTimeout(0, TimeUnit.MILLISECONDS)
            .retryOnConnectionFailure(true)
            .build()

        while (isRunning) {
            try {
                UpdateNotification("正在连接 $url")
                val req = Request.Builder().url(url).build()

                // 关键：用 latch 等待 onOpen 回来，避免重入建多个连接
                val connectedLatch = java.util.concurrent.CountDownLatch(1)

                client.newWebSocket(req, object : WebSocketListener() {
                    override fun onOpen(ws: WebSocket, response: Response) {
                        connected = true
                        webSocket = ws
                        UpdateNotification("已连接 · 正在播放")
                        Log.i(TAG, "ws connected")
                        connectedLatch.countDown()
                    }

                    override fun onMessage(ws: WebSocket, bytes: ByteString) {
                        val data = bytes.toByteArray()
                        if (data.isEmpty()) return

                        // 关键：16bit 立体声一帧 4 字节。若写入字节数不是 4 的倍数，
                        // 后续所有样本都会错位，听起来就是噪音/电音。
                        // 这里把不足一帧的尾巴留到下次拼接。
                        val total = pendingTail.size + data.size
                        val usable = (total / BYTES_PER_FRAME) * BYTES_PER_FRAME
                        if (usable <= 0) {
                            pendingTail = pendingTail + data
                            return
                        }

                        val combined = if (pendingTail.isEmpty()) data
                                       else pendingTail + data
                        val tailStart = usable
                        pendingTail = if (tailStart < combined.size)
                            combined.copyOfRange(tailStart, combined.size)
                        else ByteArray(0)

                        ring.write(combined, 0, usable)
                        bytesReceived.addAndGet(usable.toLong())
                        latencyMs = ring.available / BYTES_PER_MS
                    }

                    override fun onMessage(ws: WebSocket, text: String) {
                        Log.i(TAG, "ws text: $text")
                        if (text.contains("\"gain\"")) {
                            val m = Regex("\"value\"\\s*:\\s*([0-9.]+)").find(text)
                            m?.let {
                                volumeScale = it.groupValues[1].toFloat().coerceIn(0f, 2f)
                            }
                        }
                    }

                    override fun onFailure(ws: WebSocket, t: Throwable, response: Response?) {
                        connected = false
                        underruns++
                        Log.w(TAG, "ws failure: ${t.message}")
                        UpdateNotification("连接断开，重试中…")
                        connectedLatch.countDown()
                    }

                    override fun onClosed(ws: WebSocket, code: Int, reason: String) {
                        connected = false
                        Log.i(TAG, "ws closed: $code")
                    }
                })

                // 等 onOpen 或 onFailure 回来（最多 10 秒）
                if (!connectedLatch.await(10, TimeUnit.SECONDS)) {
                    Log.w(TAG, "连接超时")
                }

                // 阻塞直到连接断开
                while (isRunning && connected) Thread.sleep(500)

                if (isRunning) Thread.sleep(800)   // 重连间隔

            } catch (e: Exception) {
                Log.e(TAG, "connectLoop error", e)
                connected = false
                if (isRunning) Thread.sleep(1000)
            }
        }
    }

    private fun stopPlayback() {
        isRunning = false
        playing.set(false)
        try { webSocket?.close(1000, "stop") } catch (_: Exception) {}
        webSocket = null
        connected = false
        ring.clear()
        try { wakeLock?.release() } catch (_: Exception) {}
        wakeLock = null
        try { playThread?.join(1000) } catch (_: Exception) {}
        try { netThread?.join(1000) } catch (_: Exception) {}
        stopForeground(true)
    }

    private fun createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val ch = NotificationChannel(
                CHANNEL_ID, "音频播放",
                NotificationManager.IMPORTANCE_LOW
            ).apply {
                description = "手机音响播放状态"
                setShowBadge(false)
            }
            val nm = getSystemService(NotificationManager::class.java)
            nm.createNotificationChannel(ch)
        }
    }

    private fun buildNotification(text: String): Notification {
        val stopIntent = PendingIntent.getService(
            this, 0,
            Intent(this, AudioService::class.java).setAction(ACTION_STOP),
            PendingIntent.FLAG_IMMUTABLE
        )
        val openIntent = PendingIntent.getActivity(
            this, 1,
            Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE
        )

        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle("手机音响")
            .setContentText(text)
            .setSmallIcon(android.R.drawable.ic_media_play)
            .setOngoing(true)
            .setContentIntent(openIntent)
            .addAction(android.R.drawable.ic_media_pause, "停止", stopIntent)
            .setPriority(NotificationCompat.PRIORITY_LOW)
            .build()
    }

    private fun UpdateNotification(text: String) {
        try {
            val nm = getSystemService(NotificationManager::class.java)
            nm.notify(NOTIF_ID, buildNotification(text))
        } catch (_: Exception) {}
    }

    fun setVolume(v: Float) {
        volumeScale = v.coerceIn(0f, 2f)
    }

    override fun onDestroy() {
        stopPlayback()
        super.onDestroy()
    }
}

/** 定长环形缓冲，满时丢最旧数据。 */
class PcmRing(private val capacity: Int) {
    private val buf = ByteArray(capacity)
    private val lock = Any()
    private var readPos = 0
    private var writePos = 0
    private var count = 0

    val available: Int get() = synchronized(lock) { count }

    fun write(src: ByteArray, offset: Int, len: Int) {
        if (len <= 0) return
        synchronized(lock) {
            var off = offset
            var l = len
            if (l >= capacity) {
                off += l - capacity
                l = capacity
                readPos = 0; writePos = 0; count = 0
            }
            val overflow = count + l - capacity
            if (overflow > 0) {
                readPos = (readPos + overflow) % capacity
                count -= overflow
            }
            val first = minOf(l, capacity - writePos)
            System.arraycopy(src, off, buf, writePos, first)
            if (l > first) System.arraycopy(src, off + first, buf, 0, l - first)
            writePos = (writePos + l) % capacity
            count += l
        }
    }

    fun read(dst: ByteArray, offset: Int, len: Int): Int {
        synchronized(lock) {
            val n = minOf(len, count)
            if (n <= 0) return 0
            val first = minOf(n, capacity - readPos)
            System.arraycopy(buf, readPos, dst, offset, first)
            if (n > first) System.arraycopy(buf, 0, dst, offset + first, n - first)
            readPos = (readPos + n) % capacity
            count -= n
            return n
        }
    }

    fun clear() = synchronized(lock) { readPos = 0; writePos = 0; count = 0 }
}
