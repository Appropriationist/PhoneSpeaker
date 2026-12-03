# 贡献指南

感谢你对 PhoneSpeaker 的兴趣！这个项目欢迎任何形式的贡献。

## 最有价值的贡献

### 1. 设备兼容性测试

这是目前最缺的。我只在一台索尼 XQ-AS72（Android 12）上测过。

如果你有其他设备，请测试并反馈：

| 需要的信息 | 获取方式 |
|---|---|
| 手机型号 | 设置 → 关于手机 |
| Android 版本 | 设置 → 关于手机 |
| 是否发现电脑 | APP 里是否列出 |
| 延迟数值 | APP 主界面显示的数字 |
| 息屏是否继续 | 锁屏 3 分钟后确认 |
| 遇到的问题 | 截图或 logcat |

**提交方式**：开一个 Issue，标题格式 `[设备] 小米 13 / Android 14`

### 2. Bug 报告

请包含：

```
1. 复现步骤
2. 期望行为 vs 实际行为
3. 电脑端「遇到问题？」生成的诊断文本（关键）
4. 手机端 logcat：adb logcat -s PhoneSpeaker:*
```

### 3. 代码贡献

**PC 端（C#）**

```bash
cd pc
dotnet build PhoneSpeaker.csproj -c Release
```

主要文件：

| 文件 | 作用 |
|---|---|
| `AudioPipeline.cs` | WASAPI loopback 抓取 |
| `AudioServer.cs` | HTTP + WebSocket 服务 |
| `BeaconBroadcaster.cs` | UDP 自动发现 |
| `MainForm.cs` | 主界面 |
| `Diagnostics.cs` | 诊断报告生成 |

**手机端（Kotlin）**

```bash
cd android  # 实际在 app/
./gradlew assembleRelease
```

| 文件 | 作用 |
|---|---|
| `AudioService.kt` | 前台服务 + AudioTrack 播放 |
| `Discovery.kt` | UDP 广播监听 |
| `MainActivity.kt` | 主界面 |
| `GuideActivity.kt` | 首次向导 |

## 代码风格

- **C#**：跟随现有风格，用 `var`，命名用 PascalCase / camelCase
- **Kotlin**：官方风格，4 空格缩进

## 特别需要帮助的方向

- [ ] **iPhone 支持** — 需要 Objective-C 音频栈（AVAudioEngine）
- [ ] **macOS 支持** — 需要 CoreAudio loopback（BlackHole 或 virtuadriver）
- [ ] **时钟漂移补偿** — 长时间播放时两端晶振差异会导致缓冲累积
- [ ] **多设备同步播放** — 目前多台手机会有各自独立延迟

## 提交 PR 之前

1. 确保能编译
2. 如果是 UI 改动，附截图
3. 如果是功能改动，说明使用场景
4. 不要提交 `release/`、`*.keystore`、`local.properties`

## 交流

- Bug / 功能请求：[Issues](https://github.com/Appropriationist/PhoneSpeaker/issues)
- 安全问题：请私信，不要公开 Issue

## 协议

提交的代码将以 [PolyForm Noncommercial 1.0.0](LICENSE) 协议发布（源码公开，禁止商业使用）。
