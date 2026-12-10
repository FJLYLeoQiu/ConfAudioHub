# ConfAudioHub — Windows 多路蓝牙 & Line-In 虚拟声卡会议混音面板 (v0.2)

原生 Windows 桌面应用（C# .NET 8 WPF + NAudio WASAPI），启动后直接弹出暗色混音面板，**一键勾选哪几路蓝牙耳机 / USB 蓝牙 Dongle / Line-In 设备作为虚拟声卡的输入**，经实时降噪与自动混音汇总给视频会议软件，同时支持将远端会议声 + 本地队友对讲声通过 **N-1 混音（Mix-Minus）** 分发回每个人的耳机。

## v0.2 核心特性

- **原生 Windows 桌面应用面板**：双击或 `dotnet run` 直接弹出桌面窗口（无需浏览器、无黑框控制台），自动列出所有活跃麦克风/蓝牙/Line-In 设备。
- **一键勾选接入虚拟声卡**：每路输入设备自带 `接入虚拟声卡` 勾选框，支持「全选物理设备 / 全部取消」，引擎运行中勾选或取消会自动热重载，关闭时自动记忆配置（`config.json`）。
- **多路并发采集与统一时钟同步**：内置基于 PI 控制器的动态异步重采样环形缓冲区（`DriftCompensatingRingBuffer`），解决多蓝牙/声卡晶振时钟漂移问题。
- **每路独立语音 DSP + Dugan 自动混音**：80Hz 高通滤波 → 输入增益 → 带迟滞噪声门 → AGC → 软限幅，叠加 **Dugan 增益共享自动混音**抑制同房间多麦串音与回声感。
- **双向虚拟声卡 + N-1 本地对讲**：可为每路麦克风配对对应的蓝牙耳机听筒，独立开关 `上麦到会议`、`发给本地对讲`、`听远端会议`、`听本地队友(N-1)`，严格排除本人声音防回声。

## 硬件避坑提示（Windows 蓝牙并发限制）

Windows 原生蓝牙协议栈在同一张蓝牙网卡上通常**仅支持 1 路活跃的 HFP 双向语音流**。
- **推荐方案**：为每副蓝牙耳机配一个 **免驱 USB 蓝牙音频收发器（USB Audio Dongle）** 或采用 2.4GHz 无线耳麦，插在 USB Hub 上。每个 Dongle 在 Windows 中识别为独立 USB 声卡，可稳定并发 4~8 副耳机双向参会。

## 快速开始 (Windows 11 / 10)

### 1. 环境准备
1. 安装 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)。
2. 安装虚拟声卡驱动用于 MVP 桥接：
   - 仅汇总多路麦克风（单向）：安装免费版 [VB-Cable](https://vb-audio.com/Cable/)。
   - 双向（虚拟麦克风 + 虚拟扬声器回传耳机）：安装两套虚拟通道（如 `VB-Cable` + `VB-Cable A/B`）。

### 2. 启动应用面板
```powershell
.\scripts\setup-and-run.ps1
```
或直接运行：
```powershell
dotnet run --project src/ConfAudioHub/ConfAudioHub.csproj
```
也可打包成独立 `.exe`：
```powershell
dotnet publish src/ConfAudioHub/ConfAudioHub.csproj -c Release -r win-x64 --self-contained false
```

### 3. 在面板与会议软件中配置
1. **ConfAudioHub 面板**：
   - 上方「虚拟麦克风写入端」选择 `CABLE Input`（首次启动若已安装 VB-Cable 会自动选中）。
   - 若需耳机听会议声音，「虚拟扬声器采集端」选择 `CABLE-B Output`。
   - 在下方设备列表中，**勾选需要汇总的几路蓝牙耳机 / Line-In**，按需配对每副耳机的听筒，点击 **启动混音引擎**。
2. **腾讯会议 / Zoom / Teams**：
   - **麦克风**选择 `CABLE Output (VB-Audio Virtual Cable)`。
   - **扬声器**选择 `CABLE-B Input`。

## 推送到你的 GitHub 仓库

```powershell
git init
git add .
git commit -m "feat: ConfAudioHub v0.2 native Windows WPF mixer panel"
git branch -M main
git remote add origin https://github.com/<你的用户名>/ConfAudioHub.git
git push -u origin main
```

## 项目结构

```text
ConfAudioHub/
├── ConfAudioHub.sln
├── README.md
├── docs/
│   └── SYSVAD_MIGRATION.md                 # 阶段三：迁移自研 SysVAD 虚拟声卡驱动指南
├── scripts/
│   └── setup-and-run.ps1                   # Windows 环境检查与一键启动脚本
└── src/ConfAudioHub/
    ├── ConfAudioHub.csproj                 # .NET 8 Windows WPF 桌面应用配置
    ├── App.xaml / App.xaml.cs              # 应用入口与暗色专业调音台样式
    ├── MainWindow.xaml / MainWindow.xaml.cs # 原生桌面混音面板（勾选输入、实时电平、热重载）
    ├── ViewModels/ChannelRowViewModel.cs   # 单路输入视图模型与实时遥测绑定
    ├── Models/AudioModels.cs               # 设备、通道路由与遥测数据模型
    ├── Dsp/
    │   ├── DriftCompensatingRingBuffer.cs  # PI 控制动态重采样环形缓冲（抗时钟漂移）
    │   ├── ChannelDsp.cs                   # 高通、噪声门、AGC、软限幅
    │   └── DuganAutoMixer.cs               # Dugan 增益共享自动混音器
    └── Engine/
        └── AudioRoutingEngine.cs           # 核心 10ms WASAPI 多路采集/混音/N-1 分发引擎
```
