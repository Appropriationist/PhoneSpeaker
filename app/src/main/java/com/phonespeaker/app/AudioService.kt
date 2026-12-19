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

        // 抖动缓冲水位（毫秒）。
        // 电脑声卡时钟和手机 DAC 时钟差约 0.02~0.05%，数据会慢慢灌满缓冲。
        // 超过 HIGH_WATER 时逐帧丢弃（4 字节 = 20.8µs，听不出）抵消漂移，
        // 避免缓冲满了之后 PcmRing 一次丢一大段造成可闻的「卡」。
        const val TARGET_RING_MS = 20
        const val HIGH_WATER_MS = 35
        // 缓冲容量放宽到 100ms，给网络抖动留余量
        const val RING_CAPACITY_MS = 100

        const val ACTION_START = "start"
        const val ACTION_STOP = "stop"
        const val ACTION_RESTART = "restart"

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
        @Volatile var disconnects = 0L
            private set
        @Volatile var driftDrops = 0L
            private set
        @Volatile var decodeErrors = 0L
            private set
        @Volatile var codec = "pcm"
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

    private val ring by lazy { PcmRing(BYTES_PER_MS * RING_CAPACITY_MS) }
    private var wifiLock: android.net.wifi.WifiManager.WifiLock? = null
    private var playThread: Thread? = null
    private var netThread: Thread? = null
    // 跨 WebSocket 帧的残留字节，保证 4 字节帧对齐
    @Volatile private var pendingTail: ByteArray = ByteArray(0)

    // Opus 解码器（hello 里协商到 opus 才创建）
    @Volatile private var opusHandle = 0L
    private val opusOut = ByteArray(BYTES_PER_MS * 120)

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
            ACTION_RESTART -> {
                val url = intent.getStringExtra("url") ?: ""
                if (url.isNotEmpty() && url != serverUrl) {
                    Log.i(TAG, "switch channel -> $url")
                    stopPlayback()
                    serverUrl = url
                    startPlayback(url)
                }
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
                    val json = "{\"type\":\"latency\",\"value\":$ms,\"net\":\"$net\"," +
                            "\"under\":$underruns,\"drift\":$driftDrops," +
                            "\"ring\":${ring.available / BYTES_PER_MS}," +
                            "\"decErr\":$decodeErrors,\"codec\":\"$codec\"}"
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

        // 持有 WiFi 锁，防止系统省电策略导致 WiFi 数据突发/延迟。
        // Android 10+ 用 LOW_LATENCY 模式（专为实时音频/游戏设计），旧版本回退 HIGH_PERF。
        try {
            val wm = applicationContext.getSystemService(Context.WIFI_SERVICE)
                as android.net.wifi.WifiManager
            val mode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q)
                android.net.wifi.WifiManager.WIFI_MODE_FULL_LOW_LATENCY
            else
                @Suppress("DEPRECATION")
                android.net.wifi.WifiManager.WIFI_MODE_FULL_HIGH_PERF
            wifiLock = wm.createWifiLock(mode, "PhoneSpeaker::Wifi").apply {
                setReferenceCounted(false)
                acquire()
            }
        } catch (_: Exception) {}
    }

    private fun playLoop() {
        // 关键1：音频写入线程必须是 URGENT_AUDIO 优先级，
        // 否则会被系统调度抢占，导致 AudioTrack 的 FIFO 被抽空 → 爆音/电音。
        android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_URGENT_AUDIO)

        val minBuf = AudioTrack.getMinBufferSize(
            SAMPLE_RATE, AudioFormat.CHANNEL_OUT_STEREO, AudioFormat.ENCODING_PCM_16BIT
        )
        // AudioTrack 缓冲区只用来吸收短时抖动，不该当成主缓冲。
        // 之前设成 80ms，实测端到端延迟直接飙到 87ms —— 这个值就是延迟的主要来源。
        // 30ms 足够吸收网络抖动，又能把延迟压下来。
        val bufSize = maxOf(minBuf * 2, BYTES_PER_MS * 30)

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

        // 起播前预缓冲。20ms 足够让播放循环跑起来，
        // 之前 40ms 纯粹是白加延迟。
        val preloadMs = 20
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
        var starving = false

        // 每次至少攒够 5ms 再写，而不是一帧一帧挤。
        // PC 端 10ms 一块，5ms 的门槛能保证：
        //   - 不会因为死等 20ms 造成「有声/无声」交替（这是之前卡顿的原因）
        //   - 也不会把缓冲区读空到 0，留出应对网络抖动的余量
        val minChunk = BYTES_PER_MS * 5

        // 系统音频管线的固定延迟（ms）。
        // 由 dumpsys media.audio_flinger 实测：FastMixer mixPeriod=4ms、latency=21ms。
        // 这是从「写入 AudioTrack」到「喇叭出声」不可避免的开销。
        val SYSTEM_LATENCY_MS = 21

        val highWaterBytes = BYTES_PER_MS * HIGH_WATER_MS

        try {
            while (playing.get()) {
                var avail = ring.available

                // 缓冲水位控制：缓冲超过高水位说明电脑时钟比手机快，
                // 每次只丢 1 帧（4 字节 = 20.8µs，听不出），逐步把水位拉回 20ms。
                // 绝不能等缓冲满了让 PcmRing 一次丢一大段 —— 那是可闻的「卡」。
                if (avail > highWaterBytes) {
                    ring.dropOldest(BYTES_PER_FRAME)
                    driftDrops++
                    avail = ring.available
                }

                if (avail >= minChunk) {
                    val want = minOf(avail, chunk.size)
                    val n = ring.read(chunk, 0, want)
                    val aligned = (n / BYTES_PER_FRAME) * BYTES_PER_FRAME
                    if (aligned > 0) {
                        if (volumeScale != 1.0f) applyVolume(chunk, aligned)
                        track.write(chunk, 0, aligned)
                        emptyWriteCount = 0
                        starving = false

                        // 延迟 = ring 里还没被取走的积压 + 系统音频管线的固定延迟。
                        //
                        // 为什么不用 AudioTimestamp 相减：实测 framePosition 的计数起点
                        // 和我们的 framesWritten 对不上（差值约 2.6 秒），相减得到的
                        // 「未播帧数」毫无意义，会被 coerce 成 0 或离谱的大数。
                        //
                        // SYSTEM_LATENCY_MS 来自 dumpsys media.audio_flinger 实测：
                        // FastMixer 的 mixPeriod=4ms、latency=21ms，加上 HAL 缓冲，
                        // 这条 fast path 的固定开销就是 21ms 左右。
                        latencyMs = ring.available / BYTES_PER_MS + SYSTEM_LATENCY_MS
                        continue
                    }
                }

                // 数据不足 5ms：短暂让出 CPU 等下一块到达。
                // 关键是不能立刻写静音 —— 那会把音频切成「有声 + 无声」交替。
                if (emptyWriteCount < MAX_WAIT_LOOPS) {
                    emptyWriteCount++
                    Thread.sleep(1)
                    continue
                }

                // 连续约 50ms 没有任何可用数据：判定为断流。
                // 写静音维持 AudioTrack FIFO，避免 underrun 爆音。
                if (!starving) { starving = true; underruns++ }
                track.write(silence, 0, silence.size)
                emptyWriteCount++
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
        // 协商 Opus：旧版 PC 不认识 codec 参数，仍会按 PCM 发（hello 里会写明），
        // 这里只有收到 hello codec=opus 才会真的启用解码器。
        val target = if (url.contains("codec=")) url
                     else if (url.contains("?")) "$url&codec=opus"
                     else "$url?codec=opus"
        val client = OkHttpClient.Builder()
            .readTimeout(0, TimeUnit.MILLISECONDS)
            .retryOnConnectionFailure(true)
            .build()

        while (isRunning) {
            try {
                UpdateNotification("正在连接 $target")
                val req = Request.Builder().url(target).build()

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

                        // Opus 帧：一包就是完整的一帧（10ms 左右），直接解。
                        val h = opusHandle
                        if (h != 0L) {
                            val n = OpusDecoder.nativeDecode(h, data, data.size, opusOut)
                            if (n <= 0) {
                                decodeErrors++
                                if (decodeErrors <= 5 || decodeErrors % 100 == 0L)
                                    Log.w(TAG, "opus decode err=$n len=${data.size}")
                                return
                            }
                            val bytesOut = n * BYTES_PER_FRAME
                            ring.write(opusOut, 0, bytesOut)
                            bytesReceived.addAndGet(bytesOut.toLong())
                            return
                        }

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
                    }

                    override fun onMessage(ws: WebSocket, text: String) {
                        Log.i(TAG, "ws text: $text")
                        if (text.contains("\"hello\"")) {
                            if (text.contains("\"codec\":\"opus\"")) {
                                if (opusHandle == 0L) {
                                    opusHandle = OpusDecoder.nativeCreate(SAMPLE_RATE, CHANNELS)
                                }
                                codec = "opus"
                                Log.i(TAG, "codec=opus handle=$opusHandle")
                            } else {
                                // 连到旧版 PC（只会发 PCM）：把解码器关掉，走原路径
                                val h = opusHandle
                                opusHandle = 0L
                                if (h != 0L) try { OpusDecoder.nativeDestroy(h) } catch (_: Exception) {}
                                codec = "pcm"
                                Log.i(TAG, "codec=pcm (legacy server)")
                            }
                            return
                        }
                        if (text.contains("\"gain\"")) {
                            val m = Regex("\"value\"\\s*:\\s*([0-9.]+)").find(text)
                            m?.let {
                                volumeScale = it.groupValues[1].toFloat().coerceIn(0f, 2f)
                            }
                        }
                    }

                    override fun onFailure(ws: WebSocket, t: Throwable, response: Response?) {
                        connected = false
                        disconnects++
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
        val h = opusHandle
        opusHandle = 0L
        if (h != 0L) try { OpusDecoder.nativeDestroy(h) } catch (_: Exception) {}
        ring.clear()
        try { wakeLock?.release() } catch (_: Exception) {}
        wakeLock = null
        try { wifiLock?.release() } catch (_: Exception) {}
        wifiLock = null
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

    /** 丢弃最旧的 n 字节，用于抵消时钟漂移。 */
    fun dropOldest(n: Int) {
        if (n <= 0) return
        synchronized(lock) {
            val d = minOf(n, count)
            readPos = (readPos + d) % capacity
            count -= d
        }
    }
}
