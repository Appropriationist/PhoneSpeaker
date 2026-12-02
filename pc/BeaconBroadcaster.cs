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
            _udp = new UdpClient { EnableBroadcast = true };
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

            var payload = BuildPayload();
            var target = new IPEndPoint(IPAddress.Broadcast, BeaconPort);

            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await _udp.SendAsync(payload, payload.Length, target);

                    // 同时向每个本地网段的定向广播地址发一份，
                    // 因为有些路由器会拦 255.255.255.255
                    foreach (var ep in DirectedBroadcasts())
                    {
                        try { await _udp.SendAsync(payload, payload.Length, ep); } catch { }
                    }
                }
                catch (Exception) { }

                try { await Task.Delay(1000, _cts.Token); }
                catch (OperationCanceledException) { return; }
            }
        }
        catch (Exception) { }
    }

    private byte[] BuildPayload()
    {
        var host = Dns.GetHostName();
        var text = $"{Magic}|{_tcpPort}|{host}|{Environment.OSVersion.Version}";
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

    public void Dispose()
    {
        _cts.Cancel();
        try { _udp?.Dispose(); } catch { }
    }
}
