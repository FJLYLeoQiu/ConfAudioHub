# 阶段三：从 VB-Cable 迁移至自研 SysVAD 虚拟声卡驱动指南

MVP 阶段通过桥接已签名的虚拟声卡（如 VB-Cable）可以零驱动门槛验证多路混音、Dugan 自动混音与 N-1 本地对讲。当需要**单设备集成（1 个虚拟麦克风 + 1 个虚拟扬声器）**或**商业化独立分发**时，可按以下步骤将底层替换为基于微软官方 MIT 开源样本 **SysVAD** 的自主驱动。

## 1. 获取官方基线代码

从微软官方仓库获取 WDK 音频示例：
- 仓库：`https://github.com/microsoft/Windows-driver-samples`
- 路径：`audio/sysvad`

## 2. 驱动裁剪要点

1. **精简子设备**：在 `TabletAudioSample` 中仅保留 1 个 Render 端点（`ConfAudioHub Virtual Speaker`）和 1 个 Capture 端点（`ConfAudioHub Virtual Microphone`），移除蜂窝、蓝牙旁路、HDMI 等无关子设备。
2. **统一音频格式**：将 WaveRT 引脚格式固定为 `48kHz / 2ch / 32-bit IEEE Float`（与 `AudioRoutingEngine.MasterSampleRate` 对齐），避免 Windows Audio Engine 二次重采样。
3. **打通内核态与用户态共享内存**：
   - 在驱动中暴露自定义 `IOCTL`（或使用 Named Section / Memory-Mapped File），建立两条无锁环形缓冲区：
     - `Kernel -> User`：把会议软件写入 `Virtual Speaker` 的 PCM 数据直接送入用户态 `AudioRoutingEngine`。
     - `User -> Kernel`：把用户态混音后的会议上行 PCM 数据写入 `Virtual Microphone` 的 WaveRT 采集缓冲。
   - 在 C# 侧新增 `SysVadBridgeTransport` 替换掉 `OutputEndpointRuntime`（`_virtualMicOut`）与 `InputCaptureRuntime`（`_virtualSpeakerIn`），上层 DSP 与 N-1 路由矩阵**零改动**。

## 3. 驱动签名与发布

- **开发测试阶段**：在 Windows 测试机以管理员权限运行 `bcdedit /set testsigning on` 并重启，使用 WDK 自动生成的测试证书安装 `.inf` 驱动。
- **正式发布阶段**：购买 EV 代码签名证书，注册 Microsoft Partner Center 硬件开发者账号，将 `.sys/.inf/.cat` 打包为 `.cab` 提交 Attestation Signing / WHQL 认证，获得微软交叉签名后即可在任意 Windows 10/11 电脑免提示安装。
