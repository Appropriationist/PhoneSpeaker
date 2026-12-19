using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Concentus;
using Concentus.Enums;

namespace PhoneSpeaker;

/// <summary>
/// 极简 HTTP + WebSocket 服务器。
/// 用 TcpListener 手写协议，避开 HttpListener 需要的 URL ACL / 管理员权限。
///   GET /            -> 手机端播放页
///   GET /worklet.js  -> AudioWorklet 抖动缓冲
///   GET /silent.mp4  -> 屏幕保活兜底视频
///   GET /health      -> 状态 JSON
///   GET /ws          -> WebSocket，持续推送音频（默认裸 PCM，?codec=opus 时推 Opus）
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

    private readonly record struct OutMsg(byte[] Data, WebSocketMessageType Type);

    private sealed class Client
    {
        public Guid Id;
        public WebSocket Socket = null!;
        public Channel<OutMsg> Queue = null!;
        public long SentBytes;
        public string Remote = "";
        public bool Opus;
        public string LocalIp = "";
        /// <summary>按照真实连接的网卡判定的链路（不是"存在 USB 网卡"）。</summary>
        public NetworkHelper.LinkKind Kind
        {
            get
            {
                var l = NetworkHelper.FindByLocalIp(LocalIp);
                if (l != null) return l.Kind;
                // 兜底：没查到本机端点时看对端是不是落在本机 USB 网段
                var ip = Remote.StartsWith("[") ? Remote[..(Remote.LastIndexOf(']') + 1)] : Remote[..Remote.LastIndexOf(':')];
                var usb = NetworkHelper.GetUsbTethering();
                if (usb != null)
                {
                    var a = ip.Split('.');
                    var b = usb.IPv4.Split('.');
                    if (a.Length == 4 && b.Length == 4 && a[0] == b[0] && a[1] == b[1] && a[2] == b[2]) return NetworkHelper.LinkKind.UsbTethering;
                }
                return NetworkHelper.LinkKind.Other;
            }
        }
    }

    /// <summary>当前真正承载音频的链路（取在线客户端里发送最多的那个）。</summary>
    public string LinkLabel
    {
        get
        {
            var c = _clients.Values.Where(x => x.Socket.State == WebSocketState.Open)
                .OrderByDescending(x => x.SentBytes).FirstOrDefault();
            if (c == null) return "";
            var name = c.Kind switch
            {
                NetworkHelper.LinkKind.UsbTethering => "USB",
                NetworkHelper.LinkKind.Ethernet => "以太网",
                NetworkHelper.LinkKind.Wifi => "WiFi",
                NetworkHelper.LinkKind.Virtual => "虚拟网卡",
                _ => "其他"
            };
            return $"{name} ({c.LocalIp})";
        }
    }


    public int Port => _port;
    public int ClientCount => _clients.Count;
    public long TotalSent;
    private long _lastPacketTickMs;
    // 最近 1 秒内确实发出过音频帧才算"正在传输"。旧写法只看累计包数>10，
    // 一旦播过就永远为 true，没声音时也显示在传。
    public bool IsFlowing => !_muted && Environment.TickCount64 - Volatile.Read(ref _lastPacketTickMs) < 1000;

    // 手机端回传的播放缓冲延迟（毫秒），这才是真正的端到端延迟
    private volatile int _phoneLatencyMs;
    public int PhoneLatencyMs => _phoneLatencyMs;
    public DateTime LastLatencyUpdate = DateTime.MinValue;

    private long _packetsRecent;
    private volatile int _volume = 100;
    private volatile bool _muted;

    public int Volume => _volume;
    public bool Muted => _muted;
    public string PhoneCodec => _phoneCodec;

    // 诊断埋点
    public long SilenceFills;
    public long PacketsSent;
    public long ExcessDrops;
    public long OpusPackets;
    public long OpusBytes;
    public long QueueDrops;
    private readonly List<int> _ringSamples = new(256);
    private readonly object _sampleLock = new();

    // Opus 编码器（Concentus，纯 C#）。只在一帧里编一次，多客户端共用同一个包。
    private const int FrameMs = 10;
    private const int FrameBytes = AudioPipeline.BytesPerMs * FrameMs;
    private const int FrameSamples = AudioPipeline.SampleRate * FrameMs / 1000; // 480/声道
    private readonly IOpusEncoder _opus;
    private readonly short[] _pcmFrame = new short[FrameBytes / 2];
    private readonly byte[] _opusPkt = new byte[4000];

    // 手机端回传的播放侧统计
    private volatile int _phoneUnder, _phoneDrift, _phoneRing, _phoneDecErr;
    private volatile int _phoneQueueMs, _phoneBaseMs, _phoneHwUnder;
    private volatile int _phoneSysLat;
    public int PhoneQueueMs => _phoneQueueMs;
    public int PhoneBaseMs => _phoneBaseMs;
    public int PhoneSysLat => _phoneSysLat;
    public int PhoneRingMs => _phoneRing;
    public int PhoneHwUnder => _phoneHwUnder;
    private volatile string _phoneCodec = "pcm";

    public AudioServer(int port, AudioPipeline audio, string label)
    {
        _port = port;
        _audio = audio;
        _label = label;

        // Opus 编码器：10ms 帧、VBR、音乐模式、复杂度 8。
        // 128kbps 实测约 161 B/帧（≈129 kbps），比裸 PCM 的 1.54 Mbps 省 12 倍。
        // 在构造函数里建好，保证第一个连进来的客户端就能协商到 opus
        // （之前放在发送循环里，早连的客户端会拿到 pcm）。
        _opus = OpusCodecFactory.CreateEncoder(AudioPipeline.SampleRate,
            AudioPipeline.Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        _opus.Bitrate = 128000;
        _opus.Complexity = 8;
        _opus.UseVBR = true;
        _opus.UseDTX = true;
        _opus.SignalType = OpusSignal.OPUS_SIGNAL_MUSIC;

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
        // 「关闭手机输出」要真的停流，不能只把手机端增益调成 0。
        // 以前 SetMuted 只发一条 gain=0，PCM 照发，实测 muted=true 时
        // 仍以 1.52 Mbps 上传。现在在发送循环里直接跳过发送，
        // 同时把环形缓冲清掉，避免一重新打开就播积压的旧数据。
        if (m) _audio.Ring.Clear();
        UpdateGain();
    }

    private void UpdateGain()
    {
        // 音量交给手机端 GainNode 处理，不改 PCM，保持位深精度
        double g = _muted ? 0 : _volume / 100.0;
        var msg = Encoding.UTF8.GetBytes(
            "{\"type\":\"gain\",\"value\":" + g.ToString("F3") + "}");
        foreach (var c in _clients.Values)
            Enqueue(c, msg, WebSocketMessageType.Text);
    }

    private BeaconBroadcaster? _beacon;

    public void Start()
    {
        _ = Task.Run(AcceptLoopAsync);
        _ = Task.Run(PumpLoop);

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
                    await UpgradeAsync(stream, headers, remote, path);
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
                        phoneLatencyMs = _phoneLatencyMs,
                        codec = _phoneCodec,
                        opusPackets = Interlocked.Read(ref OpusPackets),
                        opusBytes = Interlocked.Read(ref OpusBytes),
                        queueDrops = Interlocked.Read(ref QueueDrops),
                        phoneUnder = _phoneUnder,
                        phoneDrift = _phoneDrift,
                        phoneRing = _phoneRing,
                        phoneDecErr = _phoneDecErr,
                        phoneQueueMs = _phoneQueueMs,
                        phoneBaseMs = _phoneBaseMs,
                        phoneHwUnder = _phoneHwUnder,
                        phoneSysLat = _phoneSysLat,
                        link = LinkLabel,
                        clientInfo = _clients.Values
                            .Where(c => c.Socket.State == WebSocketState.Open)
                            .Select(c => new { remote = c.Remote, local = c.LocalIp, link = c.Kind.ToString(), codec = c.Opus ? "opus" : "pcm", sent = c.SentBytes })
                            .ToArray()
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
        Dictionary<string, string> headers, string remote, string path)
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

        // ?codec=opus 表示这个客户端能解 Opus。旧版手机端不带这个参数，
        // 继续给它发裸 PCM —— 协议向后兼容，装新版就自动降到 ~1/12 带宽。
        bool wantOpus = path.Contains("codec=opus", StringComparison.OrdinalIgnoreCase);

        var client = new Client
        {
            Id = Guid.NewGuid(),
            Socket = ws,
            Remote = remote,
            LocalIp = (stream.Socket.LocalEndPoint as IPEndPoint)?.Address.ToString() ?? "",
            Opus = wantOpus,
            Queue = Channel.CreateBounded<OutMsg>(new BoundedChannelOptions(256)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            })
        };
        var hello = Encoding.UTF8.GetBytes(
            "{\"type\":\"hello\",\"sr\":" + AudioPipeline.SampleRate +
            ",\"ch\":" + AudioPipeline.Channels +
            ",\"bits\":16,\"label\":" + JsonSerializer.Serialize(_label) +
            ",\"device\":" + JsonSerializer.Serialize(_audio.DeviceName) +
            ",\"codec\":\"" + (wantOpus ? "opus" : "pcm") + "\"" +
            ",\"frameMs\":" + FrameMs + "}");
        Enqueue(client, hello, WebSocketMessageType.Text);

        // 新连接立刻同步当前音量/静音状态
        double g = _muted ? 0 : _volume / 100.0;
        Enqueue(client,
            Encoding.UTF8.GetBytes("{\"type\":\"gain\",\"value\":" + g.ToString("F3") + "}"),
            WebSocketMessageType.Text);

        // 先发 hello 再入册，保证手机端一定先看到 codec 协商结果，
        // 不会把第一包 Opus 当 PCM 去播。
        _clients[client.Id] = client;
        _ = Task.Run(() => SendLoopAsync(client));

        var scratch = new byte[1024];
        try
        {
            while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                var r = await ws.ReceiveAsync(scratch.AsMemory(), _cts.Token);
                if (r.MessageType == WebSocketMessageType.Close) break;

                // 手机端回传的统计：{"type":"latency","value":23,"under":0,"drift":0,
                //                   "ring":21,"decErr":0,"codec":"opus"}
                if (r.MessageType == WebSocketMessageType.Text)
                {
                    try
                    {
                        var text = Encoding.UTF8.GetString(scratch, 0, r.Count);
                        using var doc = JsonDocument.Parse(text);
                        var root = doc.RootElement;
                        if (root.TryGetProperty("value", out var v) && v.TryGetInt32(out var ms))
                        {
                            _phoneLatencyMs = ms;
                            LastLatencyUpdate = DateTime.UtcNow;
                        }
                        if (root.TryGetProperty("under", out var u) && u.TryGetInt32(out var uv)) _phoneUnder = uv;
                        if (root.TryGetProperty("drift", out var d) && d.TryGetInt32(out var dv)) _phoneDrift = dv;
                        if (root.TryGetProperty("ring", out var rg) && rg.TryGetInt32(out var rv)) _phoneRing = rv;
                        if (root.TryGetProperty("q", out var qq) && qq.TryGetInt32(out var qv)) _phoneQueueMs = qv;
                        if (root.TryGetProperty("base", out var bb) && bb.TryGetInt32(out var bv)) _phoneBaseMs = bv;
                        if (root.TryGetProperty("hwUnder", out var hh) && hh.TryGetInt32(out var hv)) _phoneHwUnder = hv;
                        if (root.TryGetProperty("sysLat", out var sl) && sl.TryGetInt32(out var sv)) _phoneSysLat = sv;
                        if (root.TryGetProperty("decErr", out var de) && de.TryGetInt32(out var ev)) _phoneDecErr = ev;
                        if (root.TryGetProperty("codec", out var cd) && cd.ValueKind == JsonValueKind.String)
                            _phoneCodec = cd.GetString() ?? "pcm";
                    }
                    catch (Exception) { }
                }
            }
        }
        catch (Exception) { }
        finally
        {
            _clients.TryRemove(client.Id, out _);
            client.Queue.Writer.TryComplete();
            try { ws.Dispose(); } catch { }
        }
    }

    private void PumpLoop()
    {
        // 声卡是 10ms 一块（底层 AudioClient 抓的），这里严格跟着 10ms 节拍发。
        //
        // 以前是「有多少发多少」：ring 里攒了 30ms 就一口气发 3 帧，然后等。
        // 手机端收到的就是「3 帧突发 + 20ms 空白」，ring 水位在 10/40ms 之间来回跳，
        // 既顶过高水位线触发丢帧、又偶尔抽空欠载 —— 听感就是周期性「卡」。
        //
        // 现在每个节拍只发 1 帧（10ms），多余的留在 ring 里由 MaxBufferMs 兜底丢弃。
        // 节奏稳了，手机端水位也就稳了。
        const int MaxSendMs = 20;
        const int MaxBufferMs = 50;

        var pending = new byte[AudioPipeline.BytesPerMs * MaxSendMs];
        bool wasEmpty = true;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double nextTick = 0;

        try { _ = TimeBeginPeriod(1); } catch { }

        try
        {
            while (!_cts.IsCancellationRequested)
            {
                if (_clients.IsEmpty || _muted)
                {
                    wasEmpty = true;
                    nextTick = 0;          // 恢复发送时重新对齐节拍，不带着旧的相位
                    _audio.Ring.Clear();
                    Thread.Sleep(20);
                    continue;
                }

                if (wasEmpty)
                {
                    _audio.Ring.Clear();
                    wasEmpty = false;
                }

                // 等到下一个 10ms 节拍。用 Stopwatch 排绝对时间，避免
                // Sleep 的误差累积（那样每轮多睡 1ms，实际节奏会变成 11ms）。
                double now = clock.Elapsed.TotalMilliseconds;
                if (nextTick == 0 || now - nextTick > 200) nextTick = now;
                double waitMs = nextTick - now;
                // 绝对时间调度：睡过头也没关系，下一轮 now > nextTick 会立刻补发，
                // 长期平均仍是 10ms/帧。这里绝不忙等 —— 实测 SpinWait 补亚毫秒
                // 余量会把 CPU 从 7% 拉到 15%，不值得。
                // 1ms 粒度更好：Sleep(0) ~0.5ms、Sleep(1) ~1.2ms，整毫秒舍入会造成 ±1ms 抖动
                if (waitMs >= 1.5) Thread.Sleep((int)waitMs);
                else if (waitMs >= 0.6) Thread.Sleep(1);
                nextTick += FrameMs;

                int avail = _audio.Ring.Available;
                byte[] payload;

                // 必须按整 10ms 帧取：Opus 编码器只认 10ms 的整数倍，
                // 取到半帧（比如 4224 字节 = 2.2 帧）会把裸 PCM 漏给 Opus 客户端，
                // 对方按 Opus 解就会报 OPUS_INVALID_PACKET(-4)。
                if (avail >= FrameBytes)
                {
                    int got = _audio.Ring.Read(pending, 0, FrameBytes);
                    got = got / FrameBytes * FrameBytes;
                    if (got <= 0) continue;
                    // 必须拷一份：发送队列是异步消费的，直接引用 pending
                    // 会在下一轮读取时被覆盖（旧版是同步 await，没这个问题）。
                    payload = pending[..got];
                }
                else
                {
                    // 没有真实音频可发 —— 什么都不发。
                    //
                    // 以前这里会补静音包，本意是防止手机端 ring 空掉。
                    // 但手机 AudioService 的 playLoop 在 ring 空时本来就会
                    // 写本地静音，服务端补包是多余的。而且补包按实时速度
                    // 灌，暂停/拖动进度条时会把手机缓冲灌满（实测水位
                    // 10ms 一下冲到 79ms），满了之后 PcmRing 丢最旧数据，
                    // 丢掉的是接下来要播的真实音频 —— 听感就是「卡」。
                    //
                    // 直接停发：手机本地静音，恢复时 ring 是空的，收到的第一块
                    // 音频立刻播出去，延迟最低，也不会有积压要追。
                    continue;
                }

                // 采样要放在读取之前：读完之后 ring 必然是空的，统计出来全是 0。
                int availMs = avail / AudioPipeline.BytesPerMs;
                lock (_sampleLock)
                {
                    if (_ringSamples.Count < 8000) _ringSamples.Add(availMs);
                }
                Interlocked.Increment(ref PacketsSent);
                Interlocked.Add(ref _packetsRecent, 1);
                Volatile.Write(ref _lastPacketTickMs, Environment.TickCount64);

                // 一帧 10ms = 一个 Opus 包，所有 Opus 客户端共用。
                var packets = new List<byte[]>();
                for (int off = 0; off < payload.Length; off += FrameBytes)
                {
                    int chunkLen = Math.Min(FrameBytes, payload.Length - off);
                    int frames = chunkLen / FrameBytes;
                    for (int f = 0; f < frames; f++)
                    {
                        for (int i = 0; i < _pcmFrame.Length; i++)
                        {
                            int o = off + f * FrameBytes + i * 2;
                            _pcmFrame[i] = (short)(payload[o] | (payload[o + 1] << 8));
                        }
                        int n = _opus.Encode(_pcmFrame, FrameSamples, _opusPkt, _opusPkt.Length);
                        if (n > 0)
                        {
                            packets.Add(_opusPkt[..n]);
                            Interlocked.Increment(ref OpusPackets);
                            Interlocked.Add(ref OpusBytes, n);
                        }
                    }
                }

                long opusLen = 0;
                foreach (var p in packets) opusLen += p.Length;

                foreach (var c in _clients.Values)
                {
                    if (c.Socket.State != WebSocketState.Open) continue;
                    if (c.Opus)
                    {
                        // 只发 Opus 包；绝不把裸 PCM 混进来（旧版这里会漏）。
                        foreach (var p in packets) Enqueue(c, p, WebSocketMessageType.Binary);
                        c.SentBytes += opusLen;
                        Interlocked.Add(ref TotalSent, opusLen);
                    }
                    else
                    {
                        Enqueue(c, payload, WebSocketMessageType.Binary);
                        c.SentBytes += payload.Length;
                        Interlocked.Add(ref TotalSent, payload.Length);
                    }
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

            }
        }
        finally
        {
            try { _ = TimeEndPeriod(1); } catch { }
        }
    }

    /// <summary>把消息塞进该客户端的发送队列，不阻塞抓取/发送主循环。</summary>
    private void Enqueue(Client c, byte[] data, WebSocketMessageType type)
    {
        if (!c.Queue.Writer.TryWrite(new OutMsg(data, type)))
            Interlocked.Increment(ref QueueDrops);
    }

    /// <summary>
    /// 每个连接独立的发送协程。之前是在发送主循环里 await SendAsync：
    /// 一旦某个客户端网络抖动（或者它的 TCP 窗口满了），整个 10ms 节拍
    /// 就被拖住，抓取 ring 迅速积压然后被丢数据 —— 表现就是所有客户端
    /// 一起卡。现在发送与抓取解耦，队列满了丢最旧的一帧（实时音频宁可丢）。
    /// </summary>
    private async Task SendLoopAsync(Client c)
    {
        try
        {
            await foreach (var m in c.Queue.Reader.ReadAllAsync(_cts.Token))
            {
                if (c.Socket.State != WebSocketState.Open) break;
                try
                {
                    await c.Socket.SendAsync(m.Data.AsMemory(), m.Type, true, _cts.Token);
                }
                catch (Exception) { break; }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
        finally
        {
            try { c.Socket.Abort(); } catch { }
        }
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
