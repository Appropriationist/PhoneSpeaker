using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace PhoneSpeaker;

/// <summary>
/// 主窗口：完整的软件界面。
/// 关闭 = 最小化到托盘（可设置真正退出），最小化也进托盘。
/// </summary>
internal sealed class MainForm : Form
{
    // 布局常量：所有控件按这个坐标系摆放，AutoScaleMode=None 保证不会被 DPI 缩放打乱
    private const int LayoutW = 520;
    private const int LayoutH = 580;

    private readonly AudioPipeline _audio;
    private readonly AudioServer _server;
    private readonly string _url;

    private readonly Label _lblDevice = new();
    private readonly Label _lblClients = new();
    private readonly Label _lblLink = new();
    private readonly Label _lblRate = new();
    private readonly Label _lblBuf = new();
    private readonly Label _lblUrl = new();
    private readonly Label _lblVolume = new();
    private readonly TrackBar _volume = new();
    private readonly Button _btnToggle = new();
    private readonly Button _btnOpen = new();
    private readonly Button _btnCopy = new();
    private readonly Button _btnHide = new();
    private readonly CheckBox _chkAutostart = new();
    private readonly CheckBox _chkCloseToTray = new();
    private readonly LevelMeter _meter = new();
    private readonly System.Windows.Forms.Timer _timer;

    private long _lastCaptured;
    private double _kbps;
    private long _lastSent;
    private double _sentKbps;
    private long _lastLinkProbeMs;
    private string _cachedLinkText = "—";
    private Color _cachedLinkColor = Color.FromArgb(125, 135, 152);
    // 恢复设置期间抑制控件事件，避免「恢复状态」被当成「用户操作」
    private bool _loading;
    private bool _enabled = true;
    private bool _reallyExit;

    public MainForm(AudioPipeline audio, AudioServer server, string url)
    {
        _audio = audio;
        _server = server;
        _url = url;

        Text = "手机音响";
        ClientSize = new Size(LayoutW, LayoutH);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.FromArgb(15, 18, 25);
        ForeColor = Color.FromArgb(232, 237, 247);
        Font = new Font("Microsoft YaHei UI", 9.5f);
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }

        BuildUi();

        _timer = new System.Windows.Forms.Timer { Interval = 500 };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();

        // 从保存的设置恢复
        LoadSettings();
        ApplyVolume(_volume.Value, save: false);
        Tick();
    }

    private void BuildUi()
    {
        var accent = Color.FromArgb(56, 224, 168);
        var dim = Color.FromArgb(125, 135, 152);
        var card = Color.FromArgb(20, 24, 33);

        // ── 标题 ──
        var title = new Label
        {
            Text = "手机音响",
            Font = new Font("Microsoft YaHei UI", 17f, FontStyle.Bold),
            ForeColor = Color.White,
            Location = new Point(24, 20),
            AutoSize = true
        };
        Controls.Add(title);

        var sub = new Label
        {
            Text = "把手机变成电脑的音响 · 低延迟音频桥",
            Font = new Font("Microsoft YaHei UI", 9f),
            ForeColor = dim,
            Location = new Point(26, 56),
            AutoSize = true
        };
        Controls.Add(sub);

        // ── 开关按钮（大） ──
        _btnToggle.Size = new Size(472, 64);
        _btnToggle.Location = new Point(24, 92);
        _btnToggle.FlatStyle = FlatStyle.Flat;
        _btnToggle.FlatAppearance.BorderSize = 0;
        _btnToggle.BackColor = Color.FromArgb(18, 59, 49);
        _btnToggle.ForeColor = accent;
        _btnToggle.Font = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold);
        _btnToggle.Text = "手机输出：已开启";
        _btnToggle.Cursor = Cursors.Hand;
        _btnToggle.Click += (_, _) => ToggleOutput();
        Controls.Add(_btnToggle);

        // ── 状态卡片 ──
        var pnl = new Panel
        {
            Location = new Point(24, 172),
            Size = new Size(472, 190),
            BackColor = card
        };
        Controls.Add(pnl);

        int y = 14;
        AddRow(pnl, "播放设备", _lblDevice, ref y, dim);
        AddRow(pnl, "手机连接", _lblClients, ref y, dim);
        AddRow(pnl, "当前链路", _lblLink, ref y, dim);
        AddRow(pnl, "传输速率", _lblRate, ref y, dim);
        AddRow(pnl, "手机侧待播", _lblBuf, ref y, dim);

        _meter.Location = new Point(16, 146);
        _meter.Size = new Size(440, 32);
        _meter.BackColor = card;
        pnl.Controls.Add(_meter);

        // ── 音量 ──
        var volTitle = new Label
        {
            Text = "音量",
            ForeColor = dim,
            Location = new Point(24, 378),
            AutoSize = true
        };
        Controls.Add(volTitle);

        _lblVolume.Text = "100%";
        _lblVolume.ForeColor = accent;
        _lblVolume.Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
        _lblVolume.Location = new Point(440, 377);
        _lblVolume.AutoSize = true;
        _lblVolume.TextAlign = ContentAlignment.MiddleRight;
        Controls.Add(_lblVolume);

        _volume.Minimum = 0;
        _volume.Maximum = 200;
        _volume.Value = 100;
        _volume.TickFrequency = 25;
        _volume.Location = new Point(20, 398);
        _volume.Size = new Size(480, 45);
        _volume.BackColor = BackColor;
        _volume.ValueChanged += (_, _) => ApplyVolume(_volume.Value, save: false);
        Controls.Add(_volume);

        // ── 地址 ──
        var urlTitle = new Label
        {
            Text = "手机打开这个地址",
            ForeColor = dim,
            Location = new Point(24, 450),
            AutoSize = true
        };
        Controls.Add(urlTitle);

        _lblUrl.Text = _url;
        _lblUrl.ForeColor = accent;
        _lblUrl.Font = new Font("Consolas", 11f, FontStyle.Bold);
        _lblUrl.Location = new Point(26, 472);
        _lblUrl.AutoSize = true;
        Controls.Add(_lblUrl);

        // ── 底部按钮 ──
        MakeButton(_btnOpen, "打开播放页", 24, 504, 140);
        _btnOpen.Click += (_, _) => OpenUrl();
        Controls.Add(_btnOpen);

        MakeButton(_btnCopy, "复制地址", 172, 504, 120);
        _btnCopy.Click += (_, _) => CopyUrl();
        Controls.Add(_btnCopy);

        // 诊断：出问题时一键生成可粘贴给 AI 的报告
        var btnDiag = new Button();
        MakeButton(btnDiag, "遇到问题？", 300, 504, 96);
        btnDiag.Click += (_, _) => ShowDiagnostics();
        Controls.Add(btnDiag);

        MakeButton(_btnHide, "最小化", 404, 504, 92);
        _btnHide.Click += (_, _) => HideToTray();
        Controls.Add(_btnHide);

        // ── 设置 ──
        _chkAutostart.Text = "开机自动启动";
        _chkAutostart.ForeColor = dim;
        _chkAutostart.Location = new Point(26, 548);
        _chkAutostart.AutoSize = true;
        _chkAutostart.FlatStyle = FlatStyle.Flat;
        _chkAutostart.CheckedChanged += (_, _) =>
        {
            // LoadSettings 恢复勾选状态时也会触发这个事件。
            // 不拦掉的话，每次打开窗口都会去写一遍注册表，
            // 在没有写权限的环境里就会弹「设置开机启动失败」。
            if (_loading) return;
            SetAutostart(_chkAutostart.Checked);
        };
        Controls.Add(_chkAutostart);

        _chkCloseToTray.Text = "关闭时最小化到托盘";
        _chkCloseToTray.ForeColor = dim;
        _chkCloseToTray.Location = new Point(200, 548);
        _chkCloseToTray.AutoSize = true;
        _chkCloseToTray.FlatStyle = FlatStyle.Flat;
        _chkCloseToTray.Checked = true;
        Controls.Add(_chkCloseToTray);
    }

    private void MakeButton(Button b, string text, int x, int y, int w)
    {
        b.Text = text;
        b.Location = new Point(x, y);
        b.Size = new Size(w, 34);
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderColor = Color.FromArgb(45, 52, 68);
        b.BackColor = Color.FromArgb(24, 29, 40);
        b.ForeColor = Color.FromArgb(210, 218, 232);
        b.Cursor = Cursors.Hand;
    }

    private static void AddRow(Panel p, string label, Label value, ref int y, Color dim)
    {
        var l = new Label
        {
            Text = label,
            ForeColor = dim,
            Location = new Point(16, y),
            AutoSize = true
        };
        p.Controls.Add(l);

        value.Text = "—";
        value.ForeColor = Color.FromArgb(232, 237, 247);
        value.Location = new Point(120, y);
        value.Size = new Size(336, 20);
        value.TextAlign = ContentAlignment.MiddleRight;
        value.AutoEllipsis = true;
        p.Controls.Add(value);

        y += 26;
    }

    /// <summary>
    /// 显示「音频实际走的那条链路」：来自在线 WebSocket 的本机端点地址，
    /// 不是"看到一块 USB 网卡就算 USB 直连"。以前只要 USB 共享开着，
    /// 即使手机还在走 WiFi，界面也会显示 USB 直连，属于误导。
    /// 遍历网卡开销较大，由 Tick 限流到每 3 秒一次。
    /// </summary>
    private (string text, Color color) ProbeLinkTextCore()
    {
        var real = _server.LinkLabel;
        if (!string.IsNullOrEmpty(real))
        {
            var isUsb = real.StartsWith("USB", StringComparison.Ordinal);
            // real 形如 "USB (192.168.104.10)" / "WiFi (192.168.5.5)"
            return (isUsb ? "USB 直连 " + real[3..].TrimStart() : real,
                    isUsb ? Color.FromArgb(56, 224, 168) : Color.FromArgb(200, 210, 225));
        }
        return ("未连接", Color.FromArgb(125, 135, 152));
    }

    private void ProbeLinkText()
    {
        var (text, color) = ProbeLinkTextCore();
        _cachedLinkText = text;
        _cachedLinkColor = color;
    }

    private void Tick()
    {
        var dev = _audio.DeviceName;
        _lblDevice.Text = dev.Length > 42 ? dev[..42] + "…" : dev;

        int c = _server.ClientCount;
        _lblClients.Text = c > 0 ? $"{c} 台在线" : "未连接";
        _lblClients.ForeColor = c > 0 ? Color.FromArgb(56, 224, 168) : Color.FromArgb(255, 182, 72);

        // 网卡枚举要遍历 NetworkInterface.GetAllNetworkInterfaces() 并查 IP 属性，
        // 是个开销不小的系统调用。原来每 500ms 在 UI 线程跑两次，会持续占用 CPU。
        // 改成每 3 秒刷新一次，其余时候复用上次结果。
        if (Environment.TickCount64 - _lastLinkProbeMs > 3000)
        {
            _lastLinkProbeMs = Environment.TickCount64;
            ProbeLinkText();
        }
        _lblLink.Text = _cachedLinkText;
        _lblLink.ForeColor = _cachedLinkColor;

        long now = Interlocked.Read(ref _audio.BytesCaptured);
        // 必须用 long 相减：BytesCaptured 是 long，转 int 后约 3 小时就会溢出成负数，
        // 导致速率显示错乱、电平表乱跳。
        _kbps = (now - _lastCaptured) * 2.0 / 1024.0;
        _lastCaptured = now;

        // 「传输速率」显示的是真实发送出去的字节（TotalSent），
        // 不是电脑采集了多少。手机输出关闭时不发数据，这里就显示 idle，
        // 不会出现「已经关闭还在跑 188 KB/s」的误导。
        long sent = Interlocked.Read(ref _server.TotalSent);
        _sentKbps = (sent - _lastSent) * 2.0 / 1024.0;
        _lastSent = sent;
        // Opus 协商成功后，同样听感下这里会从 ~188 KB/s 掉到 ~16 KB/s。
        // 标出编码器，用户一眼能看出带宽是省下来的、不是音质被砍了。
        var codec = _server.PhoneCodec;
        _lblRate.Text = _sentKbps > 1
            ? $"{_sentKbps:F0} KB/s" + (codec == "opus" ? " · Opus" : "")
            : "idle";
        _kbps = _sentKbps;

        // 手机回传的「手机侧待播」= 解码抖动环 + AudioTrack 队列 + 系统管线基础延迟。
        // 不含 PC 抓取/编码/传输（那部分另外约 15~20ms），标签不写成「端到端」以免夸大。
        var phoneLat = _server.PhoneLatencyMs;
        if (phoneLat > 0 && (DateTime.UtcNow - _server.LastLatencyUpdate).TotalSeconds < 3)
        {
            // 手机侧待播 = 解码抖动环 + AudioTrack/HAL 在途（AudioTimestamp 校准）。
            // 不含 PC 抓取、USB 传输和 DAC 之后的时间。
            _lblBuf.Text = $"{phoneLat} ms (环{_server.PhoneRingMs}+轨{_server.PhoneQueueMs})";
            _lblBuf.ForeColor = phoneLat < 60 ? Color.FromArgb(56, 224, 168)
                             : phoneLat < 110 ? Color.FromArgb(255, 182, 72)
                             : Color.FromArgb(255, 110, 110);
        }
        else
        {
            var rs = _server.RingStats();
            _lblBuf.Text = _server.IsFlowing
                ? $"~{Math.Max(0, rs.med)} ms"
                : "—";
            _lblBuf.ForeColor = Color.FromArgb(232, 237, 247);
        }

        // 电平表只在数值真正变化时重绘。静音时 _kbps 恒为 0，
        // 原来无条件 Invalidate 会每秒触发两次全控件重绘，白白烧 CPU。
        if (Math.Abs(_kbps - _meter.Value) > 0.5)
        {
            _meter.Value = _kbps;
            _meter.Invalidate();
        }

        _lblUrl.Text = _url;
    }

    private void ToggleOutput()
    {
        _enabled = !_enabled;
        _server.SetMuted(!_enabled);
        _btnToggle.Text = _enabled ? "手机输出：已开启" : "手机输出：已关闭";
        _btnToggle.BackColor = _enabled ? Color.FromArgb(18, 59, 49) : Color.FromArgb(45, 30, 30);
        _btnToggle.ForeColor = _enabled ? Color.FromArgb(56, 224, 168) : Color.FromArgb(255, 110, 110);
    }

    /// <summary>供托盘菜单调用。</summary>
    public void ToggleFromTray() => ToggleOutput();

    private void ApplyVolume(int v, bool save)
    {
        _lblVolume.Text = v == 0 ? "静音" : v + "%";
        _server.SetVolume(v);
        if (v > 0 && !_enabled) ToggleOutput();
        if (save) { }
    }

    private void OpenUrl()
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_url) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show("打开失败：" + ex.Message, "手机音响"); }
    }

    private void CopyUrl()
    {
        try
        {
            Clipboard.SetText(_url);
            _btnCopy.Text = "已复制 ✓";
            var t = new System.Windows.Forms.Timer { Interval = 1500 };
            t.Tick += (_, _) => { _btnCopy.Text = "复制地址"; t.Stop(); t.Dispose(); };
            t.Start();
        }
        catch { }
    }

    private void HideToTray()
    {
        Hide();
        if (Owner is not null) return;
    }

    /// <summary>生成诊断报告，用户可一键复制粘贴给 AI。</summary>
    private void ShowDiagnostics()
    {
        var report = Diagnostics.Build(_audio, _server, _url);

        using var dlg = new Form
        {
            Text = "遇到问题？复制下面这段，发给豆包 / 任何 AI",
            Size = new Size(660, 560),
            StartPosition = FormStartPosition.CenterParent,
            BackColor = Color.FromArgb(15, 18, 25),
            ForeColor = Color.FromArgb(232, 237, 247),
            Font = new Font("Microsoft YaHei UI", 9.5f),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false
        };

        var tip = new Label
        {
            Text = "把下面这段完整复制，粘贴到豆包 / 微信 / 任何 AI 对话框，它就能帮你判断。",
            Location = new Point(16, 12),
            Size = new Size(620, 36),
            ForeColor = Color.FromArgb(125, 135, 152)
        };
        dlg.Controls.Add(tip);

        var box = new TextBox
        {
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            ReadOnly = true,
            Text = report,
            Location = new Point(16, 52),
            Size = new Size(620, 400),
            BackColor = Color.FromArgb(20, 24, 33),
            ForeColor = Color.FromArgb(200, 210, 225),
            Font = new Font("Consolas", 9.5f),
            BorderStyle = BorderStyle.None
        };
        dlg.Controls.Add(box);

        var btnCopy = new Button
        {
            Text = "复制这段文字",
            Location = new Point(16, 468),
            Size = new Size(300, 40),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(18, 59, 49),
            ForeColor = Color.FromArgb(56, 224, 168),
            Font = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold)
        };
        btnCopy.FlatAppearance.BorderSize = 0;
        btnCopy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(report);
                btnCopy.Text = "已复制 ✓  现在粘贴给 AI";
            }
            catch (Exception ex)
            {
                MessageBox.Show("复制失败：" + ex.Message);
            }
        };
        dlg.Controls.Add(btnCopy);

        var btnClose = new Button
        {
            Text = "关闭",
            Location = new Point(330, 468),
            Size = new Size(120, 40),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(24, 29, 40),
            ForeColor = Color.FromArgb(180, 190, 205)
        };
        btnClose.FlatAppearance.BorderColor = Color.FromArgb(45, 52, 68);
        btnClose.Click += (_, _) => dlg.Close();
        dlg.Controls.Add(btnClose);

        dlg.ShowDialog(this);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_reallyExit && _chkCloseToTray.Checked && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }
        base.OnFormClosing(e);
    }

    public void ReallyExit()
    {
        _reallyExit = true;
        _timer.Stop();
        Close();
    }

    private void LoadSettings()
    {
        _loading = true;
        try
        {
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\PhoneSpeaker");
                if (k != null)
                {
                    _volume.Value = Math.Clamp((int)(k.GetValue("Volume") ?? 100), 0, 200);
                    _chkCloseToTray.Checked = (int)(k.GetValue("CloseToTray") ?? 1) == 1;
                }
            }
            catch { }

            _chkAutostart.Checked = AutostartEnabled();
        }
        finally
        {
            _loading = false;
        }
    }

    private void SaveSettings()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                @"Software\PhoneSpeaker");
            k.SetValue("Volume", _volume.Value);
            k.SetValue("CloseToTray", _chkCloseToTray.Checked ? 1 : 0);
        }
        catch { }
    }

    private static bool AutostartEnabled()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run");
            if (k?.GetValue("PhoneSpeaker") != null) return true;
        }
        catch { }

        // 注册表里没有时，再查计划任务（兜底方案）
        return Installer.TaskExists();
    }

    private void SetAutostart(bool on)
    {
        // 先尝试注册表 Run（最简单，当前用户级，不需要管理员）
        if (TrySetAutostartRegistry(on))
        {
            _chkAutostart.Checked = on;
            return;
        }

        // 注册表写不进去（被安全软件/组策略限制），退到计划任务
        bool ok = on ? Installer.InstallQuiet() : Installer.UninstallQuiet();
        if (ok)
        {
            _chkAutostart.Checked = AutostartEnabled();
            return;
        }

        // 两条路都不通：静默把勾选状态还原，不弹框打断用户。
        // 具体原因写进日志，排查时看得到。
        Debug.WriteLine($"[PhoneSpeaker] 开机自启设置失败（on={on}）");
        _loading = true;
        try { _chkAutostart.Checked = AutostartEnabled(); }
        finally { _loading = false; }
    }

    private static bool TrySetAutostartRegistry(bool on)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (k == null) return false;

            if (on)
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return false;
                k.SetValue("PhoneSpeaker", "\"" + exe + "\"");
            }
            else
            {
                k.DeleteValue("PhoneSpeaker", throwOnMissingValue: false);
            }
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[PhoneSpeaker] 写 Run 键失败: " + ex.Message);
            return false;
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        SaveSettings();
        base.OnFormClosed(e);
    }

    /// <summary>简单的速率条控件。</summary>
    private sealed class LevelMeter : Control
    {
        public double Value;
        private const double Max = 220;

        // 画笔缓存：原来每次 OnPaint 都 new 46 个 SolidBrush，
        // 每秒重绘 2 次就是 92 个 GDI 对象/秒，会推高 GC 和句柄开销。
        private static readonly SolidBrush OnBrush = new(Color.FromArgb(56, 224, 168));
        private static readonly SolidBrush OffBrush = new(Color.FromArgb(38, 45, 58));

        public LevelMeter()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint
                     | ControlStyles.UserPaint, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            // 矩形填充不需要抗锯齿，关掉能省不少 CPU
            g.SmoothingMode = SmoothingMode.None;
            int bars = 46, gap = 2;
            float bw = (Width - (bars - 1) * gap) / (float)bars;
            double frac = Math.Clamp(Value / Max, 0, 1);
            int lit = (int)Math.Round(frac * bars);

            for (int i = 0; i < bars; i++)
            {
                float x = i * (bw + gap);
                bool on = i < lit;
                float h = on ? Height - 6 : 6;
                g.FillRectangle(on ? OnBrush : OffBrush, x, Height - h, bw, h);
            }
        }

        protected override void Dispose(bool disposing)
        {
            // 静态画刷归进程所有，不在这里释放
            base.Dispose(disposing);
        }
    }
}
