using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PhoneSpeaker;

/// <summary>
/// 极简 HTTP + WebSocket 服务器。
/// 用 TcpListener 手写协议，避开 HttpListener 需要的 URL ACL / 管理员权限。
///   GET /            -> 手机端播放页
///   GET /worklet.js  -> AudioWorklet 抖动缓冲
///   GET /silent.mp4  -> 屏幕保活兜底视频
///   GET /health      -> 状态 JSON
///   GET /ws          -> WebSocket，持续推送裸 PCM（48k/16bit/立体声）
/// </summary>
internal sealed class AudioServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<Guid, Client> _clients = new();
    private readonly AudioPipeline _audio;
    private readonly byte[] _index, _worklet, _silent;
    private readonly string _label;
    private readonly int _port;

    private sealed class Client
    {
        public Guid Id;
        public WebSocket Socket = null!;
        public readonly SemaphoreSlim SendLock = new(1, 1);
        public long SentBytes;
        public string Remote = "";
    }

    public int Port => _port;
    public int ClientCount => _clients.Count;
    public long TotalSent;
    public bool IsFlowing => Interlocked.Read(ref _packetsRecent) > 10;

    // 手机端回传的播放缓冲延迟（毫秒），这才是真正的端到端延迟
    private volatile int _phoneLatencyMs;
    public int PhoneLatencyMs => _phoneLatencyMs;
    public DateTime LastLatencyUpdate = DateTime.MinValue;

    private long _packetsRecent;
    private volatile int _volume = 100;
    private volatile bool _muted;

    public int Volume => _volume;
    public bool Muted => _muted;

    // 诊断埋点
    public long SilenceFills;
    public long PacketsSent;
    public long ExcessDrops;
    private readonly List<int> _ringSamples = new(256);
    private readonly object _sampleLock = new();

    public AudioServer(int port, AudioPipeline audio, string label)
    {
        _port = port;
        _audio = audio;
        _label = label;
        _index = Load("web.index.html");
        _worklet = Load("web.worklet.js");
        _silent = Load("web.silent.mp4");

        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start();
    }

    private static byte[] Load(string name)
    {
        using var s = typeof(AudioServer).Assembly.GetManifestResourceStream(name)
                      ?? throw new InvalidOperationException("missing resource " + name);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    public (int min, int med, int p95, int max) RingStats()
    {
        lock (_sampleLock)
        {
            if (_ringSamples.Count == 0) return (0, 0, 0, 0);
            var s = _ringSamples.ToList();
            s.Sort();
            return (s[0], s[s.Count / 2], s[(int)(s.Count * 0.95)], s[^1]);
        }
    }

    public void SetVolume(int v)
    {
        _volume = Math.Clamp(v, 0, 200);
        UpdateGain();
    }

    public void SetMuted(bool m)
    {
        _muted = m;
        UpdateGain();
    }

    private void UpdateGain()
    {
        // 音量交给手机端 GainNode 处理，不改 PCM，保持位深精度
        double g = _muted ? 0 : _volume / 100.0;
        var msg = Encoding.UTF8.GetBytes(
            "{\"type\":\"gain\",\"value\":" + g.ToString("F3") + "}");
        foreach (var c in _clients.Values)
            _ = SafeSendAsync(c, msg, WebSocketMessageType.Text);
    }

    private BeaconBroadcaster? _beacon;

    public void Start()
    {
        _ = Task.Run(AcceptLoopAsync);
        _ = Task.Run(PumpLoopAsync);

        // 自动发现广播：手机不用输 IP
        try
        {
            _beacon = new BeaconBroadcaster(_port);
            _beacon.Start();
        }
        catch (Exception) { }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch (OperationCanceledException) { return; }
            catch (Exception) { await Task.Delay(50); continue; }

            tcp.NoDelay = true;
            _ = Task.Run(() => HandleAsync(tcp));
        }
    }

    private async Task HandleAsync(TcpClient tcp)
    {
        var remote = (tcp.Client.RemoteEndPoint as IPEndPoint)?.ToString() ?? "?";
        try
        {
            using (tcp)
            {
                var stream = tcp.GetStream();
                var (method, path, headers) = await ReadRequestAsync(stream);
                if (method == null) return;

                if (path.StartsWith("/ws"))
                {
                    await UpgradeAsync(stream, headers, remote);
                    return;
                }

                byte[] body;
                string type;
                if (path.StartsWith("/worklet.js"))
                {
                    body = _worklet;
                    type = "application/javascript; charset=utf-8";
                }
                else if (path.StartsWith("/silent.mp4"))
                {
                    body = _silent;
                    type = "video/mp4";
                }
                else if (path.StartsWith("/health"))
                {
                    var rs = RingStats();
                    body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        device = _audio.DeviceName,
                        clients = _clients.Count,
                        captured = Interlocked.Read(ref _audio.BytesCaptured),
                        overflows = _audio.Overflows,
                        sr = AudioPipeline.SampleRate,
                        ch = AudioPipeline.Channels,
                        silenceFills = Interlocked.Read(ref SilenceFills),
                        packetsSent = Interlocked.Read(ref PacketsSent),
                        excessDrops = Interlocked.Read(ref ExcessDrops),
                        ringMs = new { min = rs.min, med = rs.med, p95 = rs.p95, max = rs.max },
                        volume = _volume,
                        muted = _muted,
                        agc = Math.Round(_audio.CurrentGain, 3),
                        flowing = IsFlowing,
                        phoneLatencyMs = _phoneLatencyMs
                    }));
                    type = "application/json; charset=utf-8";
                }
                else
                {
                    var html = Encoding.UTF8.GetString(_index)
                        .Replace("__LABEL__", _label)
                        .Replace("__DEVICE__", WebUtility.HtmlEncode(_audio.DeviceName));
                    body = Encoding.UTF8.GetBytes(html);
                    type = "text/html; charset=utf-8";
                }

                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: " + type +
                    "\r\nContent-Length: " + body.Length +
                    "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n"));
                await stream.WriteAsync(body);
                await stream.FlushAsync();
            }
        }
        catch (Exception) { }
    }

    private static async Task<(string? method, string path, Dictionary<string, string> headers)>
        ReadRequestAsync(NetworkStream s)
    {
        var buf = new List<byte>(1024);
        var one = new byte[1];
        while (buf.Count < 16384)
        {
            int n = await s.ReadAsync(one.AsMemory());
            if (n == 0) return (null, "", new());
            buf.Add(one[0]);
            int c = buf.Count;
            if (c >= 4 && buf[c - 1] == '\n' && buf[c - 2] == '\r' && buf[c - 3] == '\n' && buf[c - 4] == '\r')
                break;
        }
        var lines = Encoding.UTF8.GetString(buf.ToArray()).Split("\r\n");
        var parts = lines[0].Split(' ');
        if (parts.Length < 2) return (null, "", new());

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int idx = lines[i].IndexOf(':');
            if (idx > 0) headers[lines[i][..idx].Trim()] = lines[i][(idx + 1)..].Trim();
        }
        return (parts[0], parts[1], headers);
    }

    private async Task UpgradeAsync(NetworkStream stream,
        Dictionary<string, string> headers, string remote)
    {
        if (!headers.TryGetValue("Sec-WebSocket-Key", out var key))
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\n\r\n"));
            return;
        }

        var accept = Convert.ToBase64String(SHA1.HashData(
            Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));

        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\nConnection: Upgrade\r\n" +
            "Sec-WebSocket-Accept: " + accept + "\r\n\r\n"));
        await stream.FlushAsync();

        var ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
        {
            IsServer = true,
            KeepAliveInterval = TimeSpan.FromSeconds(5)
        });

        var client = new Client { Id = Guid.NewGuid(), Socket = ws, Remote = remote };
        _clients[client.Id] = client;

        var hello = Encoding.UTF8.GetBytes(
            "{\"type\":\"hello\",\"sr\":" + AudioPipeline.SampleRate +
            ",\"ch\":" + AudioPipeline.Channels +
            ",\"bits\":16,\"label\":" + JsonSerializer.Serialize(_label) +
            ",\"device\":" + JsonSerializer.Serialize(_audio.DeviceName) + "}");
        await SafeSendAsync(client, hello, WebSocketMessageType.Text);

        // 新连接立刻同步当前音量/静音状态
        double g = _muted ? 0 : _volume / 100.0;
        await SafeSendAsync(client,
            Encoding.UTF8.GetBytes("{\"type\":\"gain\",\"value\":" + g.ToString("F3") + "}"),
            WebSocketMessageType.Text);

        var scratch = new byte[256];
        try
        {
            while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                var r = await ws.ReceiveAsync(scratch.AsMemory(), _cts.Token);
                if (r.MessageType == WebSocketMessageType.Close) break;

                // 手机端回传的延迟报告：{"type":"latency","value":23}
                if (r.MessageType == WebSocketMessageType.Text)
                {
                    try
                    {
                        var text = Encoding.UTF8.GetString(scratch, 0, r.Count);
                        var idx = text.IndexOf("\"latency\"", StringComparison.Ordinal);
                        if (idx >= 0)
                        {
                            var vIdx = text.IndexOf("\"value\"", idx, StringComparison.Ordinal);
                            if (vIdx >= 0)
                            {
                                var colon = text.IndexOf(':', vIdx);
                                var end = text.IndexOfAny(new[] { ',', '}' }, colon);
                                if (colon >= 0 && end > colon)
                                {
                                    if (int.TryParse(text.Substring(colon + 1, end - colon - 1).Trim(), out var ms))
                                    {
                                        _phoneLatencyMs = ms;
                                        LastLatencyUpdate = DateTime.UtcNow;
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception) { }
                }
            }
        }
        catch (Exception) { }
        finally
        {
            _clients.TryRemove(client.Id, out _);
            try { ws.Dispose(); } catch { }
        }
    }

    private async Task PumpLoopAsync()
    {
        // 声卡现在是 10ms 一块（用底层 AudioClient 抓的）。
        // 发送端跟着 10ms 节拍走，用高精度等待，避免抖动。
        const int PollMs = 2;
        const int MaxSendMs = 40;
        const int MaxBufferMs = 50;
        const int IdleGraceMs = 100;
        // 静音超过这么久就彻底停发。手机端 ring 空了会自己写本地静音，
        // 服务端一直灌静音包只会白占上行带宽（实测能跑到 20 Mbps）。
        const int IdleStopMs = 500;

        var pending = new byte[AudioPipeline.BytesPerMs * MaxSendMs];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long lastRealMs = 0;
        bool wasEmpty = true;
        // 已经补出去的静音时长。用来把补包限制在"实时速度"，
        // 绝不允许超前于真实经过的时间。
        long silenceSentMs = 0;

        try { _ = TimeBeginPeriod(1); } catch { }

        try
        {
            while (!_cts.IsCancellationRequested)
            {
                if (_clients.IsEmpty)
                {
                    wasEmpty = true;
                    _audio.Ring.Clear();
                    Thread.Sleep(20);
                    continue;
                }

                if (wasEmpty)
                {
                    _audio.Ring.Clear();
                    wasEmpty = false;
                    clock.Restart();
                    lastRealMs = 0;
                    silenceSentMs = 0;
                }

                int avail = _audio.Ring.Available;
                byte[] payload;

                if (avail >= AudioPipeline.BytesPerFrame)
                {
                    int want = Math.Min(avail, pending.Length);
                    int got = _audio.Ring.Read(pending, 0, want);
                    got = got / AudioPipeline.BytesPerFrame * AudioPipeline.BytesPerFrame;
                    if (got <= 0) { Thread.Sleep(PollMs); continue; }
                    payload = got == pending.Length ? pending : pending[..got];
                    lastRealMs = clock.ElapsedMilliseconds;
                    // 有真实音频了，静音补发计数归零
                    silenceSentMs = 0;
                }
                else
                {
                    long sinceLast = clock.ElapsedMilliseconds - lastRealMs;
                    if (sinceLast < IdleGraceMs)
                    {
                        // 事件驱动：等新数据到来，而不是每 2ms 醒来空转。
                        // 超时取 IdleGraceMs 剩余量，保证静音判定不会推迟。
                        _audio.Ring.WaitForData((int)Math.Max(1, IdleGraceMs - sinceLast));
                        continue;
                    }

                    // 静音太久：直接停发，让手机端自己静音。
                    // 手机 AudioService 的 playLoop 在 ring 空时会写本地静音，
                    // 所以停发不会导致爆音，也不会断连。
                    if (sinceLast > IdleStopMs)
                    {
                        // 长时间静音，阻塞等待新音频，彻底不占 CPU
                        _audio.Ring.WaitForData(1000);
                        continue;
                    }

                    // 补静音只能补"欠下的"时长，不能超前。
                    // 欠账 = 真实经过时间 - 已补静音时长，最多补 MaxSendMs。
                    long owed = sinceLast - silenceSentMs;
                    if (owed < 1) { Thread.Sleep(PollMs); continue; }

                    int fillMs = (int)Math.Min(MaxSendMs, owed);
                    int fillBytes = fillMs * AudioPipeline.BytesPerMs;
                    if (fillBytes > pending.Length) fillBytes = pending.Length;
                    fillBytes = fillBytes / AudioPipeline.BytesPerFrame * AudioPipeline.BytesPerFrame;
                    if (fillBytes <= 0) { Thread.Sleep(PollMs); continue; }

                    Array.Clear(pending, 0, fillBytes);
                    payload = fillBytes == pending.Length ? pending : pending[..fillBytes];
                    silenceSentMs += fillMs;
                    Interlocked.Increment(ref SilenceFills);
                }

                int availMs = _audio.Ring.Available / AudioPipeline.BytesPerMs;
                lock (_sampleLock)
                {
                    if (_ringSamples.Count < 8000) _ringSamples.Add(availMs);
                }
                Interlocked.Increment(ref PacketsSent);
                Interlocked.Add(ref _packetsRecent, 1);

                foreach (var c in _clients.Values)
                {
                    if (c.Socket.State != WebSocketState.Open) continue;
                    await SafeSendAsync(c, payload, WebSocketMessageType.Binary);
                    c.SentBytes += payload.Length;
                    Interlocked.Add(ref TotalSent, payload.Length);
                }

                int excess = _audio.Ring.Available - MaxBufferMs * AudioPipeline.BytesPerMs;
                if (excess > 0)
                {
                    Interlocked.Add(ref ExcessDrops, excess);
                    var trash = new byte[Math.Min(excess, 64 * 1024)];
                    while (excess > 0)
                    {
                        int d = _audio.Ring.Read(trash, 0, Math.Min(trash.Length, excess));
                        if (d <= 0) break;
                        excess -= d;
                    }
                }

                Thread.Sleep(PollMs);
            }
        }
        finally
        {
            try { _ = TimeEndPeriod(1); } catch { }
        }
    }

    private static async Task SafeSendAsync(Client c, byte[] data, WebSocketMessageType type)
    {
        if (!await c.SendLock.WaitAsync(500)) return;
        try
        {
            if (c.Socket.State == WebSocketState.Open)
                await c.Socket.SendAsync(data.AsMemory(), type, true, CancellationToken.None);
        }
        catch (Exception) { }
        finally { c.SendLock.Release(); }
    }

    public static void Log(string msg) => System.Diagnostics.Debug.WriteLine("[PhoneSpeaker] " + msg);

    public void Dispose()
    {
        _cts.Cancel();
        try { _beacon?.Dispose(); } catch { }
        try { _listener.Stop(); } catch { }
        foreach (var c in _clients.Values)
        {
            try { c.Socket.Abort(); c.Socket.Dispose(); } catch { }
        }
        _clients.Clear();
    }

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint uMilliseconds);

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint uMilliseconds);
}
