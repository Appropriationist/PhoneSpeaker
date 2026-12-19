package com.phonespeaker.app

import android.app.*
import android.content.Context
import android.content.Intent
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTimestamp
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

        // ── v1.2.8 低延迟播放水位（毫秒）──
        // 以前只要有 >=5ms 数据就往 AudioTrack 写，160ms 的 AudioTrack 缓冲很快被灌满，
        // 实测系统里积压 112~126ms，界面上却显示 21ms。现在按播放头节流：
        //   · 只维持约 TARGET_TRACK_MS 的数据在 AudioTrack 队列里
        //   · 小环（网络抖动缓冲）超过 RING_HIGH_WATER_MS 就逐帧丢最旧的一帧抵消时钟漂移
        // 队列在 [TARGET- WRITE_CHUNK, TARGET] 之间锯齿波动（写入 4ms 一块）
        const val TARGET_TRACK_MS = 14
        const val WRITE_CHUNK_MS = 4
        const val MAX_TRACK_MS = 24
        const val PRELOAD_MS = 10
        const val MAX_WRITE_MS = WRITE_CHUNK_MS
        const val HIGH_WATER_MS = 25
        const val RING_CAPACITY_MS = 80
        // 实测（dumpsys media.audio_flinger）：AudioOut_D fast 通路 mixPeriod=4ms、latency=21ms
        const val BASE_LATENCY_FALLBACK_MS = 21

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
        // ── 供上报的真实水位（毫秒）──
        @Volatile var queuedMs = 0        // AudioTrack 里已写入、还没播的帧
            private set
        @Volatile var baseMs = 0          // AudioTrack.getLatency() 报告的管线基础延迟
            private set
        @Volatile var hwUnderruns = 0L   // AudioTrack.getUnderrunCount() 硬件侧欠载次数
            private set
        @Volatile var sysLatencyMs = 0    // 每秒实时反射调用 AudioTrack.getLatency()，用于核对它是否滞后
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
    // 每次播放会话的唯一代号。旧会话的线程 / 网络回调 / 播放线程醒来后
    // 一旦发现代号变了就立刻退出 —— 防止"停止后又被旧线程拉起来"
    // （v1.2.8 初版切换 PCM 时出现过两个 AudioTrack 同时写、两个连接并存）。
    @Volatile private var sessionGen = 0L
    // 跨 WebSocket 帧的残留字节，保证 4 字节帧对齐
    @Volatile private var pendingTail: ByteArray = ByteArray(0)

    // Opus 解码器（hello 里协商到 opus 才创建）
    @Volatile private var opusHandle = 0L
    private val opusOut = ByteArray(BYTES_PER_MS * 120)
    private var ditherState = 0x1234567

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
                    if (isRunning && url != serverUrl) {
                        Log.i(TAG, "restart with new url -> $url")
                        stopPlayback()
                        serverUrl = url
                        startPlayback(url)
                    } else if (!isRunning) {
                        serverUrl = url
                        startPlayback(url)
                    }
                }
            }
        }
        return START_STICKY
    }

    private fun startPlayback(url: String) {
        if (isRunning) return
        isRunning = true
        val gen = ++sessionGen
        Log.i(TAG, "startPlayback gen=$gen url=$url")

        startForeground(NOTIF_ID, buildNotification("正在连接…"))

        acquireWakeLock()

        // 播放线程：AudioTrack 独立消费
        playThread = Thread({ playLoop(gen) }, "AudioPlay").apply {
            priority = Thread.MAX_PRIORITY
            start()
        }

        // 网络线程：WebSocket 收数据
        netThread = Thread({ connectLoop(url, gen) }, "Net").apply {
            start()
        }

        // 延迟回传线程：每秒上报手机端缓冲延迟
        reportThread = Thread({ reportLoop(gen) }, "Report").apply {
            start()
        }

        Log.i(TAG, "playback started, url=$url")
    }

    /**
     * 每秒把手机端当前缓冲延迟(ms)通过 WebSocket 文本帧回传给电脑端。
     * 电脑端收到后实时显示，这才是真正的端到端延迟。
     */
    private fun reportLoop(gen: Long) {
        while (isRunning && gen == sessionGen) {
            try {
                Thread.sleep(1000)
                if (!isRunning || gen != sessionGen) break
                val ws = webSocket
                if (ws != null && connected) {
                    // 手机侧待播 = 解码/抖动环里没取走的 + AudioTrack 及 HAL 在途（AudioTimestamp 校准）。
                    // 以前只算了环里残留 + 固定 21ms，漏掉 AudioTrack 里积压的 100 多毫秒。
                    val ringMs = ring.available / BYTES_PER_MS
                    val q = queuedMs
                    val base = baseMs         // 平台 getLatency() 返回值，仅供参考（本机实测虚高）
                    val ms = ringMs + q
                    latencyMs = ms
                    val curSys = baseMs
                    val net = networkType()
                    val json = "{\"type\":\"latency\",\"value\":$ms,\"net\":\"$net\"," +
                            "\"q\":$q,\"base\":$base,\"ring\":$ringMs,\"sysLat\":$curSys," +
                            "\"hwUnder\":$hwUnderruns," +
                            "\"under\":$underruns,\"drift\":$driftDrops," +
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

    private fun playLoop(gen: Long) {
        // 关键1：音频写入线程必须是 URGENT_AUDIO 优先级，否则会被系统调度抢占。
        android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_URGENT_AUDIO)
        if (gen != sessionGen || !isRunning) return

        val minBuf = AudioTrack.getMinBufferSize(
            SAMPLE_RATE, AudioFormat.CHANNEL_OUT_STEREO, AudioFormat.ENCODING_PCM_16BIT
        )
        // 缓冲容量大 ≠ 延迟高；延迟取决于队列里实际堆了多少没播的帧。
        // 给足容量防止写入溢出，但下面的写入循环按播放头节流，
        // 只让 AudioTrack 队列里保留约 TARGET_TRACK_MS 的未播数据。
        val bufSize = maxOf(minBuf, BYTES_PER_MS * 40)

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

        // 管线基础延迟：由 AudioTrack 自己报告（getLatency 是系统隐藏接口，用反射取）
        val reported = try {
            val m = AudioTrack::class.java.getMethod("getLatency")
            (m.invoke(track) as Int).coerceAtLeast(0)
        } catch (_: Throwable) { 0 }
        baseMs = if (reported > 0) reported else BASE_LATENCY_FALLBACK_MS
        Log.i(TAG, "AudioTrack created buf=${bufSize}B latency=${baseMs}ms minBuf=${minBuf}B")

        // 起播预缓冲：等解码后的 PCM 在抖动环里攒到 PRELOAD_MS 再开播
        val preloadBytes = BYTES_PER_MS * PRELOAD_MS
        val preloadDeadline = System.currentTimeMillis() + 3000
        while (playing.get() && ring.available < preloadBytes) {
            if (gen != sessionGen || System.currentTimeMillis() > preloadDeadline) break
            Thread.sleep(2)
        }
        if (gen != sessionGen || !isRunning) {
            try { track.release() } catch (_: Exception) {}
            audioTrack = null
            return
        }

        track.play()
        playing.set(true)

        val chunk = ByteArray(BYTES_PER_MS * MAX_WRITE_MS)
        val silence = ByteArray(chunk.size)
        var emptyCount = 0
        var starving = false

        val highWaterBytes = BYTES_PER_MS * HIGH_WATER_MS
        val targetFrames = SAMPLE_RATE.toLong() * TARGET_TRACK_MS / 1000
        val maxFrames = SAMPLE_RATE.toLong() * MAX_TRACK_MS / 1000
        val chunkFrames = SAMPLE_RATE.toLong() * WRITE_CHUNK_MS / 1000
        val lowWaterFrames = targetFrames - chunkFrames

        // 两个计数都是「自 play() 起的累计帧数」，相减 = 已写入但还没播的帧
        var writtenFrames = 0L
        var head = 0L
        var underrunLogged = hwUnderruns
        // 用 AudioTimestamp 的 frameTime 校准的「真实待播毫秒数」：
        //   head - framePosition = 系统已写进 HAL、还没出声的帧（AudioFlinger 公开的剩余量）
        //   now - nanoTime      = 那一帧还要多久才播到扬声器（AudioFlinger 的管线延迟）
        // 两者相加才是「这一帧从进入 AudioTrack 到出声前要等多久」。
        // 平台 getLatency() 报 128ms 与 AudioFlinger 轨道表 28~35ms 互相矛盾，实测以时间戳为准。
        var tsEstMs = 0
        var tsValidUntil = 0L
        var lastTsRead = 0L

        try {
            while (playing.get() && gen == sessionGen && isRunning) {
                // ── 1. 时钟漂移抵消：抖动环超水位就逐帧丢最旧的一帧 ──
                //    （PC 声卡通常比手机 DAC 快 0.03~0.06%，数据会慢慢堆积）
                var avail = ring.available
                if (avail > highWaterBytes) {
                    ring.dropOldest(BYTES_PER_FRAME)
                    driftDrops++
                    avail = ring.available
                }

                // ── 2. 读播放头，算 AudioTrack 里还压着多少帧 ──
                head = track.playbackHeadPosition.toLong() and 0xFFFFFFFFL
                // 播放头是 32 位计数，约 24.8 小时回绕一次；差值按 2^32 取模避免回绕后卡死
                val queued = (writtenFrames - head) and 0xFFFFFFFFL
                var wroteThisRound = false

                // ── 3. 滞回写入：队列降到低水位（TARGET-4ms）才补一块，一次最多写 WRITE_CHUNK_MS ──
                //    这样队列在约 10~14ms 之间锯齿波动，而不是一直顶满 160ms 缓冲。
                if (queued <= lowWaterFrames && avail >= BYTES_PER_FRAME) {
                    val want = minOf(chunkFrames, (avail / BYTES_PER_FRAME).toLong()).toInt()
                    val n = ring.read(chunk, 0, want * BYTES_PER_FRAME)
                    val aligned = (n / BYTES_PER_FRAME) * BYTES_PER_FRAME
                    if (aligned > 0) {
                        val g = volumeScale
                        if (g != 1.0f) applyVolume(chunk, aligned, g)
                        val got = track.write(chunk, 0, aligned)
                        if (got > 0) {
                            writtenFrames += got / BYTES_PER_FRAME
                            emptyCount = 0
                            starving = false
                            wroteThisRound = true
                        }
                    }
                }

                // ── 4. 实时刷新显示用的水位 ──
                head = track.playbackHeadPosition.toLong() and 0xFFFFFFFFL
                val q = ((writtenFrames - head) and 0xFFFFFFFFL)
                val nowNs = System.nanoTime()
                if (nowNs - lastTsRead > 200_000_000L) {
                    lastTsRead = nowNs
                    try {
                        val ts = AudioTimestamp()
                        if (track.getTimestamp(ts)) {
                            // 系统给了帧计数和纳秒时刻：前者看队列里还剩多少帧没提交给 DAC，
                            // 后者看已提交的那一帧还有多久才被 DAC 播出来
                            val lagFrames = ((head - ts.framePosition).toLong()) and 0xFFFFFFFFL
                            val lagMs = (lagFrames / 48.0)
                            val aheadMs = (ts.nanoTime - nowNs) / 1_000_000.0
                            val est = lagMs + aheadMs.coerceIn(0.0, 200.0)
                            tsEstMs = est.toInt().coerceIn(0, 250)
                            tsValidUntil = nowNs + 500_000_000L
                        }
                    } catch (_: Throwable) {}
                }
                queuedMs = if (nowNs < tsValidUntil) tsEstMs else (q / 48L).toInt().coerceIn(0, 500)

                // ── 5. 断流判定：队列已见底且抖动环也没数据 ──
                if (q <= 48 && ring.available < BYTES_PER_MS) {
                    emptyCount++
                } else {
                    emptyCount = 0
                }
                // 约 100ms 没东西可播（emptyCount 每轮隔 1ms）= 真欠载，记一次并补静音防爆音
                if (emptyCount > 100 && q == 0L) {
                    if (ring.available < BYTES_PER_MS) {
                        if (!starving) { starving = true; underruns++ }
                        track.write(silence, 0, silence.size)
                        writtenFrames += silence.size / BYTES_PER_FRAME
                        emptyCount = 0
                        continue
                    }
                }

                // ── 6. 硬件欠载计数 ──
                try {
                    val hu = track.underrunCount.toLong()
                    if (hu > underrunLogged) { hwUnderruns = hu; underrunLogged = hu }
                } catch (_: Exception) {}

                // 本轮写了数据就立刻再看还能不能写；没写就睡 1ms 等下一批 / 播放头前进
                if (!wroteThisRound) Thread.sleep(1)
            }
        } catch (e: Exception) {
            Log.e(TAG, "playLoop error", e)
        } finally {
            try { queuedMs = 0 } catch (_: Exception) {}
            try { track.stop() } catch (_: Exception) {}
            try { track.release() } catch (_: Exception) {}
            if (gen == sessionGen) {
                audioTrack = null
                playing.set(false)
            }
        }
    }

    /**
     * 浮点音量缩放 + TPDF 抖动，避免低音量时的整数截断失真。
     * 以前 (short)(样本 × 0.04) 直接截断，量化台阶被放大 25 倍。
     */
    private fun applyVolume(data: ByteArray, len: Int, s: Float) {
        var i = 0
        var rnd = ditherState
        while (i + 1 < len) {
            val v = ((data[i].toInt() and 0xFF) or (data[i + 1].toInt() shl 8)).toShort().toInt()
            rnd = rnd * 1664525 + 1013904223
            val d1 = ((rnd ushr 16) and 0x7FFF) / 32768f
            rnd = rnd * 1664525 + 1013904223
            val d2 = ((rnd ushr 16) and 0x7FFF) / 32768f
            val out = kotlin.math.round(v * s + (d1 - d2)).toInt().coerceIn(-32768, 32767).toShort()
            data[i] = (out.toInt() and 0xFF).toByte()
            data[i + 1] = ((out.toInt() shr 8) and 0xFF).toByte()
            i += 2
        }
        ditherState = rnd
    }

    private fun connectLoop(url: String, gen: Long) {
        // 每次连接使用独立的代号的回调终结：
        // 旧会话的连接断开/回调不再影响新会话的状态（connected/计数器）。
        var activeWs: WebSocket? = null
        var activeClient: OkHttpClient? = null
        fun live() = isRunning && gen == sessionGen
        // 协商 Opus：旧版 PC 不认识 codec 参数，仍会按 PCM 发（hello 里会写明），
        // 这里只有收到 hello codec=opus 才会真的启用解码器。
        val target = if (url.contains("codec=")) url
                     else if (url.contains("?")) "$url&codec=opus"
                     else "$url?codec=opus"
        val client = OkHttpClient.Builder()
            .readTimeout(0, TimeUnit.MILLISECONDS)
            .retryOnConnectionFailure(true)
            .build()

        while (live()) {
            try {
                UpdateNotification("正在连接 $target")
                val req = Request.Builder().url(target).build()
                var myWs: WebSocket? = null
                val connectedLatch = java.util.concurrent.CountDownLatch(1)

                client.newWebSocket(req, object : WebSocketListener() {
                    override fun onOpen(ws: WebSocket, response: Response) {
                        if (!live() || sessionGen != gen) {
                            // 会话已被停止或切换：立刻关掉这条连接，绝不让它再写任何数据
                            try { ws.close(1000, "stale") } catch (_: Exception) {}
                            connectedLatch.countDown()
                            return
                        }
                        connected = true
                        webSocket = ws
                        activeWs = ws
                        UpdateNotification("已连接 · 正在播放")
                        Log.i(TAG, "ws connected")
                        connectedLatch.countDown()
                    }

                    override fun onMessage(ws: WebSocket, bytes: ByteString) {
                        if (!live() || sessionGen != gen) return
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
                        if (!live() || sessionGen != gen) return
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
                        if (gen != sessionGen) { connectedLatch.countDown(); return }
                        connected = false
                        disconnects++
                        Log.w(TAG, "ws failure: ${t.message}")
                        UpdateNotification("连接断开，重试中…")
                        connectedLatch.countDown()
                    }

                    override fun onClosed(ws: WebSocket, code: Int, reason: String) {
                        if (gen != sessionGen) return
                        connected = false
                        Log.i(TAG, "ws closed: $code")
                    }
                })

                // 等 onOpen 或 onFailure 回来（最多 10 秒）
                if (!connectedLatch.await(10, TimeUnit.SECONDS)) {
                    Log.w(TAG, "连接超时")
                }
                if (!live() || sessionGen != gen) {
                    try { activeWs?.close(1000, "stale") } catch (_: Exception) {}
                    try { client.dispatcher.executorService.shutdown() } catch (_: Exception) {}
                    return
                }

                // 阻塞直到连接断开
                while (live() && connected) Thread.sleep(100)

                // 会话结束：主动关闭这条连接的 socket，确保服务端尽快看到断开
                try { activeWs?.close(1000, "bye") } catch (_: Exception) {}
                activeWs = null

                if (!live()) return
                Thread.sleep(800)   // 重连间隔

            } catch (e: Exception) {
                if (gen != sessionGen) return
                Log.e(TAG, "connectLoop error", e)
                connected = false
                if (live()) Thread.sleep(1000)
            }
        }
    }

    private fun stopPlayback() {
        sessionGen++             // 作废所有旧回调 / 旧线程
        isRunning = false
        playing.set(false)
        try { webSocket?.cancel() } catch (_: Exception) {}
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
