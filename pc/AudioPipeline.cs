using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PhoneSpeaker;

/// <summary>
/// 用底层 AudioClient 直接做 loopback 抓取，绕开 NAudio 的 WasapiLoopbackCapture。
///
/// 为什么：WasapiLoopbackCapture 走事件回调，被固定成 50ms 一块（实测）。
/// 而 AudioClient 轮询只有 10ms 周期，延迟直接砍掉 40ms。
/// </summary>
internal sealed class AudioPipeline : IDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int BytesPerFrame = Channels * 2;
    public const int BytesPerMs = SampleRate * BytesPerFrame / 1000; // 192 B/ms

    private readonly PcmRing _ring = new(BytesPerMs * 60);
    private readonly object _sync = new();

    private Thread? _captureThread;
    private volatile bool _stop;
    private string _deviceId = "";
    private bool _pinned;

    public string DeviceName { get; private set; } = "(未启动)";
    public bool Running { get; private set; }
    public long BytesCaptured;
    public long Overflows => _ring.Overflows;
    public PcmRing Ring => _ring;

    /// <summary>实测回调间隔（毫秒），用于诊断。</summary>
    public double LastIntervalMs;
    public long CallbackCount;

    /// <summary>当前自动增益（1.0 = 无衰减，0.25 = -12dB）。</summary>
    public volatile float CurrentGain = 1f;

    /// <summary>
    /// 找不到任何可用的播放设备时抛这个，调用方据此给出可操作的提示，
    /// 而不是把 COM 的原始异常直接甩给用户。
    /// </summary>
    public sealed class NoAudioDeviceException : Exception
    {
        public IReadOnlyList<string> Devices { get; }

        public NoAudioDeviceException(string message, IReadOnlyList<string> devices)
            : base(message)
        {
            Devices = devices;
        }
    }

    public void Start()
    {
        lock (_sync)
        {
            StopNoLock();

            // 先把所有 Render 设备列出来，没有就直接给明确原因。
            // 之前这里直接调 GetDefaultAudioEndpoint，设备全被禁用时会抛
            // COMException（0x80070490 找不到元素），用户完全看不懂。
            IReadOnlyList<string> available;
            try
            {
                available = ListDevices();
            }
            catch (Exception ex)
            {
                throw new NoAudioDeviceException(
                    "无法枚举音频设备，音频服务可能没在运行。", Array.Empty<string>());
            }

            if (available.Count == 0)
            {
                throw new NoAudioDeviceException(
                    "没有找到可用的播放设备。", available);
            }

            MMDevice dev;
            try
            {
                using var en = new MMDeviceEnumerator();
                dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            }
            catch (Exception)
            {
                // 有设备但取不到默认设备（默认设备被禁用/未设置）：
                // 直接拿第一个可用的顶上，不让程序起不来。
                using var en = new MMDeviceEnumerator();
                var first = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                               .FirstOrDefault();
                if (first == null)
                    throw new NoAudioDeviceException("没有找到可用的播放设备。", available);

                StartCoreNoLock(first.ID, first.FriendlyName);
                _pinned = false;
                return;
            }

            StartCoreNoLock(dev.ID, dev.FriendlyName);
            _pinned = false;
        }
    }

    public void StartPinned(string nameFragment, Action<string>? log = null)
    {
        lock (_sync)
        {
            StopNoLock();
            using var en = new MMDeviceEnumerator();
            var all = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();

            if (all.Count == 0)
                throw new NoAudioDeviceException("没有找到可用的播放设备。", Array.Empty<string>());

            var hit = all.FirstOrDefault(d =>
                d.FriendlyName.Contains(nameFragment, StringComparison.OrdinalIgnoreCase));

            if (hit == null)
            {
                log?.Invoke($"没找到 \"{nameFragment}\"，回退到 {all[0].FriendlyName}");
                StartCoreNoLock(all[0].ID, all[0].FriendlyName);
                _pinned = false;
                return;
            }

            log?.Invoke("指定输出设备: " + hit.FriendlyName);
            StartCoreNoLock(hit.ID, hit.FriendlyName);
            _pinned = true;
        }
    }

    public static IReadOnlyList<string> ListDevices()
    {
        using var en = new MMDeviceEnumerator();
        return en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                 .Select(d => d.FriendlyName).ToList();
    }

    private void StartCoreNoLock(string deviceId, string friendlyName)
    {
        _deviceId = deviceId;
        DeviceName = friendlyName;
        _stop = false;

        var t = new Thread(() => CaptureLoop(deviceId, friendlyName))
        {
            IsBackground = true,
            Priority = ThreadPriority.Highest,
            Name = "AudioCapture"
        };
        _captureThread = t;
        t.Start();
        Running = true;
    }

    /// <summary>核心：用 AudioClient 轮询，10ms 一块。</summary>
    private void CaptureLoop(string deviceId, string friendlyName)
    {
        var conv = new Converter();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long lastCallbackMs = 0;

        // 轮询间隔固定 5ms，不再自适应放宽。
        // 之前为了省 CPU 会在空闲时放宽到 9ms，但声卡是 10ms 一块，
        // 9ms 的间隔正好可能错过块边界，表现为几十毫秒的空洞 —— 听感就是卡顿。
        // 5ms 保证每个 10ms 块最多等 5ms 就能取到，不会漏块。
        const int PollMs = 5;

        while (!_stop)
        {
            try
            {
                using var en = new MMDeviceEnumerator();
                MMDevice dev;
                try { dev = en.GetDevice(deviceId); }
                catch { dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); }

                var client = dev.AudioClient;
                var mixFormat = client.MixFormat;

                // 用最小周期初始化（3ms），实测回调仍是 10ms 但更稳
                long duration = Math.Max(client.MinimumDevicePeriod * 3, client.DefaultDevicePeriod);
                var flags = AudioClientStreamFlags.Loopback | AudioClientStreamFlags.NoPersist;

                client.Initialize(AudioClientShareMode.Shared, flags,
                    duration, duration, mixFormat, Guid.Empty);

                var capture = client.AudioCaptureClient;
                conv.Configure(mixFormat);

                client.Start();
                sw.Restart();
                lastCallbackMs = 0;

                while (!_stop)
                {
                    int packetSize = capture.GetNextPacketSize();
                    if (packetSize == 0)
                    {
                        Thread.Sleep(PollMs);
                        continue;
                    }

                    while (packetSize > 0)
                    {
                        IntPtr ptr = capture.GetBuffer(out int frames,
                            out AudioClientBufferFlags cflags, out long devPos, out long qpcPos);

                        if (frames > 0 && (cflags & AudioClientBufferFlags.Silent) == 0 && ptr != IntPtr.Zero)
                        {
                            int n = conv.Process(ptr, frames);
                            if (n > 0)
                            {
                                _ring.Write(conv.Output, 0, n);
                                Interlocked.Add(ref BytesCaptured, n);
                                // 把 AGC 增益暴露出去，界面上能看到是否在压缩
                                CurrentGain = conv.CurrentGain;
                            }
                        }

                        capture.ReleaseBuffer(frames);
                        packetSize = capture.GetNextPacketSize();
                    }

                    Interlocked.Increment(ref CallbackCount);
                    long now = sw.ElapsedMilliseconds;
                    if (lastCallbackMs > 0)
                        LastIntervalMs = now - lastCallbackMs;
                    lastCallbackMs = now;
                }

                client.Stop();
                client.Dispose();
            }
            catch (Exception)
            {
                // 设备被拔 / 切换：稍等重建
                Thread.Sleep(500);
                if (_stop) break;
            }
        }
    }

    public void Watch(Action<string>? log = null)
    {
        try
        {
            if (!Running || _captureThread == null || !_captureThread.IsAlive)
            {
                log?.Invoke("抓取线程已退出，重建");
                if (_pinned) StartPinned(DeviceName, log); else Start();
                return;
            }

            if (_pinned) return;

            using var en = new MMDeviceEnumerator();
            var dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (!string.IsNullOrEmpty(_deviceId) && dev.ID != _deviceId)
            {
                log?.Invoke($"默认输出设备变更 -> {dev.FriendlyName}，重建");
                Start();
            }
        }
        catch (Exception ex)
        {
            log?.Invoke("Watch 异常: " + ex.Message);
        }
    }

    private void StopNoLock()
    {
        _stop = true;
        try { _captureThread?.Join(1500); } catch { }
        _captureThread = null;
        Running = false;
        _ring.Clear();
        BytesCaptured = 0;
        CallbackCount = 0;
    }

    public void Stop() { lock (_sync) StopNoLock(); }
    public void Dispose() => Stop();

    /// <summary>任意格式 → 48k/16bit/立体声中转。</summary>
    private sealed class Converter
    {
        private int _srcRate = 48000;
        private int _srcCh = 2;
        private int _srcBytes = 4;
        private bool _isFloat = true;

        private float[] _tmp = new float[8192];
        private float[] _stereo = new float[8192];
        private float[] _resampled = new float[8192];
        private readonly byte[] _out = new byte[BytesPerMs * 100];
        private double _pos;

        public byte[] Output => _out;

        public void Configure(WaveFormat fmt)
        {
            _srcRate = fmt.SampleRate;
            _srcCh = fmt.Channels;
            _srcBytes = Math.Max(1, fmt.BitsPerSample / 8);

            // 关键：WAVE_FORMAT_EXTENSIBLE 的 Encoding 是 Extensible，不是 IeeeFloat。
            // 必须看 SubFormat，否则会把 32bit 浮点当整数读，直接炸音。
            if (fmt.Encoding == WaveFormatEncoding.IeeeFloat)
            {
                _isFloat = true;
            }
            else if (fmt is WaveFormatExtensible wfe)
            {
                _isFloat = wfe.SubFormat == NAudio.MediaFoundation.AudioSubtypes.MFAudioFormat_Float;
            }
            else
            {
                _isFloat = false;
            }

            _pos = 0;
        }

        public unsafe int Process(IntPtr ptr, int frames)
        {
            int frameSize = _srcBytes * _srcCh;
            int bytes = frames * frameSize;
            if (bytes <= 0) return 0;

            int need = frames * _srcCh;
            if (_tmp.Length < need) _tmp = new float[need];
            Decode(ptr, frames, _tmp);

            if (_stereo.Length < frames * 2) _stereo = new float[frames * 2];
            Downmix(_tmp, frames, _stereo);

            float[] src;
            int srcFrames;
            if (_srcRate == SampleRate)
            {
                src = _stereo;
                srcFrames = frames;
            }
            else
            {
                srcFrames = Resample(_stereo, frames);
                src = _resampled;
            }

            int n = srcFrames * BytesPerFrame;
            if (n > _out.Length)
            {
                srcFrames = _out.Length / BytesPerFrame;
                n = srcFrames * BytesPerFrame;
            }

            // ── 削波保护 ──
            // kX 的 SPDIF/AC3 路径会额外放大信号（实测 +8~9dB），
            // 峰值经常冲到 1.2~1.4，直接截断会产生硬削波失真。
            //
            // 只在真的要爆的时候才压：平时完全不碰信号，保住音量和响度。
            //   1. 不做事前衰减（之前 -3dB 叠加 5% 音量导致几乎没声音）
            //   2. 峰值超过 0.95 才启动 AGC
            //   3. AGC 最深只压到 0.5（-6dB），再低就是音量事故而不是保护
            const float ceiling = 0.95f;
            const float floorGain = 0.5f;

            float blockPeak = 0f;
            for (int i = 0; i < srcFrames * 2; i++)
            {
                float a = Math.Abs(src[i]);
                if (a > blockPeak) blockPeak = a;
            }

            if (blockPeak > ceiling)
            {
                float targetGain = ceiling / blockPeak;
                if (targetGain < _agc) _agc = targetGain;
            }
            else
            {
                // 恢复慢一点，避免音量忽大忽小
                if (_agc < 1f) _agc = MathF.Min(1f, _agc * 1.002f);
            }

            if (_agc < floorGain) _agc = floorGain;

            float totalGain = _agc;

            for (int i = 0; i < srcFrames * 2; i++)
            {
                float v = src[i] * totalGain;
                if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                short s = (short)(v * 32767f);
                _out[i * 2] = (byte)(s & 0xFF);
                _out[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
            }
            return n;
        }

        // 自动增益（1.0 = 不衰减）
        private float _agc = 1f;

        /// <summary>当前总增益，供诊断显示。</summary>
        public float CurrentGain => _agc;

        private unsafe void Decode(IntPtr ptr, int frames, float[] dst)
        {
            int n = frames * _srcCh;
            byte* p = (byte*)ptr;

            if (_isFloat && _srcBytes == 4)
            {
                fixed (float* d = dst)
                    Buffer.MemoryCopy(p, d, n * 4, n * 4);
            }
            else if (!_isFloat && _srcBytes == 2)
            {
                short* s = (short*)p;
                for (int i = 0; i < n; i++) dst[i] = s[i] / 32768f;
            }
            else if (_srcBytes == 4)
            {
                int* v = (int*)p;
                for (int i = 0; i < n; i++) dst[i] = v[i] / 2147483648f;
            }
            else if (_srcBytes == 3)
            {
                for (int i = 0; i < n; i++)
                {
                    int val = p[i * 3] << 8 | p[i * 3 + 1] << 16 | p[i * 3 + 2] << 24;
                    dst[i] = val / 2147483648f;
                }
            }
            else
            {
                Array.Clear(dst, 0, n);
            }
        }

        private void Downmix(float[] src, int frames, float[] dst)
        {
            if (_srcCh == 2) { Array.Copy(src, dst, frames * 2); return; }
            if (_srcCh == 1)
            {
                for (int i = 0; i < frames; i++) dst[i * 2] = dst[i * 2 + 1] = src[i];
                return;
            }

            for (int i = 0; i < frames; i++)
            {
                float l = 0, r = 0;
                int b = i * _srcCh;
                for (int c = 0; c < _srcCh; c++)
                {
                    float v = src[b + c];
                    switch (c)
                    {
                        case 0: l += v; break;
                        case 1: r += v; break;
                        case 2: l += v * 0.707f; r += v * 0.707f; break;
                        case 3: break;
                        case 4: l += v * 0.707f; break;
                        case 5: r += v * 0.707f; break;
                        default: l += v * 0.5f; r += v * 0.5f; break;
                    }
                }
                dst[i * 2] = Math.Clamp(l, -1f, 1f);
                dst[i * 2 + 1] = Math.Clamp(r, -1f, 1f);
            }
        }

        private int Resample(float[] src, int frames)
        {
            double ratio = (double)_srcRate / SampleRate;
            int outFrames = (int)Math.Floor((frames - 1 - _pos) / ratio) + 1;
            if (outFrames < 0) outFrames = 0;
            if (_resampled.Length < outFrames * 2)
                _resampled = new float[Math.Max(outFrames, 1024) * 2];

            double pos = _pos;
            int o = 0;
            while (true)
            {
                int idx = (int)Math.Floor(pos);
                double frac = pos - idx;
                int next = idx + 1;
                if (next >= frames) break;
                for (int ch = 0; ch < 2; ch++)
                {
                    float a = src[idx * 2 + ch];
                    float b = src[next * 2 + ch];
                    _resampled[o * 2 + ch] = (float)(a + (b - a) * frac);
                }
                o++;
                pos += ratio;
                if (o * 2 + 2 > _resampled.Length) break;
            }
            _pos = pos - frames;
            return o;
        }
    }
}
