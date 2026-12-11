# ConfAudioHub — Windows 多路蓝牙、Jabra 全向麦与虚拟声卡会议调音台 (v0.5.6)

[![Release](https://img.shields.io/github/v/release/FJLYLeoQiu/ConfAudioHub?color=22c55e&label=Download)](https://github.com/FJLYLeoQiu/ConfAudioHub/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0ea5e9)](#快速开始-windows-11--10)
[![Stack](https://img.shields.io/badge/.NET%208-WPF%20%2B%20NAudio%20WASAPI-6366f1)](#核心能力-v056)
![ConfAudioHub Architecture Overview](docs/images/微信图片_2026-12-11_113452_980.png)
![ConfAudioHub Architecture Overview](docs/images/architecture.svg)

原生 Windows 10/11 桌面应用（C# .NET 8 WPF + NAudio WASAPI），专为 **多台 Jabra Speak 750 全向麦 + 多副入耳式蓝牙耳机 + 3.5mm 现场调音台音响** 的混合会场打造，将多路物理音频统一汇总为虚拟声卡接入腾讯会议 / Zoom / Teams。

> 💡 **免编译直接用**：前往 [**Releases 最新版本**](https://github.com/FJLYLeoQiu/ConfAudioHub/releases/latest) 下载 `ConfAudioHub-win-x64.zip`，解压双击 `ConfAudioHub.exe` 即可运行（无需安装 .NET SDK 或 Visual Studio）。

## 核心能力 (v0.5.6)

- **开机 10 秒环境自检**：自动检测 `VB-Cable` / `CABLE-B` 虚拟声卡驱动与 Windows 默认设备冲突，开会前一眼排雷（位于底部状态栏右侧）。
- **4 台 Jabra Speak 750 + 蓝牙接收器识别**：自动读取 USB 物理插槽 (`DEVPKEY_Device_LocationInfo`) 与 `ContainerId` 精准配对每枚 Jabra Link 370 / UAC 蓝牙收发器的麦克风与听筒。
- **一键 4 大会议场景（右侧顶部 2×2 网格）**：
  - `🎙 Jabra 默认`：默认关闭本地 N-1 对讲与 3.5mm 音响，防止多台桌面外放互相拾音啸叫。
  - `🔊 Jabra+音响`：Jabra 仅拾音并静音自身喇叭，远端声音统一走 3.5mm 现场音响。
  - `🎧 入耳耳机`：佩戴入耳耳机时既听远端，也能听到同房间队友（自动 N-1 排除本人防回声）。
  - `🔀 混合大会场`：按单通道角色（`🔊 全向麦` / `🎧 入耳耳机`）自动下发混合路由。
- **3 秒一键声学自动校准 (`AcousticCalibrator`)**：自动测算环境底噪门限、发声-收音互相关计算真实往返延时 (`AcousticDelayMs`) 与音响耦合度，自动更新各通道最佳参数并保存。
- **软件参考回声消除 (NLMS AEC) + 远端闪避**：以远端会议声为参考信号抵消现场音响回声，保留本地双讲插话清晰度。
- **防丢头多轨 WAV 录音 + VAD 语音时间轴**：每 5 秒自动刷新 WAV 头防止意外断电损坏，同步导出 `session_manifest.json` 与毫秒级说话人时间轴 `speech_segments.json`。
- **手机局域网遥控台 + 全局热键 + 托盘防误关**：开启 5188 端口后手机浏览器即可远程静音/私聊/录制；支持 `Ctrl+Alt+M` 全体静音、`Ctrl+Alt+P` 本地私下讨论。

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

打包为单文件 `.exe`：

```powershell
dotnet publish src/ConfAudioHub/ConfAudioHub.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

## 文档索引
- [docs/FIELD_TEST_MANUAL.md](docs/FIELD_TEST_MANUAL.md) — **真机联调与现场避坑测试手册（必看）**
- [CHANGELOG.md](CHANGELOG.md) — 完整版本修订清单（v0.1.0 ~ v0.5.6）
- [docs/SYSVAD_MIGRATION.md](docs/SYSVAD_MIGRATION.md) — 阶段三自研 SysVAD 虚拟声卡驱动迁移指南

---

## English Overview

**ConfAudioHub** is an open-source, native Windows 10/11 desktop audio mixer and virtual sound card bridge (C# `.NET 8` WPF + `NAudio` WASAPI) built for hybrid conference rooms running **multiple USB speakerphones (e.g., 4× Jabra Speak 750) + in-ear Bluetooth headsets + a 3.5mm room PA / mixer** into Zoom, Microsoft Teams, or Tencent Meeting via VB-Cable.

### Key Highlights
- **Multi-Device WASAPI Mixing (48 kHz / 10 ms)**: PI-controlled drift-compensating ring buffers keep multiple independent USB/Bluetooth clocks aligned over multi-hour meetings with zero-GC hot-path mixing.
- **4 One-Click Room Presets**: Switch seamlessly between *Jabra Anti-Howling Default*, *Jabra Mics + Room PA*, *In-Ear Headsets with N-1 Local Intercom*, and *Hybrid Hall* (per-channel Speakerphone vs. Headset role routing).
- **3-Second Acoustic Loop Auto-Calibration + NLMS AEC**: Automatically measures ambient noise floor, estimates round-trip acoustic delay via chirp cross-correlation, aligns the managed NLMS echo canceller, and tunes remote-PA ducking depth without suppressing double-talk.
- **USB Slot & `ContainerId` Dongle Pairing**: Distinguishes identical USB receivers (e.g., 4× Jabra Link 370), pairs mic + earpiece automatically, supports live mic-check LED identification, hotplug auto-reconnect, and tray-minimize protection.
- **Crash-Safe Multitrack WAV + VAD Timeline**: Records isolated per-speaker WAV tracks (5-second header flush) alongside `speech_segments.json` timestamps for speaker-accurate AI meeting transcription.
- **Zero-Install Release**: Download the self-contained `ConfAudioHub-win-x64.zip` from [GitHub Releases](https://github.com/FJLYLeoQiu/ConfAudioHub/releases/latest), install [VB-Cable](https://vb-audio.com/Cable/), and route straight into Zoom / Teams / Tencent Meeting.
