# Changelog — ConfAudioHub 完整版本修订清单

## [v0.6.0] - 2026-12-12
- **P0 稳定性与热更新升级（不中断会议）**：
  - **配置热更新**：`AudioRoutingEngine.UpdateConfig` 仅在更换虚拟声卡桥接端点时重建引擎；会议中开关 Dugan / 降噪、增删单路设备改为单通道热同步，不再整机断声。
  - **`DuganAutoMixer` 真·零 GC 优化**：复用内部字典缓存，彻底消除 10ms 实时混音热路径的每帧字典堆分配。
  - **软件 AEC 覆盖扩展**：支持在多台全向麦同桌并排（>=2 路）或开启 3.5mm 大厅音响时启用 NLMS AEC，单台 Jabra 保留其内置硬件 AEC 避免双层吃音。
  - **手机局域网遥控鉴权**：5188 遥控服务启动时生成随机 8 位会话 Token（自动附在显示链接 `?token=xxxx` 中），所有状态/控制接口均校验 `X-Auth-Token` 与同源防 CSRF，未授权请求返回 `401`。
  - **录音全链路容灾**：开录即原子写入 `session_manifest.json`，每 5 秒随 WAV 文件头一起原子刷盘 `speech_segments.json`，断电不再丢失参会人清单与时间轴。
  - **真机蓝牙体验优化**：蓝牙 HFP 设备自动放宽缓冲水位至 50ms，且忽略启动 500ms 预热、改为 5 秒内持续 >=3 次异常才报 `⚠ 抖动`；设备名含「耳机 / Headset / Ear / Buds」自动预判为 `🎧 入耳耳机`。
  - **开源工程底盘**：新增 MIT `LICENSE` 与 `tests/ConfAudioHub.UnitTests` 自动化单元测试（覆盖 Dugan、环形缓冲、NLMS AEC 与录音容灾），并接入 GitHub Actions 自动测试门禁。

## [v0.5.6] - 2026-12-10
- **真机首测热修复与暗黑提示框补全**：
  - 修复 `SoftwareAecCheckBox_Changed` / `RemoteDuckingCheckBox_Changed` 在 `InitializeComponent()` 期间触发空引用导致启动静默闪退的问题。
  - 为 `App.xaml.cs` 增加全局未捕获异常弹窗与同目录 `crash.log` 落盘，彻底杜绝静默闪退。
  - 在 `App.xaml` 补充深色圆角 `ToolTip` 样式（含自动换行），修复悬停提示框白字白底不可见的问题。
  - 补全 5 个 `.cs` 文件的显式 `using System.IO;` 引用，确保 Windows 托管编译一次通过。

## [v0.5.5] - 2026-12-10
- **前端界面信息层级精简与高 DPI 防挤压优化**：
  - 顶栏右侧由 6 按钮精简为 5 按钮，将「环境自检」移入底部状态栏作为可点击胶囊，避免 125%/150% 缩放笔记本挤压中间绿色虚拟麦指引。
  - 右侧总控栏重新排布优先级：将 **一键设备场景** 置顶并改为 **2×2 紧凑网格 + 当前选中高亮态**；默认折叠低频模块（音频 DSP 与声学校准、多轨录音与手机遥控、会议室场景预设），一屏直接完成高频控场。
- **修订清单补全**：完善 `CHANGELOG.md` 全版本历史，并在内置教程窗口新增「5. 版本修订清单」标签页。

## [v0.5.4] - 2026-12-10
- **状态机与线程安全 Bug 修复**：
  - 修复切换回「Jabra 默认模式」或「入耳式蓝牙耳机」时未自动静音 3.5mm 现场音响导致双外放重音的问题。
  - 修复退出「🔒 本地私下讨论」时仅恢复 `SendToConference` 而未还原 `SendToLocalIntercom` 的问题。
  - 修复切换一键场景时覆盖声学校准结果 `RemoteDuckingAttenuationDb` 的问题。
  - 将 Win32 `SetThreadExecutionState` 防休眠锁移入 `MixLoop` 音频线程自身的 `try / finally`，确保同线程成对释放。
  - 清理 `MultitrackRecorder` 中多余的嵌套代码块。

## [v0.5.3] - 2026-12-10
- **声学校准精准度修复**：探测音增加 120ms 静音预热管线消除冷启动延时偏置；未选现场音响时跳过入耳耳机、优先用 Jabra 发声；移除用前方音响反推后排麦增益的误导。
- **会议防休眠锁**：混音运行期间自动阻止系统睡眠断掉 USB Hub 设备。
- **新增真机测试手册**：创建 `docs/FIELD_TEST_MANUAL.md` 覆盖编译、电源防坑、USB Hub 供电与 4 大场景验收。

## [v0.5.2] - 2026-12-10
- **声学环路自动校准 (`AcousticCalibrator`)**：3 秒自动测算环境底噪门限、发声-收音互相关计算真实往返延时 (`AcousticDelayMs`) 并对齐 NLMS AEC 参考缓冲、自动设定最佳防回声闪避深度并保存。

## [v0.5.1] - 2026-12-10
- **代码精简与实时音频热路径零 GC 优化**：`MultitrackRecorder` 复用 `_pcmScratch`、`AudioRoutingEngine.MixLoop` 复用列表、NLMS AEC 收敛为 20ms 近场窗口，并合并 `MainWindow` 中重复的场景/选区/静音逻辑。

## [v0.5.0] - 2026-12-10
- 新增纯托管 NLMS 声学回声消除 (`AcousticEchoCanceller`)、开机 10 秒环境自检 (`StartupHealthChecker`)、每 5 秒防断电丢头刷新 + VAD 语音时间轴 `speech_segments.json`、主导发言绿色高亮边框、按角色分组静音及局域网手机遥控台 (`LanRemoteControlServer`, 端口 5188)。

## [v0.4.4] - 2026-12-10
- **暗黑工作室视觉精修**：自定义无白边 `WindowChrome` 标题栏、矢量 Path 图标、暗色 CheckBox/Slider/极细滚动条及底部实时 CPU/内存监控栏。

## [v0.4.3] - 2026-12-10
- 新增单通道设备角色切换（`🔊 全向麦` / `🎧 入耳耳机`）、`🔀 混合大会场（Jabra+音响+蓝牙耳机）` 一键场景及远端外放防回声闪避（Remote Ducking）。

## [v0.4.2] - 2026-12-10
- 默认模式改为 Jabra 全向麦防啸叫模式（默认关闭本地对讲），独立出入耳式蓝牙耳机场景，新增内置 4 标签页使用教程窗口 (`TutorialWindow`)。

## [v0.4.1] - 2026-12-10
- 新增 3.5mm 现场调音台独立外放控制（开关、增益、8 段 LED）；支持读取 USB 物理插槽 (`DEVPKEY_Device_LocationInfo`) 区分同名蓝牙适配器，并通过 `ContainerId` 自动配对麦与听筒。

## [v0.4.0] - 2026-12-10
- 新增 `IMMNotificationClient` 热插拔监控与单通道断线自动重连、开会前「试麦认领」、听筒「响一声」确认音、链路健康遥测、系统托盘防误关、全局快捷键 (`Ctrl+Alt+M` / `Ctrl+Alt+P`)、多套场景预设、自适应/RNNoise 降噪与多轨分角色 WAV 录音。

## [v0.3.0] - 2026-12-10
- 重构为专业双栏深色调音台布局：56px 顶部导航、可折叠虚拟声卡抽屉、紧凑混音条与右侧会议总控总线（含「🔒 本地私下讨论」一键切换）。

## [v0.2.1 ~ v0.2.4] - 2026-12-10
- 修复暗色模式下拉菜单对比度；新增 GitHub Actions 自动编译与 Release 工作流；新增设备类型标签、8 段绿/黄/红 LED 音量灯及顶部自动推导腾讯会议麦克风名一键复制横幅。

## [v0.2.0] - 2026-12-10
- 迁移为原生 Windows WPF 桌面应用（`WinExe`），支持一键勾选物理设备接入虚拟声卡并按需开启采集流。

## [v0.1.0] - 2026-12-10
- 初始 MVP：实现 48kHz/10ms WASAPI 多路并发混音、PI 控制动态重采样环形缓冲区（抗时钟漂移）、单路语音 DSP、Dugan 自动混音、N-1 本地对讲及 SysVAD 迁移文档。
