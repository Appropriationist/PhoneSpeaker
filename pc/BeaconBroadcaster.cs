using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PhoneSpeaker;

/// <summary>
/// UDP 自动发现广播器。
///
/// PC 每秒向局域网广播一次自己的存在：
///   PHONESPEAKER_V1|端口|设备名|主机名
///
/// 手机端监听 47800 端口，收到就能自动列出可连接的 PC，用户不用手输 IP。
/// 这是「傻瓜式」的关键 —— 用户零输入。
/// </summary>
internal sealed class BeaconBroadcaster : IDisposable
{
    public const int BeaconPort = 47800;
    private const string Magic = "PHONESPEAKER_V1";

    private readonly CancellationTokenSource _cts = new();
    private readonly int _tcpPort;
    private UdpClient? _udp;

    public BeaconBroadcaster(int tcpPort) => _tcpPort = tcpPort;

    public void Start() => _ = Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        try
        {
            // 关键：每个本地网卡单独建一个 socket 并绑定到该网卡的 IP，
            // 这样广播才会从正确的那块网卡发出去。
            // 否则 USB 网络共享模式下，广播可能从 WiFi 网卡发出，手机收不到。
            var sockets = new List<(UdpClient udp, List<IPEndPoint> targets, NetworkHelper.Link link)>();

            foreach (var link in NetworkHelper.Enumerate())
            {
                if (!link.IsUp) continue;
                if (link.Kind == NetworkHelper.LinkKind.Virtual) continue;
                if (string.IsNullOrEmpty(link.IPv4)) continue;

                try
                {
                    var udp = new UdpClient { EnableBroadcast = true };
                    udp.Client.SetSocketOption(SocketOptionLevel.Socket,
                        SocketOptionName.ReuseAddress, true);
                    udp.Client.Bind(new IPEndPoint(IPAddress.Parse(link.IPv4), 0));

                    var targets = new List<IPEndPoint>
                    {
                        new(IPAddress.Broadcast, BeaconPort)
                    };
                    targets.AddRange(DirectedBroadcastsFrom(link.IPv4));

                    sockets.Add((udp, targets, link));
                }
                catch (Exception) { }
            }

            // 兜底：一块网卡都没绑上时，用任意地址
            if (sockets.Count == 0)
            {
                var udp = new UdpClient { EnableBroadcast = true };
                udp.Client.SetSocketOption(SocketOptionLevel.Socket,
                    SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
                sockets.Add((udp, new List<IPEndPoint>
                {
                    new(IPAddress.Broadcast, BeaconPort)
                }, null!));
            }

            _sockets = sockets;

            while (!_cts.IsCancellationRequested)
            {
                // 每块网卡各自发自己的 IP 和类型。
                // 以前所有网卡共用同一份「最佳 IP」的报文，USB 开启时
                // WiFi 网卡发出去的广播也会写成 USB + 另一个网段的 IP，
                // 手机端因此显示「USB」却连到了 WiFi 地址。
                foreach (var (udp, targets, link) in sockets)
                {
                    var payload = BuildPayload(link);
                    foreach (var ep in targets)
                    {
                        try { await udp.SendAsync(payload, payload.Length, ep); } catch { }
                    }
                }

                try { await Task.Delay(1000, _cts.Token); }
                catch (OperationCanceledException) { return; }
            }
        }
        catch (Exception) { }
    }

    private List<(UdpClient udp, List<IPEndPoint> targets, NetworkHelper.Link link)>? _sockets;

    private byte[] BuildPayload(NetworkHelper.Link? link)
    {
        var host = Dns.GetHostName();
        // 这一份报文只描述发出它的那块网卡：IP 与类型必须配套。
        var kindLabel = link != null ? NetworkHelper.KindLabel(link.Kind) : "";
        var ip = link?.IPv4 ?? "";
        var text = $"{Magic}|{_tcpPort}|{host}|{Environment.OSVersion.Version}|{kindLabel}|{ip}";
        return Encoding.UTF8.GetBytes(text);
    }

    /// <summary>算出各网卡的定向广播地址，例如 192.168.5.255。</summary>
    private static IEnumerable<IPEndPoint> DirectedBroadcasts()
    {
        var list = new List<IPEndPoint>();
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = ua.Address.GetAddressBytes();
                    var mask = ua.IPv4Mask?.GetAddressBytes();
                    if (mask == null || mask.Length != 4) continue;

                    var bcast = new byte[4];
                    for (int i = 0; i < 4; i++)
                        bcast[i] = (byte)(ip[i] | (mask[i] ^ 0xFF));

                    var bip = new IPAddress(bcast);
                    if (bip.ToString() == "255.255.255.255") continue;
                    list.Add(new IPEndPoint(bip, BeaconPort));
                }
            }
        }
        catch { }
        return list;
    }

    /// <summary>
    /// 从指定网卡 IP 出发的定向广播地址。
    /// USB 网络共享模式下必须指定源网卡，否则广播可能从 WiFi 网卡发出去、
    /// 手机在 USB 网段收不到。
    /// </summary>
    private static IEnumerable<IPEndPoint> DirectedBroadcastsFrom(string sourceIp)
    {
        var list = new List<IPEndPoint>();
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;

                var props = ni.GetIPProperties();
                var match = props.UnicastAddresses.FirstOrDefault(a =>
                    a.Address.AddressFamily == AddressFamily.InterNetwork &&
                    a.Address.ToString() == sourceIp);
                if (match == null) continue;

                var ip = match.Address.GetAddressBytes();
                var mask = match.IPv4Mask?.GetAddressBytes();
                if (mask == null || mask.Length != 4) continue;

                var bcast = new byte[4];
                for (int i = 0; i < 4; i++)
                    bcast[i] = (byte)(ip[i] | (mask[i] ^ 0xFF));

                var bip = new IPAddress(bcast);
                if (bip.ToString() == "255.255.255.255") continue;
                list.Add(new IPEndPoint(bip, BeaconPort));
            }
        }
        catch { }
        return list;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _udp?.Dispose(); } catch { }
        if (_sockets != null)
        {
            foreach (var (udp, _, _) in _sockets)
            {
                try { udp.Dispose(); } catch { }
            }
        }
    }
}
