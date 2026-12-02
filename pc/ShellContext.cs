using System.Drawing;
using System.Windows.Forms;

namespace PhoneSpeaker;

/// <summary>
/// 托盘 + 主窗口的生命周期管理。
/// 关闭窗口 = 收进托盘；托盘双击 = 还原窗口；托盘菜单退出 = 真正退出。
/// </summary>
internal sealed class ShellContext : ApplicationContext
{
    private readonly NotifyIcon _icon;
    private readonly MainForm _form;
    private readonly AudioPipeline _audio;
    private readonly AudioServer _server;
    private readonly Icon _iconOn, _iconOff;
    private readonly System.Windows.Forms.Timer _tipTimer;

    private readonly ToolStripMenuItem _miShow;
    private readonly ToolStripMenuItem _miToggle;
    private readonly ToolStripMenuItem _miClients;
    private readonly ToolStripMenuItem _miStatus;

    private bool _trayHintShown;

    public ShellContext(AudioPipeline audio, AudioServer server, string url)
    {
        _audio = audio;
        _server = server;

        _iconOn = LoadIcon();
        _iconOff = LoadIcon(student: true);

        _form = new MainForm(audio, server, url);
        _form.FormClosed += (_, _) =>
        {
            _icon.Visible = false;
            _icon.Dispose();
            _tipTimer.Stop();
            ExitThread();
        };
        _form.VisibleChanged += (_, _) => SyncMenu();

        _miShow = new ToolStripMenuItem("显示主窗口", null, (_, _) => ShowWindow())
        { Font = new Font(SystemFonts.MenuFont ?? SystemFonts.DefaultFont, FontStyle.Bold) };
        _miStatus = new ToolStripMenuItem("状态：启动中") { Enabled = false };
        _miClients = new ToolStripMenuItem("手机：未连接") { Enabled = false };
        _miToggle = new ToolStripMenuItem("手机输出：已开启", null, (_, _) =>
        {
            _form.ToggleFromTray();
            SyncMenu();
        });

        var menu = new ContextMenuStrip { ShowImageMargin = false };
        menu.Items.Add(_miShow);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_miStatus);
        menu.Items.Add(_miClients);
        menu.Items.Add(_miToggle);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("退出", null, (_, _) => ExitApp()));

        _icon = new NotifyIcon
        {
            Icon = _iconOn,
            Text = "手机音响",
            ContextMenuStrip = menu,
            Visible = true
        };
        _icon.DoubleClick += (_, _) => ShowWindow();
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowWindow();
        };

        _tipTimer = new System.Windows.Forms.Timer { Interval = 1500 };
        _tipTimer.Tick += (_, _) => UpdateTip();
        _tipTimer.Start();

        _form.Show();
        _form.Activate();
        UpdateTip();
    }

    private void ShowWindow()
    {
        if (!_form.Visible) _form.Show();
        if (_form.WindowState == FormWindowState.Minimized)
            _form.WindowState = FormWindowState.Normal;
        _form.ShowInTaskbar = true;
        _form.Activate();
        _form.BringToFront();
        SyncMenu();
    }

    public void MinimizeToTray()
    {
        _form.Hide();
        _form.ShowInTaskbar = false;
        if (!_trayHintShown)
        {
            _trayHintShown = true;
            _icon.ShowBalloonTip(2500, "手机音响还在运行",
                "双击托盘图标可以重新打开窗口", ToolTipIcon.Info);
        }
        SyncMenu();
    }

    private void SyncMenu()
    {
        _miShow.Text = _form.Visible ? "隐藏主窗口" : "显示主窗口";
        _miToggle.Text = _server.Muted ? "手机输出：已关闭" : "手机输出：已开启";
        _miToggle.Checked = !_server.Muted;
        _icon.Icon = _server.Muted ? _iconOff : _iconOn;
    }

    private void UpdateTip()
    {
        if (_form.Visible) SyncMenu();
        else
        {
            _miToggle.Text = _server.Muted ? "手机输出：已关闭" : "手机输出：已开启";
            _miToggle.Checked = !_server.Muted;
        }

        int c = _server.ClientCount;
        _miClients.Text = c > 0 ? $"手机：{c} 台在线" : "手机：未连接";

        var dev = _audio.DeviceName;
        if (dev.Length > 34) dev = dev[..34] + "…";
        _miStatus.Text = _server.IsFlowing ? $"传输中 · {dev}" : $"待机 · {dev}";

        string tip = c > 0 ? $"手机音响 · {c} 台在线" : "手机音响 · 等待连接";
        if (_server.Muted) tip = "手机音响 · 已静音";
        if (tip.Length > 63) tip = tip[..63];
        if (_icon.Text != tip) _icon.Text = tip;
    }

    private void ExitApp()
    {
        _tipTimer.Stop();
        _icon.Visible = false;
        _form.ReallyExit();
    }

    /// <summary>从 exe 内嵌资源加载图标（多尺寸，最清晰）。</summary>
    private static Icon LoadIcon(bool student = false)
    {
        try
        {
            using var s = typeof(ShellContext).Assembly.GetManifestResourceStream("app.ico");
            if (s != null)
            {
                var ico = new Icon(s, new Size(32, 32));
                return (Icon)ico.Clone();
            }
        }
        catch { }

        // 兜底：从 exe 自身提取
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                var i = Icon.ExtractAssociatedIcon(exe);
                if (i != null) return i;
            }
        }
        catch { }

        return SystemIcons.Application;
    }
}
