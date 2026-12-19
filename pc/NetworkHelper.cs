using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PhoneSpeaker;

/// <summary>
/// 网卡枚举与分类。
///
/// 关键用途：识别 USB 网络共享（Tethering）网卡，
/// 让 USB 模式能用上（不用同一 WiFi、不受路由器 AP 隔离影响）。
/// </summary>
internal static class NetworkHelper
{
    public enum LinkKind
    {
        Wifi,           // 无线
        Ethernet,       // 有线以太网
        UsbTethering,   // 手机 USB 网络共享
        Virtual,        // 虚拟网卡（VirtualBox / VMware / Hyper-V）
        Other
    }

    public sealed class Link
    {
        public string Name = "";
        public string Description = "";
        public string IPv4 = "";
        public LinkKind Kind;
        public bool IsUp;
    }

    /// <summary>枚举所有 IPv4 网卡并分类。</summary>
    public static List<Link> Enumerate()
    {
        var list = new List<Link>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                var desc = ni.Description ?? "";
                var name = ni.Name ?? "";
                var lower = (desc + " " + name).ToLowerInvariant();

                var kind = Classify(ni, desc, lower);
                var isUp = ni.OperationalStatus == OperationalStatus.Up;

                var props = ni.GetIPProperties();
                var v4 = props.UnicastAddresses
                    .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork);

                if (v4 == null && !isUp) continue;
                if (v4 == null) continue;
                if (v4.Address.ToString().StartsWith("127.")) continue;

                list.Add(new Link
                {
                    Name = name,
                    Description = desc,
                    IPv4 = v4.Address.ToString(),
                    Kind = kind,
                    IsUp = isUp
                });
            }
        }
        catch { }

        // 排序：USB 优先，其次有线，再无线，虚拟最后
        return list
            .OrderBy(l => l.Kind switch
            {
                LinkKind.UsbTethering => 0,
                LinkKind.Ethernet => 1,
                LinkKind.Wifi => 2,
                LinkKind.Other => 3,
                _ => 4
            })
            .ToList();
    }

    private static LinkKind Classify(NetworkInterface ni, string desc, string lower)
    {
        // 虚拟网卡
        if (lower.Contains("virtualbox") || lower.Contains("vmware") ||
            lower.Contains("hyper-v") || lower.Contains("vethernet") ||
            lower.Contains("tap-") || lower.Contains("loopback"))
            return LinkKind.Virtual;

        // USB 网络共享：驱动名特征
        if (lower.Contains("rndis") || lower.Contains("remote ndis") ||
            lower.Contains("usb") && lower.Contains("ethernet") ||
            lower.Contains("android"))
            return LinkKind.UsbTethering;

        // IP 段特征（Android 常见 tethering 网段）
        try
        {
            var props = ni.GetIPProperties();
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var ip = ua.Address.ToString();
                if (ip.StartsWith("192.168.42.") || ip.StartsWith("192.168.43.") ||
                    ip.StartsWith("192.168.137."))   // Windows ICS 分配段
                    return LinkKind.UsbTethering;
            }
        }
        catch { }

        if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            return LinkKind.Wifi;
        if (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet)
            return LinkKind.Ethernet;

        return LinkKind.Other;
    }

    /// <summary>当前是否检测到 USB 网络共享网卡。</summary>
    public static Link? GetUsbTethering()
    {
        return Enumerate().FirstOrDefault(l => l.Kind == LinkKind.UsbTethering && l.IsUp);
    }

    /// <summary>选一个最适合手机连接的本机 IP（优先 USB，其次有线，其次无线）。</summary>
    public static string PickBestIp()
    {
        var links = Enumerate().Where(l => l.IsUp && l.Kind != LinkKind.Virtual).ToList();
        if (links.Count == 0) return "127.0.0.1";
        return links[0].IPv4;
    }

    /// <summary>
    /// 按本机端点地址找对应的网卡。音频连接实际落在哪块网卡上，
    /// 才算真的走了哪条链路（不能只看 USB 网卡是否存在）。
    /// </summary>
    public static Link? FindByLocalIp(string ip)
    {
        if (string.IsNullOrEmpty(ip)) return null;
        return Enumerate().FirstOrDefault(l => l.IPv4 == ip);
    }

    public static string KindLabel(LinkKind k) => k switch
    {
        LinkKind.UsbTethering => "USB",
        LinkKind.Ethernet => "有线",
        LinkKind.Wifi => "无线",
        LinkKind.Virtual => "虚拟",
        _ => "其他"
    };
}
