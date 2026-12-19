# 手机音响 · PhoneSpeaker

把手机变成电脑的音响。**局域网 / USB 直连，无需云端。实测手机侧待播约 25–45ms（不含 PC 抓取、传输与 DAC 之后），详见下方"延迟与音质"一节。**

> Turn your phone into a PC speaker over your local network. No cloud, no accounts, no telemetry. ~20-30 ms end-to-end latency.

## 下载

| 平台 | 文件 | 大小 |
|---|---|---|
| **Windows** | [⬇️ PhoneSpeaker.exe](https://github.com/Appropriationist/PhoneSpeaker/releases/download/v1.2.8/PhoneSpeaker.exe) | 1.64 MB |
| **Android** | [⬇️ PhoneSpeaker.apk](https://github.com/Appropriationist/PhoneSpeaker/releases/download/v1.2.8/PhoneSpeaker.apk) | 5.25 MB |

> 两个都要下载。电脑装 exe，手机装 apk。

---

## 特性

| | |
|---|---|
| **低延迟** | USB 下实测手机侧待播 25–45ms（v1.2.8 按播放头节流，较此前约 130ms 明显下降）；老版本自动兼容裸 PCM |
| **零配置** | 电脑自动广播，手机自动发现，点一下就连 |
| **息屏不断** | 原生 AudioTrack + 前台服务，锁屏照常播放 |
| **开机自启** | 电脑端注册表 / 手机端 BOOT_COMPLETED |
| **双向音量** | 电脑调音量，手机同步 |
| **实时延迟显示** | 手机回传真实缓冲延迟，电脑主界面实时显示 |
| **USB 优先** | 插线并开启 USB 网络共享后，自动经 USB 通道传输，不占 WiFi / 宽带上传；USB 下自动走无损 PCM |
| **完全本地** | 音频数据永不离开局域网 |
| **GPL-3.0 协议** | 自由使用、修改、分发；改了再分发必须同样开源 |

---

## 快速开始

### 第 1 步：电脑端

1. 下载 `PhoneSpeaker.exe`
2. 双击运行（首次会弹防火墙授权，点「允许」）
3. 托盘出现绿色喇叭图标 = 已就绪

### 第 2 步：手机端

1. 下载 `PhoneSpeaker.apk`
2. 安装（会提示「未知来源」，允许即可）
3. 打开 App

### 第 3 步：连接

打开手机 App 后，会自动搜索局域网里的电脑：

```
可连接的电脑
  DESKTOP-286Q1GL (192.168.5.5:8765)   ← 点这里
```

点一下就开始播放。

**如果搜不到**，点「找不到？手动输入地址」，填入电脑主界面显示的 IP。

---

## 首次使用常见问题

### 手机搜不到电脑？

按顺序检查：

1. **手机和电脑是否连同一个 WiFi？**
   手机设置 → WLAN，看连的是哪个网络名。
   电脑上 `ipconfig` 看 IP 是不是 `192.168.x.x`，网段要一致。

2. **路由器开了 AP 隔离？**
   部分路由器的「访客网络」会隔离设备。换成主 WiFi 试试。

3. **Windows 防火墙拦了？**
   第一次运行 exe 时会弹窗，必须点「允许访问」。
   如果点过「取消」，去「Windows Defender 防火墙 → 允许应用通过防火墙」里手动勾选。

4. **手机装了代理？**
   如果手机 WiFi 设置了代理，会拦截局域网访问。
   设置 → WLAN → 长按当前网络 → 修改网络 → 代理 → 无。

### 连上了但没声音？

1. 检查电脑音量不是 0
2. 检查手机媒体音量不是 0
3. 电脑主界面点「遇到问题？」→ 复制诊断信息 → 发给 AI

### 声音卡顿 / 电音？

1. 离路由器近一点（5GHz 比 2.4GHz 稳）
2. 关闭手机上其他占网速的 App
3. 用 USB 网络共享（手机 USB 连电脑 → 开启网络共享）

### 想让声音只走 USB、完全不占 WiFi / 宽带上传？

1. 手机用数据线连电脑，在手机通知里打开「USB 网络共享」（部分机型在 设置 → 热点与网络）。
2. 电脑端 v1.2.7 起：发现列表里 USB 候选排最前；手机若开着 v1.2.7 且当前连的是这台电脑的 WiFi，会自动切到 USB 通道，并把地址记住；拔掉 USB 后自动退回 WiFi 候选。
3. 电脑主界面「当前链路」显示的是**音频实际走的那条路**：`USB 直连 (192.168.104.10)` 就说明数据在走 USB 网卡；`以太网 (192.168.5.5)` 表示还在走 WiFi 路由。以这一行（或 `/health` 的 `link`）为准，不要只看 USB 网卡是否存在。
4. 物理上这是 USB 上的 RNDIS 虚拟网卡 + TCP，不是 USB 声卡；Windows 的「以太网 3（Remote NDIS）」会统计这些字节，但它只在数据线内部，不经过路由器，也不消耗 3 Mbps 的上传带宽。

### 延迟与音质，到底是多少？（v1.2.8 实测）

- **显示口径**：主界面「手机侧待播」= 手机解码抖动环 + AudioTrack/HAL 中尚未播放的数据（用 `AudioTrack.getTimestamp` 校准），**不含** PC 抓取/编码/USB 传输，也不含 DAC 之后的放大与扬声器。
- **本机实测**（Xperia XQ-AS72 + Windows + USB 网络共享，PCM 48kHz/16bit）：
  - 手机侧待播：连续播放中 **25–45ms**（常见 25–35ms）；这是 v1.2.8 按播放头节流后的数值。
  - 旧版 v1.2.7：AudioFlinger 实测 AudioTrack 内积压约 112–126ms，界面却只显示 21ms —— 那是旧公式漏算，v1.2.8 已修正统计与水位。
  - 手机系统的 `AudioTrack.getLatency()` 在本机报告 128ms，但 AudioTimestamp/AudioFlinger 轨道表显示实际在途 28–35ms；两者矛盾，界面采用时间戳口径，128ms 只保留在 `/health` 的 `phoneBaseMs` 供对照。
- **音质**：USB 连接默认走裸 PCM（不经 Opus 有损压缩），WiFi 连接走 Opus 128kbps（有损，约 16KB/s）。低音量时用浮点缩放 + TPDF 抖动。**没有做无损测量仪器验证**；源头超过 48kHz/16bit 或声卡混音采样率不是 48k 时，PC 端线性重采样会损失高频。
- **欠载**：`/health` 的 `phoneHwUnder`（`AudioTrack.getUnderrunCount`）在完全空闲时也会每秒增加约 6–19 次，不能单独当作卡顿证据；`phoneUnder` 是 App 自己统计的"约 100ms 无数据可播"次数。

### 息屏后断了？

1. 手机设置 → 应用 → 手机音响 → 电池 → **不受限制**
2. 手机会员管理里把「手机音响」加入白名单

---

## 用 AI 排查（推荐）

这个软件内置了诊断功能。遇到任何问题：

```
电脑主界面 → 点「遇到问题？」→ 点「复制这段文字」
→ 粘贴到豆包 / 微信 / ChatGPT / 任何 AI
```

生成的文本长这样：

```
我在用「手机音响」这个软件，把电脑声音传到手机播放，现在不能用了。

【自动诊断信息】
- 电脑系统：Microsoft Windows NT 10.0.26100.0
- 软件版本：1.0.0
- 电脑 IP：192.168.5.5
- 监听端口：8765
- 服务状态：运行中，正在抓取音频
- 已抓取音频：892 MB
- 手机连接数：0 台（关键：现在是 0，说明手机没连上）
- 音频缓冲：中位 20 ms，p95 32 ms

【请帮我判断】
以上信息里，最可能是什么原因导致手机听不到声音？我应该按什么顺序排查？
```

AI 拿到这些真实数据，能给出比猜准得多的答案。

---

## 技术原理

```
电脑端                                       手机端
┌──────────────────┐                  ┌──────────────────┐
│ WASAPI Loopback  │                  │ WebSocket 接收     │
│ 抓系统音频        │                  │        ↓          │
│       ↓          │   WebSocket      │ 环形缓冲 (60ms)    │
│ 转 48k/16bit     │ ───────────────► │        ↓          │
│       ↓          │  Opus ≈16KB/s    │ AudioTrack 播放    │
│ 环形缓冲 (60ms)   │                  │ (LOW_LATENCY)    │
│       ↓          │                  │        ↓          │
│ 10ms 分片发送     │                  │ 扬声器 / 耳机      │
└──────────────────┘                  └──────────────────┘
        ↓                                      ↓
   UDP 广播 (47800) ──自动发现──►        收到 → 显示列表
```

**为什么延迟这么低：**
- 跳过内核驱动（对比 Scream 要装虚拟声卡）
- Opus 编码用 Concentus（纯 C#，实测 91× 实时，单核约 1%），
  手机端用 libopus 解码；10ms 一帧，编码器 lookahead 仅 6.5ms
- 手机端连的是旧版 PC（hello 里没有 `codec:opus`）时自动退回裸 PCM，协议向后兼容
- 三层缓冲全部压到 60ms 以内
- 手机端 AudioTrack 用 `PERFORMANCE_MODE_LOW_LATENCY`

**为什么不电音：**
- 音频写入线程 `THREAD_PRIORITY_URGENT_AUDIO`
- 严格按 4 字节帧对齐（16bit 立体声）
- 空缓时写静音保持 FIFO 不断流

---

## 与同类产品对比

| | PhoneSpeaker | AudioRelay | Wireless_Bark |
|---|---|---|---|
| 延迟（手机侧待播） | **25–45ms（USB 实测）** | ~50ms | 25–40ms (USB) |
| 压缩 | USB 裸 PCM；WiFi Opus 128kbps | Opus 有损 | 无 |
| 自动发现 | ✅ UDP 广播 | ✅ | ✅ |
| 免费 | ✅ 完全免费 | 部分功能收费 | ✅ |
| 开源 | ✅ GPL-3.0 | ❌ | ❌ |
| 息屏播放 | ✅ | ✅ | ✅ |
| 手机当麦克风 | ❌ | ✅ | ❌ |
| 多设备同时播放 | ⚠️ 支持但未优化 | 付费版 | ❌ |

---

## 已知限制

- **仅支持 Android**（iOS 需要完全不同的音频架构）
- **必须同一局域网**（不支持跨互联网）
- **电脑端仅 Windows**（WASAPI loopback 是 Windows 特有）
- **手机接电话时会暂停播放**（Android 音频焦点机制）
- **多设备同时播放未优化**（会有各自独立的延迟）

---

## 开发

### 环境要求

- Windows 10/11
- .NET 8 SDK（PC 端）
- JDK 17+ / Android SDK / NDK（手机端）

### 编译电脑端

```bash
cd pc
dotnet build PhoneSpeaker.csproj -c Release
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o dist
```

### 编译手机端

```bash
cd android
./gradlew assembleRelease
# 输出：app/build/outputs/apk/release/app-release.apk
```

### 签名

需要自己的 keystore：

```bash
keytool -genkeypair -v -keystore release.keystore -alias phonespeaker \
  -keyalg RSA -keysize 2048 -validity 10000
```

在 `app/build.gradle.kts` 的 `signingConfigs` 里填入密钥信息。

---

## 贡献

欢迎提 Issue 和 PR。

特别需要的帮助：
- 不同手机型号的兼容性测试
- iPhone 支持（需要 Objective-C 音频栈）
- macOS 支持（需要 CoreAudio loopback）

---

## 协议

[**GNU General Public License v3.0**](LICENSE) — 自由软件。随便用、随便改、随便分发，但**改了再分发必须同样开源**。

具体说清楚：

- ✅ **可以用**：自己听歌、看电影、打游戏；改代码自己用；fork 出去做自己的版本；公司内部使用；放进自己的发行版或应用商店（附上源码即可）。
- ✅ **可以卖**：原版或改过的都能卖，但必须把完整源码一起给买家，并且同样按 GPL-3.0 授权。
- ❌ **不可以**：改完闭源拿去卖；把代码塞进闭源产品里；去掉版权声明；用专利去起诉本项目。
- 📩 如果你只是想要个能用的东西，不用管这些，直接下载就行。

> **官方发布渠道只有本仓库的 [Releases](https://github.com/Appropriationist/PhoneSpeaker/releases)。**
> 第三方分发的安装包与本项目无关，请只从上面的链接下载。

补充两点：

- 项目名称「PhoneSpeaker / 手机音响」和图标不在授权范围内，fork 或二次分发请换一个名字，别让人误以为是官方版本。
- 分发时必须保留 `LICENSE` 里的版权声明和免责声明，见 [NOTICE](NOTICE)。

> 为什么选 GPL-3.0：这一类项目（[Sunshine](https://github.com/LizardByte/Sunshine)、[snapcast](https://github.com/snapcast/snapcast)、[moonlight-qt](https://github.com/moonlight-stream/moonlight-qt)）基本都是 GPL-3.0。copyleft 保证改过的东西必须回馈社区，不会被谁改一改就闭源卖钱。

---

## 致谢

- [NAudio](https://github.com/naudio/NAudio) — Windows 音频（MIT）
- [QRCoder](https://github.com/codebude/QRCoder) — 二维码生成（MIT）
- [OkHttp](https://square.github.io/okhttp/) — WebSocket 客户端（Apache-2.0）
- AndroidX / Material Components — 界面组件（Apache-2.0）
- 参考了 [Scream](https://github.com/duncanthrax/scream) 的 PCM 网络传输思路（但没用它，因为它需要内核驱动）
