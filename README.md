# ConfAudioHub — Windows 多路蓝牙、Jabra 全向麦与虚拟声卡会议调音台 (v0.7.0-stage3)

[![Release](https://img.shields.io/github/v/release/FJLYLeoQiu/ConfAudioHub?color=22c55e&label=Download)](https://github.com/FJLYLeoQiu/ConfAudioHub/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0ea5e9)](#快速开始-windows-11--10)
[![Stack](https://img.shields.io/badge/.NET%208-WPF%20%2B%20NAudio%20WASAPI-6366f1)](#核心能力-v070-stage3)
![ConfAudioHub Architecture Overview](docs/images/微信图片_2026-12-11_113452_980.png)
![ConfAudioHub Architecture Overview](docs/images/architecture.svg)

原生 Windows 10/11 桌面应用（C# .NET 8 WPF + NAudio WASAPI），专为 **多台 Jabra Speak 750 全向麦 + 多副入耳式蓝牙耳机 + 3.5mm 现场调音台音响** 的混合会场打造，将多路物理音频统一汇总为虚拟声卡接入腾讯会议 / Zoom / Teams。

> 💡 **免编译直接用**：前往 [**Releases 最新版本**](https://github.com/FJLYLeoQiu/ConfAudioHub/releases/latest) 下载 `ConfAudioHub-win-x64.zip`，解压双击 `ConfAudioHub.exe` 即可运行（无需安装 .NET SDK 或 Visual Studio）。

## 核心能力 (v0.7.0-stage3)

- **V0.7 智能拾音与主持人动态跟踪（阶段二 + 阶段三，可随时一键回退经典 Dugan）**：
  - **双轨声学质量与缓冲监控**：在 10ms 实时路径中无锁区分 AEC/AGC 前原始物理拾音质量（`RawMicQuality`）与处理后输出质量（`ProcessedAudioQuality`），分离信号健康分与有效语音分，同步监测单设备缓冲稳定性与长期到达速率偏差。
  - **智能选麦、防乒乓切换与多人双讲保护 (`SmartPickupCoordinator`)**：基于原始物理拾音质量进行主麦锁定与主持人走动跨麦平滑接力（含迟滞、确认窗、最小保持时间与主麦故障 0ms 瞬时切换），多人同时发言时自动启用 `CoSpeaker` 协同增益共享，防止吞字或串音抬升（默认 `EnableSmartPickup = false`，零风险渐进启用）。

- **配置热更新与不断会架构**：会议中增删通道、调节 Dugan / 降噪 / 静音、切换现场音响均支持热更新（切换失败自动回退保留原设备）；内置单实例防双开保护与 VB-Cable / 3.5mm 桥接端点 1.5 秒自动重连。
- **引擎级私聊防泄密与零残留静音**：私聊状态由混音引擎全局拦截，切换场景或新接麦不会泄密且自动静音分轨录音；静音期间持续排空环形缓冲，杜绝解除静音吐出历史残留音。
- **开机 10 秒环境自检 + 防回环校验**：自动检测 `VB-Cable` / `CABLE-B` 驱动与默认设备冲突，并拦截把 `CABLE Output` 误接为麦克风或同线自激回环。
- **4 台 Jabra Speak 750 + 蓝牙接收器识别**：自动读取 USB 物理插槽 (`DEVPKEY_Device_LocationInfo`) 与 `ContainerId` 精准配对每枚 Jabra Link 370 / UAC 蓝牙收发器的麦克风与听筒，刷新保留离线通道并支持换接收器兜底恢复。
- **一键 4 大会议场景（右侧顶部 2×2 网格）**：
  - `🎙 Jabra 默认`：默认关闭本地 N-1 对讲与 3.5mm 音响，防止多台桌面外放互相拾音啸叫。
  - `🔊 Jabra+音响`：Jabra 仅拾音并静音自身喇叭，远端声音统一走 3.5mm 现场音响。
  - `🎧 入耳耳机`：佩戴入耳耳机时既听远端，也能听到同房间队友（自动 N-1 排除本人防回声）。
  - `🔀 混合大会场`：按单通道角色（`🔊 全向麦` / `🎧 入耳耳机`）自动下发混合路由，并抑制全向麦串入耳机。
- **3 秒一键声学自动校准 (`AcousticCalibrator`) + SIMD 40ms NLMS AEC + 远端闪避**：自动测算环境底噪门限、往返延时与音响耦合度；SIMD 向量化 40ms 回声消除按通道独立参考增益；Dugan 自动混音采用 AGC 前 RMS 保留远近麦声学电平差。
- **零阻塞异步多轨 WAV 录音 + VAD 语音时间轴**：独立后台写盘线程 + 无锁实时热路径（快照落盘 + 异步动态加轨补静音），支持 `98_完整会议混音.wav`、队列积压/丢帧监控与崩溃会话 WAV 文件头自动修复。
- **Token 鉴权手机局域网遥控台 + 全局热键 + 托盘防误关**：5188 端口 128-bit 随机口令（URL Fragment + `X-Auth-Token`）防 XSS / CSRF，带按 IP 限流与暴力锁定（限可信内网）；支持 `Ctrl+Alt+M` 全体静音、`Ctrl+Alt+P` 本地私下讨论（冲突自动提示）。

## 快速开始 (Windows 11 / 10)

### 方式一：直接下载单文件 `.exe`（推荐）
1. 安装虚拟声卡 [VB-Cable](https://vb-audio.com/Cable/)（单向多麦汇总装免费版即可；双向转发给耳机与大厅音响需加装 `VB-Cable A/B`）。
2. 在 [Releases](https://github.com/FJLYLeoQiu/ConfAudioHub/releases/latest) 下载 `ConfAudioHub-win-x64.zip` 解压运行 `ConfAudioHub.exe`。
3. 顶部点 `⚙ 虚拟声卡` 选 `CABLE Input`，接入麦克风后点 `启动混音`，腾讯会议 / Zoom 麦克风选 `CABLE Output` 即可。

### 方式二：源码编译
需要 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)：

```powershell
dotnet run --project src/ConfAudioHub/ConfAudioHub.csproj
```

运行单元测试：

```powershell
dotnet test tests/ConfAudioHub.UnitTests/ConfAudioHub.UnitTests.csproj
```

打包为单文件 `.exe`：

```powershell
dotnet publish src/ConfAudioHub/ConfAudioHub.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

## 文档索引
- [docs/FIELD_TEST_MANUAL.md](docs/FIELD_TEST_MANUAL.md) — **真机联调与现场避坑测试手册（必看）**
- [docs/V0.7_ITERATION_LOG.md](docs/V0.7_ITERATION_LOG.md) — **V0.7.x 专项升级迭代日志与工程审校记录**
- [CHANGELOG.md](CHANGELOG.md) — 完整版本修订清单（v0.1.0 ~ v0.7.0-stage3）
- [docs/SYSVAD_MIGRATION.md](docs/SYSVAD_MIGRATION.md) — 阶段三自研 SysVAD 虚拟声卡驱动迁移指南

---

## English Overview

**ConfAudioHub** is an open-source, native Windows 10/11 desktop audio mixer and virtual sound card bridge (C# `.NET 8` WPF + `NAudio` WASAPI) built for hybrid conference rooms running **multiple USB speakerphones (e.g., 4× Jabra Speak 750) + in-ear Bluetooth headsets + a 3.5mm room PA / mixer** into Zoom, Microsoft Teams, or Tencent Meeting via VB-Cable.

### Key Highlights
- **V0.7 Smart Mic Selection & Host Dynamic Tracking (Stage 2 & Stage 3)**: Lock-free SeqLock pre-DSP/post-DSP acoustic quality telemetry (`RawMicQuality` vs. `ProcessedAudioQuality`) paired with `SmartPickupCoordinator` for raw-SNR-based primary mic selection, anti-ping-pong hysteresis, instant fault failover, host-walking smooth crossfade handover, and simultaneous `CoSpeaker` double-talk preservation (`EnableSmartPickup` defaults to `false` for safe classic Dugan fallback).
- **Multi-Device WASAPI Mixing (48 kHz / 10 ms)**: PI-controlled drift-compensating ring buffers keep multiple independent USB/Bluetooth clocks aligned over multi-hour meetings with zero-GC hot-path mixing, hot config sync, fail-safe Room PA hot-swap, and automatic bridge/channel reconnection.
- **4 One-Click Room Presets**: Switch seamlessly between *Jabra Anti-Howling Default*, *Jabra Mics + Room PA*, *In-Ear Headsets with N-1 Local Intercom*, and *Hybrid Hall* (per-channel Speakerphone vs. Headset role routing).
- **3-Second Acoustic Loop Auto-Calibration + SIMD 40ms NLMS AEC**: Automatically measures ambient noise floor, estimates round-trip acoustic delay via chirp cross-correlation, aligns the SIMD-accelerated NLMS echo canceller with per-device reference scaling, and tunes remote-PA ducking depth without suppressing double-talk.
- **USB Slot & `ContainerId` Dongle Pairing**: Distinguishes identical USB receivers (e.g., 4× Jabra Link 370), pairs mic + earpiece automatically, supports live mic-check LED identification, hotplug auto-reconnect, and single-instance tray protection.
- **Zero-Blocking Async Multitrack WAV + VAD Timeline**: Records isolated per-speaker WAV tracks plus full conference mix on a dedicated background I/O thread (lock-free hot path, snapshot JSON flush, async mid-session track padding, automatic WAV header repair on crash recovery) alongside `speech_segments.json` timestamps.
- **Zero-Install Release**: Download the self-contained `ConfAudioHub-win-x64.zip` from [GitHub Releases](https://github.com/FJLYLeoQiu/ConfAudioHub/releases/latest), install [VB-Cable](https://vb-audio.com/Cable/), and route straight into Zoom / Teams / Tencent Meeting.
