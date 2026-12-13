using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows.Forms;

namespace PhoneSpeaker;

/// <summary>
/// 手机音响 —— 把手机变成电脑的音响。
/// 托盘常驻应用：开机自启、右下角控制音量和开关、资源占用极低。
/// </summary>
internal static class Program
{
    private const int DefaultPort = 8765;
    private static Mutex? _single;

    [STAThread]
    private static int Main(string[] args)
    {
        int port = DefaultPort;
        string? pinDevice = null;
        bool consoleMode = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--port" when i + 1 < args.Length: port = int.Parse(args[++i]); break;
                case "--device" when i + 1 < args.Length: pinDevice = args[++i]; break;
                case "--console": consoleMode = true; break;
                case "--list":
                    AttachConsoleIfNeeded();
                    Console.WriteLine("可用的播放设备：");
                    foreach (var d in AudioPipeline.ListDevices()) Console.WriteLine("  · " + d);
                    return 0;
                case "--install":
                    return Installer.Install();
                case "--uninstall":
                    return Installer.Uninstall();
                case "-h": case "--help":
                    AttachConsoleIfNeeded();
                    PrintHelp();
                    return 0;
            }
        }

        // 单实例：再次启动时把已有实例叫出来，避免托盘出现两个图标
        _single = new Mutex(true, @"Local\PhoneSpeaker.SingleInstance", out bool fresh);
        if (!fresh)
        {
            MessageBox.Show("手机音响已经在运行了（右下角托盘，可能需要点 ^ 展开）。",
                "手机音响", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        ApplicationConfiguration.Initialize();
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);

        var audio = new AudioPipeline();
        try
        {
            if (pinDevice != null) audio.StartPinned(pinDevice, Log);
            else audio.Start();
        }
        catch (AudioPipeline.NoAudioDeviceException ex)
        {
            ShowNoDeviceHelp(ex);
            return 2;
        }
        catch (Exception ex)
        {
            MessageBox.Show("打开播放设备失败：\n\n" + ex.Message +
                            "\n\n请在「Windows 声音设置」里确认有启用的输出设备。",
                "手机音响", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }

        var urls = BuildUrls(port);
        var primary = urls.FirstOrDefault() ?? $"http://127.0.0.1:{port}/";

        AudioServer server;
        try
        {
            server = new AudioServer(port, audio, $":{port}");
            server.Start();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"端口 {port} 被占用：\n{ex.Message}",
                "手机音响", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 3;
        }

        var watch = new System.Windows.Forms.Timer { Interval = 2000 };
        watch.Tick += (_, _) => audio.Watch(Log);
        watch.Start();

        if (consoleMode)
        {
            Console.WriteLine("手机浏览器打开：");
            foreach (var u in urls) Console.WriteLine("  " + u);
        }

        Application.Run(new ShellContext(audio, server, primary));

        watch.Stop();
        server.Dispose();
        audio.Dispose();
        _single.ReleaseMutex();
        return 0;
    }

    private static void Log(string msg) => Debug.WriteLine($"[PhoneSpeaker] {msg}");

    /// <summary>
    /// 没有可用播放设备时的提示。原来的报错是 COM 原始异常
    /// （0x80070490 找不到元素），用户完全不知道该怎么办。
    /// </summary>
    private static void ShowNoDeviceHelp(AudioPipeline.NoAudioDeviceException ex)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(ex.Message);
        sb.AppendLine();
        sb.AppendLine("请按顺序检查：");
        sb.AppendLine();
        sb.AppendLine("1. 声卡驱动是否安装并正常工作");
        sb.AppendLine("   设备管理器 → 声音、视频和游戏控制器");
        sb.AppendLine("   有黄色感叹号的设备需要先修复驱动。");
        sb.AppendLine();
        sb.AppendLine("2. Windows 是否识别到输出设备");
        sb.AppendLine("   设置 → 系统 → 声音 → 输出");
        sb.AppendLine("   如果列表是空的，说明系统层就没有可用声卡。");
        sb.AppendLine();
        sb.AppendLine("3. 音频服务是否在运行");
        sb.AppendLine("   服务 → Windows Audio（Audiosrv）应为「正在运行」。");
        sb.AppendLine();

        if (ex.Devices.Count > 0)
        {
            sb.AppendLine("当前检测到的可用设备：");
            foreach (var d in ex.Devices) sb.AppendLine("  · " + d);
        }
        else
        {
            sb.AppendLine("当前没有检测到任何可用的输出设备。");
            sb.AppendLine();
            sb.AppendLine("如果你刚卸载了声卡驱动，需要先装回驱动，");
            sb.AppendLine("或者确认主板/独立声卡的驱动已正确安装。");
        }

        sb.AppendLine();
        sb.AppendLine("命令行诊断：PhoneSpeaker.exe --list");

        MessageBox.Show(sb.ToString(), "手机音响 — 没有可用的播放设备",
            MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            手机音响 — 把手机当成电脑的音响

            直接双击运行即可（托盘常驻）。
              --port N       端口，默认 8765
              --device TEXT  指定抓哪个播放设备（名称子串）
              --list         列出所有播放设备
              --console      同时在控制台打印地址
              --install      注册开机自启（需要管理员）
              --uninstall    取消开机自启（需要管理员）
            """);
    }

    private static void AttachConsoleIfNeeded()
    {
        try { AttachConsole(-1); } catch { }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    private static List<string> BuildUrls(int port)
    {
        var list = new List<(int score, string url)>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

            var desc = (ni.Description + " " + ni.Name).ToLowerInvariant();
            int score = 100;
            if (desc.Contains("virtualbox") || desc.Contains("vmware") ||
                desc.Contains("hyper-v") || desc.Contains("vethernet") ||
                desc.Contains("loopback") || desc.Contains("tap")) score -= 70;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                or NetworkInterfaceType.Wireless80211) score += 10;

            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var ip = ua.Address.ToString();
                if (ip.StartsWith("127.") || ip.StartsWith("169.254.")) continue;
                int s = score + (ip.StartsWith("192.168.") ? 5 : 0);
                list.Add((s, $"http://{ip}:{port}/"));
            }
        }
        return list.OrderByDescending(x => x.score).Select(x => x.url).ToList();
    }
}
