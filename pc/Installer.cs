using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace PhoneSpeaker;

/// <summary>注册/取消开机自启。用计划任务而不是注册表 Run，能拿到管理员权限且更可靠。</summary>
internal static class Installer
{
    private const string TaskName = "PhoneSpeaker";

    public static int Install()
    {
        var exe = Environment.ProcessPath ?? "";
        if (string.IsNullOrEmpty(exe) || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("请在发布版的 exe 上运行 --install");
            return 1;
        }

        // 开机自启用当前用户登录触发，不需要管理员也能创建（但需要提权才能 /RL HIGHEST）
        var psi = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            Arguments = $"/Create /TN \"{TaskName}\" /TR \"\\\"{exe}\\\"\" " +
                        "/SC ONLOGON /RL LIMITED /F",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        var p = Process.Start(psi);
        if (p == null) { Console.WriteLine("无法启动 schtasks"); return 1; }
        string outp = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();

        Console.WriteLine(outp.Trim());
        if (p.ExitCode == 0)
        {
            Console.WriteLine("\n✅ 已注册开机自启：登录 Windows 后自动在托盘运行");
            return 0;
        }

        Console.WriteLine("\n❌ 注册失败。请用管理员身份运行本命令：");
        Console.WriteLine($"   {exe} --install");
        return p.ExitCode;
    }

    public static int Uninstall()
    {
        var psi = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            Arguments = $"/Delete /TN \"{TaskName}\" /F",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        var p = Process.Start(psi);
        if (p == null) return 1;
        Console.WriteLine((p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd()).Trim());
        p.WaitForExit();
        return p.ExitCode;
    }

    /// <summary>
    /// 静默创建计划任务。注册表 Run 键写不进去时用它兜底。
    /// 返回 true 表示创建成功。
    /// </summary>
    public static bool InstallQuiet()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return false;

            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Create /TN \"{TaskName}\" /TR \"\\\"{exe}\\\"\" " +
                            "/SC ONLOGON /RL LIMITED /F",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var p = Process.Start(psi);
            if (p == null) return false;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>静默删除计划任务。</summary>
    public static bool UninstallQuiet()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Delete /TN \"{TaskName}\" /F",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var p = Process.Start(psi);
            if (p == null) return false;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>计划任务是否已存在。</summary>
    public static bool TaskExists()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{TaskName}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var p = Process.Start(psi);
            if (p == null) return false;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
