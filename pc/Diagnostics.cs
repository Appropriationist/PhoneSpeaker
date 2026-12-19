using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace PhoneSpeaker;

/// <summary>
/// 诊断报告生成器。
///
/// 用户遇到问题时点一下，生成一段可直接粘贴给 AI（豆包 / ChatGPT / 微信）的完整描述。
/// 用户不用想怎么描述问题 —— 这就是「AI 兜底」的落地方式。
/// </summary>
internal static class Diagnostics
{
    public static string Build(AudioPipeline audio, AudioServer server, string url)
    {
        var sb = new StringBuilder();
        var now = DateTime.Now;

        sb.AppendLine($"我在用「手机音响」这个软件，把电脑声音传到手机播放，现在不能用了。");
        sb.AppendLine();
        sb.AppendLine("【自动诊断信息】");

        // 系统
        sb.AppendLine($"- 电脑系统：{Environment.OSVersion.VersionString}");
        var ver = typeof(Diagnostics).Assembly.GetName().Version;
        sb.AppendLine($"- 软件版本：{ver?.ToString(3) ?? "?"}");
        sb.AppendLine($"- 音频编码：{server.PhoneCodec}");

        // 网络
        var ips = LocalIPs();
        sb.AppendLine($"- 电脑 IP：{string.Join(", ", ips)}");
        sb.AppendLine($"- 监听端口：{server.Port}");
        sb.AppendLine($"- 手机应访问：{url}");
        sb.AppendLine($"- 当前实际链路：{(string.IsNullOrEmpty(server.LinkLabel) ? "未连接" : server.LinkLabel)}");

        // 服务状态
        sb.AppendLine($"- 服务状态：{(server.IsFlowing ? "运行中，正在抓取音频" : "运行中，但没有音频数据")}");
        sb.AppendLine($"- 已抓取音频：{audio.BytesCaptured / 1024 / 1024} MB");
        sb.AppendLine($"- 音频设备：{audio.DeviceName}");

        // 连接
        int clients = server.ClientCount;
        sb.AppendLine($"- 手机连接数：{clients} 台{(clients == 0 ? "（关键：现在是 0，说明手机没连上）" : "")}");
        if (server.PhoneLatencyMs > 0)
            sb.AppendLine($"- 手机侧待播：{server.PhoneLatencyMs} ms（解码环 {server.PhoneRingMs} + AudioTrack/管线在途 {server.PhoneQueueMs}，AudioTimestamp 校准）");
        if (server.PhoneHwUnder > 0)
            sb.AppendLine($"- 手机硬件欠载计数：{server.PhoneHwUnder}（空闲时也会增长，仅供参考）");

        // 缓冲区健康度
        var rs = server.RingStats();
        sb.AppendLine($"- 音频缓冲：中位 {rs.med} ms，p95 {rs.p95} ms");
        sb.AppendLine($"- 溢出次数：{audio.Overflows}");
        sb.AppendLine($"- 发送队列丢弃：{server.QueueDrops}（持续增长说明网络送不出去）");

        // 时间
        sb.AppendLine($"- 当前时间：{now:yyyy-MM-dd HH:mm:ss}");

        sb.AppendLine();
        sb.AppendLine("【请帮我判断】");
        sb.AppendLine("以上信息里，最可能是什么原因导致手机听不到声音？我应该按什么顺序排查？");

        return sb.ToString();
    }

    /// <summary>手机端的用户描述模板（手机 APP 里用）。</summary>
    public static string BuildMobile(string deviceModel, string androidVer, bool connected, int latency)
    {
        var sb = new StringBuilder();
        sb.AppendLine("我在用「手机音响」这个 App，把电脑声音传到手机播放，现在不能用了。");
        sb.AppendLine();
        sb.AppendLine("【自动诊断信息】");
        sb.AppendLine($"- 手机型号：{deviceModel}");
        sb.AppendLine($"- Android 版本：{androidVer}");
        sb.AppendLine($"- App 状态：{(connected ? "已连接" : "未连接（关键）")}");
        if (latency > 0) sb.AppendLine($"- 当前延迟：{latency} ms");
        sb.AppendLine();
        sb.AppendLine("【请帮我判断】");
        sb.AppendLine("这是什么原因？我应该怎么解决？");
        return sb.ToString();
    }

    private static List<string> LocalIPs()
    {
        var list = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var desc = (ni.Description + " " + ni.Name).ToLowerInvariant();
                if (desc.Contains("virtualbox") || desc.Contains("vmware") || desc.Contains("vethernet"))
                    continue;

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = ua.Address.ToString();
                    if (ip.StartsWith("127.") || ip.StartsWith("169.254.")) continue;
                    list.Add(ip);
                }
            }
        }
        catch { }
        return list.Count > 0 ? list : new List<string> { "未检测到局域网 IP" };
    }
}
