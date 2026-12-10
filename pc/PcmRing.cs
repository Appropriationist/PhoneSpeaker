namespace PhoneSpeaker;

/// <summary>
/// 定长字节环形缓冲，解耦 WASAPI 抓取线程和发送线程。
/// 写满时丢弃最旧的数据（宁可丢 20ms，也不要让延迟无限增长）。
/// </summary>
internal sealed class PcmRing
{
    private readonly byte[] _buf;
    private readonly object _sync = new();
    private int _read;
    private int _write;
    private int _count;

    // 数据到达信号。发送线程平时阻塞在这里，而不是每 2ms 醒来空转轮询。
    // 写入时置位，发送线程取走数据后自动复位。空闲时 CPU 占用接近 0。
    private readonly SemaphoreSlim _dataReady = new(0, 1);

    public PcmRing(int capacityBytes) => _buf = new byte[capacityBytes];

    /// <summary>等待有数据可读，最多等 timeoutMs。返回 true 表示可能已置位。</summary>
    public bool WaitForData(int timeoutMs) => _dataReady.Wait(timeoutMs);

    public int Capacity => _buf.Length;

    public int Available { get { lock (_sync) return _count; } }

    public long Overflows;

    public void Write(byte[] src, int offset, int len)
    {
        if (len <= 0) return;
        lock (_sync)
        {
            if (len >= _buf.Length)
            {
                offset += len - _buf.Length;
                len = _buf.Length;
                _read = _write = _count = 0;
            }

            int overflow = _count + len - _buf.Length;
            if (overflow > 0)
            {
                _read = (_read + overflow) % _buf.Length;
                _count -= overflow;
                Overflows++;
            }

            int first = Math.Min(len, _buf.Length - _write);
            Buffer.BlockCopy(src, offset, _buf, _write, first);
            if (len > first)
                Buffer.BlockCopy(src, offset + first, _buf, 0, len - first);

            _write = (_write + len) % _buf.Length;
            _count += len;
        }

        // 唤醒发送线程。已在 1 就说明它还没消费上一次的信号，不用重复置位。
        try { _dataReady.Release(); } catch (SemaphoreFullException) { }
    }

    public int Read(byte[] dst, int offset, int len)
    {
        lock (_sync)
        {
            int n = Math.Min(len, _count);
            if (n <= 0) return 0;
            int first = Math.Min(n, _buf.Length - _read);
            Buffer.BlockCopy(_buf, _read, dst, offset, first);
            if (n > first)
                Buffer.BlockCopy(_buf, 0, dst, offset + first, n - first);
            _read = (_read + n) % _buf.Length;
            _count -= n;
            return n;
        }
    }

    public void Clear()
    {
        lock (_sync) _read = _write = _count = 0;
        // 清空后不应再残留唤醒信号
        try { while (_dataReady.Wait(0)) { } } catch { }
    }
}
