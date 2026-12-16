package com.phonespeaker.app

/**
 * Opus 解码的 JNI 封装。
 *
 * 只做解码：PC 端用 Concentus 编码（128kbps VBR），手机端用 libopus 解码，
 * 再写进原来的 PcmRing。相比裸 PCM（48k/16bit/立体声 = 1.54 Mbps），
 * Opus 把带宽压到约 1/12。
 */
object OpusDecoder {

    init {
        System.loadLibrary("opus_jni")
    }

    /** 返回原生句柄，0 表示失败。 */
    @JvmStatic external fun nativeCreate(sampleRate: Int, channels: Int): Long

    @JvmStatic external fun nativeDestroy(handle: Long)

    /**
     * 解一包 Opus 到 16bit 小端交织 PCM。
     * @param out 输出缓冲，容量至少 120ms 的 PCM（4800 帧 × 声道 × 2 字节）
     * @return 每声道采样数；<0 为 Opus 错误码
     */
    @JvmStatic external fun nativeDecode(handle: Long, pkt: ByteArray, pktLen: Int, out: ByteArray): Int
}
