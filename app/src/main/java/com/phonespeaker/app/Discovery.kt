package com.phonespeaker.app

import android.util.Log
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.SocketTimeoutException
import java.util.concurrent.atomic.AtomicBoolean

/**
 * 监听 PC 端的 UDP 广播，自动发现局域网里的「手机音响」服务。
 *
 * PC 每秒广播：PHONESPEAKER_V1|端口|主机名|系统版本
 * 手机收到后解析出 IP 和端口，用户点一下就能连，不用手输。
 */
object Discovery {

    private const val TAG = "PhoneSpeaker"
    const val BEACON_PORT = 47800
    private const val MAGIC = "PHONESPEAKER_V1"

    data class FoundPC(
        val host: String,
        val port: Int,
        val name: String,
        val linkType: String = "",   // 有线 / 无线 / USB 网络共享
        val bestIp: String = ""
    ) {
        /** 仅用于标识这台/这个通道（不含编码参数），保存候选时用它 */
        val url: String get() = "ws://$host:$port/ws"

        /**
         * 实际连接用地址：
         *  - USB 通道带宽充裕 → 显式要 PCM（不经 Opus 有损压缩，48kHz/16bit 立体声）
         *  - WiFi 通道 → 显式要 Opus（约 1/12 流量）
         * 旧版电脑端不认识 codec=pcm 时本来就发 PCM；认识 opus 才发 Opus，向后兼容。
         */
        val streamUrl: String
            get() = url + if (isUsb) "?codec=pcm" else "?codec=opus"

        /** 列表里显示的文字 */
        val display: String
            get() {
                val tag = if (linkType.isNotEmpty()) " · $linkType" else ""
                return "$name$tag\n$host:$port"
            }

        /** 这个地址是否走 USB 通道（报文里 type 与 IP 配套，代表它所在的网卡） */
        val isUsb: Boolean get() = linkType.contains("USB")
    }

    private val running = AtomicBoolean(false)
    private var socket: DatagramSocket? = null
    private var thread: Thread? = null

    /** 发现结果回调（在主线程外，调用方自己切线程） */
    @Volatile var onFound: ((List<FoundPC>) -> Unit)? = null

    private val found = LinkedHashMap<String, FoundPC>()
    private val lock = Any()

    fun start() {
        if (running.getAndSet(true)) return
        // 清掉上一次残留的 socket / thread，保证可以重复 start
        try { socket?.close() } catch (_: Exception) {}
        socket = null
        thread = null

        thread = Thread({
            try {
                val sock = DatagramSocket(null)
                sock.reuseAddress = true
                sock.bind(InetSocketAddress(BEACON_PORT))
                sock.soTimeout = 1000
                socket = sock

                val buf = ByteArray(512)
                var lastSweep = System.currentTimeMillis()

                while (running.get()) {
                    try {
                        val pkt = DatagramPacket(buf, buf.size)
                        sock.receive(pkt)

                        val text = String(pkt.data, 0, pkt.length, Charsets.UTF_8)
                        val parts = text.split("|")
                        if (parts.size < 4 || parts[0] != MAGIC) continue

                        val port = parts[1].toIntOrNull() ?: continue
                        val name = parts[2]
                        // 新版本多了两个字段：连接方式、最佳 IP
                        val linkType = parts.getOrNull(4) ?: ""
                        val bestIp = parts.getOrNull(5) ?: ""
                        val host = pkt.address.hostAddress ?: continue

                        val pc = FoundPC(host, port, name, linkType, bestIp)
                        Log.i(TAG, "收到广播: $host:$port ($name) [$linkType]")
                        var changed = false
                        synchronized(lock) {
                            val key = "$host:$port"
                            if (found[key] != pc) {
                                found[key] = pc
                                changed = true
                            }
                        }
                        if (changed) notifyListeners()

                    } catch (_: SocketTimeoutException) {
                        // 每秒清理一次超时的（超过 5 秒没广播视为离线）
                        val now = System.currentTimeMillis()
                        if (now - lastSweep > 5000) {
                            lastSweep = now
                            sweep()
                        }
                    } catch (e: Exception) {
                        if (!running.get()) break
                    }
                }
            } catch (e: Exception) {
                Log.e(TAG, "discovery bind failed", e)
            } finally {
                try { socket?.close() } catch (_: Exception) {}
                socket = null
                Log.i(TAG, "discovery stopped")
            }
        }, "Discovery").apply {
            isDaemon = true
            start()
        }
    }

    private var lastSeen = HashMap<String, Long>()

    private fun sweep() {
        val now = System.currentTimeMillis()
        var changed = false
        synchronized(lock) {
            val it = found.entries.iterator()
            while (it.hasNext()) {
                val e = it.next()
                val t = lastSeen[e.key] ?: 0
                if (now - t > 6000) {
                    it.remove()
                    lastSeen.remove(e.key)
                    changed = true
                }
            }
        }
        if (changed) notifyListeners()
    }

    private fun notifyListeners() {
        val snapshot = sortedSnapshot()
        try { onFound?.invoke(snapshot) } catch (_: Exception) {}
    }

    /** USB 通道排最前，其余保持发现顺序；自动连接和「开始」按钮都用这个顺序。 */
    private fun sortedSnapshot(): List<FoundPC> = synchronized(lock) {
        found.values.sortedBy { if (it.isUsb) 0 else 1 }
    }

    /** 主动探测：向广播地址发一个空包，催促 PC 立即回广播 */
    fun poke() {
        try {
            val sock = socket ?: return
            val payload = "PHONESPEAKER_DISCOVER".toByteArray()
            sock.broadcast = true
            sock.send(DatagramPacket(payload, payload.size,
                InetAddress.getByName("255.255.255.255"), BEACON_PORT))
        } catch (_: Exception) {}
    }

    fun stop() {
        running.set(false)
        try { socket?.close() } catch (_: Exception) {}
        socket = null
        try { thread?.join(500) } catch (_: Exception) {}
        thread = null
        synchronized(lock) { found.clear(); lastSeen.clear() }
        // 允许下次 start 重新绑定
    }

    fun current(): List<FoundPC> = sortedSnapshot()
}
