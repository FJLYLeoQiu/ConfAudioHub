# ConfAudioHub — Windows 多路蓝牙、Jabra 全向麦与虚拟声卡会议调音台 (v0.5.5)

原生 Windows 10/11 桌面应用（C# .NET 8 WPF + NAudio WASAPI），专为 **多台 Jabra Speak 750 全向麦 + 多副入耳式蓝牙耳机 + 现场调音台音响** 的混合会场打造。

## 核心能力 (v0.5.5)

- **开机 10 秒环境自检**：自动检测 `VB-Cable` / `CABLE-B` 虚拟声卡驱动与 Windows 默认设备冲突，开会前一眼排雷。
- **4 台 Jabra Speak 750 + 蓝牙接收器识别**：自动读取 USB 物理插槽 (`DEVPKEY_Device_LocationInfo`) 与 `ContainerId` 精准配对每枚 Jabra Link 370 / UAC 蓝牙收发器的麦克风与听筒。
- **一键 4 大会议场景**：
  - `🎙 Jabra 默认模式（防啸叫）`：默认关闭本地 N-1 对讲，防止多台桌面外放互相拾音啸叫。
  - `🔊 Jabra 拾音 + 大厅调音台外放`：Jabra 仅拾音并静音自身喇叭，远端声音统一走 3.5mm 现场音响。
  - `🎧 入耳式蓝牙耳机（含 N-1 对讲）`：佩戴入耳耳机时既听远端，也能听到同房间队友（自动排除本人防回声）。
  - `🔀 混合大会场（Jabra+音响+蓝牙耳机）`：按单通道角色（`🔊 全向麦` / `🎧 入耳耳机`）自动下发混合路由。
- **一键声学自动校准 (`AcousticCalibrator`)**：3 秒自动测算环境底噪门限、发声-收音互相关计算真实往返延时 (`AcousticDelayMs`) 与音响耦合度，自动更新各通道最佳参数并保存。
- **软件参考回声消除 (NLMS AEC) + 远端闪避**：以远端会议声为参考信号抵消现场音响回声，保留本地双讲插话清晰度。
- **防丢头多轨 WAV 录音 + VAD 语音时间轴**：每 5 秒自动刷新 WAV 头防止意外断电损坏，同步导出 `session_manifest.json` 与毫秒级说话人时间轴 `speech_segments.json`。
- **手机局域网遥控台 + 全局热键 + 托盘防误关**：开启 5188 端口后手机浏览器即可远程静音/私聊/录制；支持 `Ctrl+Alt+M` 全体静音、`Ctrl+Alt+P` 本地私下讨论。

## 快速开始 (Windows 11 / 10)

1. 安装 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) 与虚拟声卡 [VB-Cable](https://vb-audio.com/Cable/)（双向转发需安装 `VB-Cable` + `VB-Cable A/B`）。
2. 启动或编译：

```powershell
dotnet run --project src/ConfAudioHub/ConfAudioHub.csproj
```

打包为单文件 `.exe`：

```powershell
dotnet publish src/ConfAudioHub/ConfAudioHub.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

## 文档索引
- [docs/FIELD_TEST_MANUAL.md](docs/FIELD_TEST_MANUAL.md) — **真机联调与现场避坑测试手册（必看）**
- [CHANGELOG.md](CHANGELOG.md) — 版本迭代记录（v0.1 ~ v0.5.5）
- [docs/SYSVAD_MIGRATION.md](docs/SYSVAD_MIGRATION.md) — 阶段三自研 SysVAD 虚拟声卡驱动迁移指南
