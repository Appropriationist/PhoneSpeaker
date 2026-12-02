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

    public PcmRing(int capacityBytes) => _buf = new byte[capacityBytes];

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

    public void Clear() { lock (_sync) _read = _write = _count = 0; }
}
