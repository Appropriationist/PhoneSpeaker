// Opus 解码 JNI 桥：给手机端把 PC 发来的 Opus 包解回 PCM。
// 只做解码（手机只听不发），编码在 PC 端用 Concentus 做。
#include <jni.h>
#include <android/log.h>
#include <opus.h>
#include <cstring>
#include <cstdlib>

#define TAG "PhoneSpeakerOpus"
#define LOGI(...) __android_log_print(ANDROID_LOG_INFO, TAG, __VA_ARGS__)
#define LOGE(...) __android_log_print(ANDROID_LOG_ERROR, TAG, __VA_ARGS__)

// 单包最大解码帧数（每声道）：60ms @ 48k。当前协议是 10ms 一包，留 6 倍余量。
static const int MAX_FRAMES = 2880;

extern "C" {

JNIEXPORT jlong JNICALL
Java_com_phonespeaker_app_OpusDecoder_nativeCreate(JNIEnv *env, jclass, jint sampleRate, jint channels) {
    int err = 0;
    OpusDecoder *dec = opus_decoder_create(sampleRate, channels, &err);
    if (err != OPUS_OK || dec == nullptr) {
        LOGE("opus_decoder_create failed: %d", err);
        return 0;
    }
    LOGI("decoder created sr=%d ch=%d", sampleRate, channels);
    return reinterpret_cast<jlong>(dec);
}

JNIEXPORT void JNICALL
Java_com_phonespeaker_app_OpusDecoder_nativeDestroy(JNIEnv *env, jclass, jlong handle) {
    if (handle != 0) opus_decoder_destroy(reinterpret_cast<OpusDecoder *>(handle));
}

// 解一包 Opus 并直接输出 16bit 小端交织 PCM。
// 返回解码出的「每声道帧数」，<0 表示 Opus 错误码。
JNIEXPORT jint JNICALL
Java_com_phonespeaker_app_OpusDecoder_nativeDecode(JNIEnv *env, jclass, jlong handle,
                                                   jbyteArray pkt, jint pktLen,
                                                   jbyteArray out) {
    if (handle == 0) return -1;
    auto *dec = reinterpret_cast<OpusDecoder *>(handle);

    jbyte *in = nullptr;
    if (pktLen > 0) {
        in = env->GetByteArrayElements(pkt, nullptr);
        if (in == nullptr) return -2;
    }

    opus_int16 pcm[MAX_FRAMES * 2];
    int n = opus_decode(dec, reinterpret_cast<const unsigned char *>(in), pktLen,
                        pcm, MAX_FRAMES, 0);

    if (in != nullptr) env->ReleaseByteArrayElements(pkt, in, JNI_ABORT);

    if (n < 0) return n;

    jbyte *o = env->GetByteArrayElements(out, nullptr);
    if (o == nullptr) return -2;
    // opus 输出的是原生小端 int16，直接按字节拷出去即可。
    const int bytes = n * 2 * (int) sizeof(opus_int16);
    if (bytes > env->GetArrayLength(out)) {
        env->ReleaseByteArrayElements(out, o, JNI_ABORT);
        return -3;
    }
    memcpy(o, pcm, (size_t) bytes);
    env->ReleaseByteArrayElements(out, o, 0);
    return n;
}

} // extern "C"
