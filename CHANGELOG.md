# Changelog — ConfAudioHub 完整版本修订清单

## [v0.7.0-stage3-i18n] - 2026-12-14（全球开源发布包、WPF 中英双语完整国际化与 CI 稳定性修复）
### 新增与增强
- **全球开源协作文档包 (`079f03c`)**：
  - 主 `README.md` 切换为英文优先，原中文文档保留为 `README_CN.md` 并互链。
  - 新增 `CONTRIBUTING.md`、`COMPATIBILITY.md`、`.github/ISSUE_TEMPLATE/{config,bug_report,feature_request,hardware_compatibility}.yml` 与 `.github/PULL_REQUEST_TEMPLATE.md`。
  - 创建首批 5 个 `good first issue`（#6–#10），覆盖 Winget/Scoop 打包、WPF 国际化、硬件兼容性矩阵、SmartPickup 边界单测与 VB-Cable 首次引导。
- **WPF 中英双语运行时国际化（Issue #7，`57b7d0c` ~ `068dd8c` 及边缘入口补全）**：
  - 新增 `Services/LocalizationService.cs`、`Resources/Strings.en-US.xaml`、`Resources/Strings.zh-CN.xaml`（316 组中英双语键 100% 严格对齐）与 `MainWindow.Localization.cs`。
  - 支持首次启动按系统区域自动识别（中文系统默认 `zh-CN`，非中文系统默认 `en-US`）、顶栏一键热切换且不中断实时混音引擎，并持久化至 `%AppData%\ConfAudioHub\language.txt`。
  - 全量本地化主窗口 XAML/代码后置、`ChannelRowViewModel`、`DeviceOptionViewModel`、`StartupHealthChecker`、`TutorialWindow`、系统托盘右键菜单（`SystemTrayService`）、局域网手机遥控页（`LanRemoteControlServer`）、声学校准总结（`AcousticCalibrator`）、全局热键冲突提示（`GlobalHotkeyService`）与未处理异常弹窗（`App.xaml.cs`）。
  - 保留虚拟声卡识别不变量（`DeviceOptionViewModel.IsVirtualCable`）与通道徽章颜色语义（`ChannelRowViewModel` 内部保留原始 `_rawConnectionState`），不触碰 `Engine/` 与 `Dsp/` 10ms 零 GC 热路径。
- **英文界面排版修复（`9558e65`、`a1aed06`）**：
  - 顶栏中央 `Border` 由 `StackPanel` 改为三列 `Grid (Auto / * / Auto)` 并收紧顶栏按钮内边距，彻底解决英文长设备名下 `Copy` 按钮被裁切的问题。
  - 精简 `Room Presets (Default: Speakerphone)` 与 `Mute Mics` 按钮文案，避免右侧面板溢出。

### 修复与测试
- **SeqLock 并发遥测单测防抖修复（`a7dab06`）**：修复 `CoreAudioTests.TelemetrySnapshots_ConcurrentSeqLockReadsAreConsistentAndTimestampStable` 在 Windows CI 高竞争下 `CreateSnapshot()` 自旋耗尽返回 `FrameSequence == 0` 导致偶发断言失败的问题。
- **国际化单元测试（`LocalizationTests.cs`）**：新增 2 项单元测试，总计 34/34 项在 Windows CI 全绿通过。
- **验证状态说明**：Windows CI 构建、`win-x64` 单文件发布与 34/34 单元测试已通过，且用户已在本地 Windows 桌面确认英文主界面显示正常；多台 Jabra 真实会议室声学环境与长稳验证仍标注「待真实设备验证」。

## [v0.7.0-stage3] - 2026-12-14（V0.7.x 专项升级 · 阶段三：智能选麦、主持人动态跟踪与无缝跨麦切换）
### 新增与增强
- **智能选麦与主持人动态跟踪核心 (`SmartPickupCoordinator`)**：
  - 新增 `Models/SmartPickupModels.cs` 与 `Dsp/SmartPickupCoordinator.cs`，在 10ms `MixLoop` 实时热路径中零每帧堆分配运行。
  - **严格基于原始物理拾音质量比较**：仅在确认 `RawHasValidSpeech == true` 后比较 AEC/AGC 前的 `RawSpeechQualityScore` 与 `RawSignalHealthScore`，静音/底噪/主动静音麦绝不误夺主麦，且不受远端 AGC 放大干扰。
  - **防乒乓迟滞 + 确认窗 + 最小保持时间**：默认 `SwitchMarginScore = 8.0`、`SwitchConfirmMs = 120ms`、`MinHoldMs = 300ms`，抑制瞬态噪声尖峰与来回切麦；主麦断连/故障/静音时自动跳过保持时间、0ms 瞬时故障切换（`PrimaryFaultFailover`）。
  - **主持人角色加权与走动无缝接力**：`MicRole.Host` 仅在有效发言时叠加有限优先加权（`+6.0`），主持人走近其他桌面麦时由原始信噪比优势自然接力，并通过非对称平滑增益（起音 `0.35` / 释放 `0.10`）实现无咔哒声、无吞字平滑跨麦切换。
  - **多人同时发言（CoSpeaker）保护**：当多路麦克风同时具备高质量有效语音时进入 `MultiSpeaker` 模式，主麦与协同麦按评分归一化共享总增益，非发言麦平滑压低至待机底噪门限（`0.08`），防止吞掉同时插话。
- **引擎接入与安全回退边界**：
  - `AudioRoutingEngine` 新增 `SetSmartPickupLive(bool)`、`TryGetSmartPickupSnapshot(out SmartPickupSnapshot)` 及 `EngineTelemetry` / `ChannelTelemetry` 兼容遥测字段；`EnableSmartPickup` 默认仍为 `false`（关闭时 100% 走既有经典 Dugan 自动混音路径，零风险随时回退）。
- **测试扩充至 32 项**：保留全部 25 项既有测试，新增 7 项阶段三单元测试（静音/静音麦不中选、主持人跨 3 麦走动平滑切换、迟滞防尖峰防乒乓、多人双讲 CoSpeaker 保留、主麦断连 0ms 瞬时容灾、主持人加权与走动让渡、SeqLock 并发快照一致性）。

## [v0.7.0-stage2.3] - 2026-12-14（启动闪退热修复）
### 修复
- **修复启动时 `InitializeComponent()` 触发 `DenoiserCheckBox_Changed` 导致的 `NullReferenceException` 闪退**：将 `MainWindow._suppressReload` 初始值设为 `true`（直到首次 `RefreshDeviceList()` 结束才解除），防止 XAML 解析 `IsChecked="True"` 期间提前触发控件事件并访问尚未初始化的 `SoftwareAecCheckBox` / `RemoteDuckingCheckBox`。
- **防御性空值加固**：为 `MainWindow.BuildConfigFromUi()` 中所有 WPF 控件访问补充空条件保护（`?.`），并透传保留 `_savedConfig.EnableSmartPickup`。

## [v0.7.0-stage2.2] - 2026-12-13（合并 PR #4 遥测一致性补强 + 3 项审查修复）
### 修复与增强
- **原子成对 Raw/Processed 快照（修复 PR #4 P1 丢通道问题）**：新增无锁 `PairedMicQualityBuffer`（单 SeqLock 版本号同时发布同帧 Raw 与 Processed 状态），消除 AEC/DSP 窗口期内 `GetTelemetry()` 自旋失败并丢弃通道导致 UI 闪烁的问题；首帧未产出前 `GetTelemetry()` 仍保留通道条目并展示不可用基线，`GetMicQualitySnapshots()` 严格仅返回 `FrameSequence > 0` 的同帧配对。
- **SeqLock 竞争降级与状态明确化**：合并 PR #4 的 `MicQualityAnalyzer` 不可用基线降级；并将 `DeviceClockManager.ChannelClockState.TryReadConsistent` 改为显式返回 `bool`，竞争耗尽时 `TryGetMetrics()` 返回 `false`、`GetAllSnapshots()` 跳过该通道，绝不暴露未校验结构体。
- **环形缓冲版本化到达速率快照**：合并 PR #4 的 `DriftCompensatingRingBuffer.TryGetArrivalRateSnapshot()`，在 `_sync` 临界区内用奇偶版本序列同步保护首末时间戳与累计样本数，避免跨写入/清空周期混合读数。
- **实时线程通道生命周期保护**：合并 PR #4 的 `DeviceClockManager.UpdateObservation()` 修正，移除 `GetOrAdd` 兜底，热移除通道不再在 `MixLoop` 重建状态。
- **指标语义与回归测试**：明确 `RealClockDriftPpm`（主机到达速率偏差历史兼容名）与 `EchoResidualRatio`（非 ERLE）语义；累计单元测试增至 **25 项**（含 PR #4 新增 2 项 + 本轮新增 1 项并发成对快照测试）。

## [v0.7.0-stage2.1] - 2026-12-13（V0.7.x 阶段二外部代码审查修正）
- **P1-01 设备时钟与缓冲指标语义修正**：
  - 将 `DeviceClockManager` 中源自环形缓冲 PI 控制的比率明确命名为 `BufferCorrectionPpm`，与基于单调时钟（`Stopwatch`）+ 累计样本计数、仅在持续观测 `>= 5s` 后才计算的 `RealClockDriftPpm`（`double?`，数据不足时为 `null`，绝不伪造）严格区分。
  - 将 `IsClockAligned` 更名为 `IsBufferStable`，明确仅代表单设备环形缓冲稳定性，不代表多设备声学时间对齐。
- **P1-02 遥测快照并发一致性修复**：
  - 在 `MicQualityAnalyzer` 与 `DeviceClockManager` 中引入单写多读无锁 **SeqLock 版本序列快照机制**，UI 每次读取均原子获取同一 10ms 帧周期的完整一致指标，零大锁、零撕裂读。
- **P1-03 静音/无语音状态评分重构**：
  - 将原单一 `QualityScore` 拆分为 `SignalHealthScore`（0–100，链路与电气健康度）和 `SpeechQualityScore`（`float?`，仅当 `HasValidSpeech == true` 时有效，静音/环境底噪/主动静音时为 `null` / N/A，消除虚假 30 分基础分）。
  - 主动静音的健康设备保持 `DeviceHealthStatus.Healthy`，绝不误判为故障。
- **P1-04 原始拾音质量与 DSP 后输出质量分离**：
  - `AudioRoutingEngine` 每通道维护 `RawQualityAnalyzer`（AEC/DSP 前，不受 AGC 影响）与 `ProcessedQualityAnalyzer`（AEC/DSP 后），`GetMicQualitySnapshots()` 返回配对的 `ChannelQualitySnapshot(RawMicQuality, ProcessedAudioQuality)`。
- **P1-05 丢帧指标命名修正**：
  - 将 `UnderrunCount + OverflowCount` 更名为 `BufferDiscontinuityEvents`（缓冲异常事件次数），不再冒充精确丢失样本/帧数。
- **P2 工程细节修正**：
  - 实时路径全面改用 `Stopwatch` 单调时间戳（`MonotonicClock`），移除 `LastCaptureUtc` 误导命名改为 `LastBufferWriteTimestampTicks` / `MsSinceLastBufferWrite`；`DeviceClockManager.RegisterChannel()` 在通道初始化时预注册，消除 `MixLoop` 首帧分配；`MeasuredAtUtc` 由实时测量单调时间戳反推，而非 UI 查询时间；文档如实说明 `DriftCompensatingRingBuffer` 内部仍存在短同步锁。
- **测试扩充至 22 项**：新增静音与主动静音、低音量语音、高噪声环境、`RawMicQuality` vs `ProcessedAudioQuality` 区分、SeqLock 并发快照一致性、`BufferCorrectionPpm` vs `RealClockDriftPpm` 语义、`BufferDiscontinuityEvents` 统计 7 项单元测试。

## [v0.7.0-stage2] - 2026-12-13（V0.7.x 专项升级 · 阶段二：多麦克风质量评估与设备时钟监控）
- **新增声学质量与多设备时钟核心模块（零 GC 实时观测，不改动既有混音主链路）**：
  - 新增 `Models/MicProfileModels.cs`、`Dsp/MicQualityAnalyzer.cs`、`Engine/DeviceClockManager.cs`。
  - `InputChannelConfig` 向后兼容新增区域/角色/优先级/平面坐标字段；`EngineConfig` 新增 `EnableSmartPickup` 总开关（默认 `false`）。
  - 修复 `AcousticEchoCanceller_FourChannelSimdBenchmarkWithinRealTimeBudget` 仅预热 1 帧导致 Tier-1 JIT 未触发的问题（改为 35 帧预热 + 复位）。
  - 新增 `docs/V0.7_ITERATION_LOG.md` 记录 V0.7.x 各阶段完整架构审校、修改清单、风险与待真机验证项。

## [v0.6.1] - 2026-12-13
- **P1-A 录音实时线程零阻塞与崩溃修复**：
  - `MultitrackRecorder` 引入明确状态机（`Stopped` / `Recording` / `Stopping` / `Faulted`）与每会话独立 `RecordingSession`，由 `WriterLoop` 独占 `WaveFileWriter` 释放权，消除 `Stop()` 超时竞态。
  - **彻底消除实时混音线程锁竞争**：`VadSync` 仅保护内存状态（微秒级），`PersistSegmentsSnapshot` / `PersistManifestSnapshot` 在短锁内复制快照后于锁外执行 JSON 序列化与原子落盘；`EnsureTrack()` 改为向 FIFO 队列投递 `AddTrack` 任务，动态建轨与补静音完全在后台 I/O 线程完成。
  - 新增队列 75% 高水位告警、分轨丢帧计数、连续 50 帧丢帧自动熔断，并在 UI 显示队列积压/丢帧及「收尾落盘中」状态直到真正 `Stopped`。
  - 默认录音目录迁至 `%LocalAppData%\ConfAudioHub\Recordings`，目录名防碰撞，新增 `98_完整会议混音.wav`（本地上行 + 远端回传），启动自动扫描并修复上次异常中断会话的未封口 WAV 文件头（`RepairIncompleteSession`）。
- **P1-B 现场音响热切换失败保护与会议防误断**：
  - `RoomSpeakerRenderDeviceId` 变更支持无缝热切换；若新设备打开失败，保留原正常输出端点不释放、回退配置并弹窗提示，不再误报切换成功。
  - 会议运行中（即使未录音）更换虚拟声卡桥接或执行声学校准均增加明确中断确认弹窗。
- **P1-C 手机遥控安全加固**：
  - 修复手机端动态渲染 XSS（`innerHTML` -> `document.createElement` + `textContent`）。
  - Token 升级为 128-bit 随机串，改走 URL Fragment + `X-Auth-Token` 请求头并清除地址栏；控制接口严格校验同源 `Origin`，新增按 IP 40 次/10 秒限流与 5 次失败锁定 60 秒。
- **P1-D SIMD 40ms AEC 与单元测试扩充**：
  - `AcousticEchoCanceller` 滤波窗口扩展至 40ms（1920 抽头 @ 48kHz），使用 `System.Numerics.Vector<float>` 连续线性缓冲 SIMD 向量化与 O(1) 增量范数大幅降低 CPU 开销；按通道独立缩放 AEC 参考信号。
  - 单元测试扩充至 11 项（新增正延迟回声+双讲保护、4 通道 SIMD 实时性能基准、完整混音轨与未完成会话检测、损坏 WAV 头自动修复、严格同源 CSRF 校验）。

## [v0.6.0] - 2026-12-12
- **P0 稳定性与热更新升级（不中断会议）**：
  - **配置热更新**：`AudioRoutingEngine.UpdateConfig` 仅在更换虚拟声卡桥接端点时重建引擎；会议中开关 Dugan / 降噪、增删单路设备改为单通道热同步，不再整机断声。
  - **`DuganAutoMixer` 真·零 GC 优化**：复用内部字典缓存，彻底消除 10ms 实时混音热路径的每帧字典堆分配。
  - **软件 AEC 覆盖扩展**：支持在多台全向麦同桌并排（>=2 路）或开启 3.5mm 大厅音响时启用 NLMS AEC，单台 Jabra 保留其内置硬件 AEC 避免双层吃音。
  - **手机局域网遥控鉴权**：5188 遥控服务启动时生成随机 8 位会话 Token（自动附在显示链接 `?token=xxxx` 中），所有状态/控制接口均校验 `X-Auth-Token` 与同源防 CSRF，未授权请求返回 `401`。
  - **录音全链路容灾**：开录即原子写入 `session_manifest.json`，每 5 秒随 WAV 文件头一起原子刷盘 `speech_segments.json`，断电不再丢失参会人清单与时间轴。
  - **真机蓝牙体验优化**：蓝牙 HFP 设备自动放宽缓冲水位至 50ms，且忽略启动 500ms 预热、改为 5 秒内持续 >=3 次异常才报 `⚠ 抖动`；设备名含「耳机 / Headset / Ear / Buds」自动预判为 `🎧 入耳耳机`。
  - **私聊引擎级全局拦截（防泄密/防录音/防持久化污染）**：私聊状态改为引擎级 `IsPrivateDiscussion` 标志，不改写各通道配置；私聊期间自动拦截上麦与分轨录音（写静音并暂停 VAD），入耳耳机自动互通 N-1 对讲，手机遥控同步显示私聊状态。
  - **静音持续排空缓冲（消除 341ms 解除静音残留）**：静音期间照常读取环形缓冲并清零，杜绝解除静音时吐出静音期音频与数十秒高延迟。
  - **桥接端点自愈与启动告警**：`Start()` 返回各端点就绪状态并在失败时弹窗告警；VB-Cable / 3.5mm 端点纳入 1.5 秒自动重连与底栏红灯告警。
  - **异步后台录音 I/O 与单实例保护**：`MultitrackRecorder` 改用对象池队列 + 独立写盘线程，隔离磁盘卡顿/满盘异常并增加开录前 100MB 余量检查；`App` 增加单实例 `Mutex`，重复启动自动唤起托盘窗口。
  - **P1 并发安全与音质精修**：热移除通道改为 `MixLoop` 帧尾延迟安全释放（防 `rnnoise.dll` 并发释放崩溃）；Dugan 自动混音改用 AGC 前 RMS 保留远近麦声学电平差。
  - **P1/P2 现场防呆与工程健壮性补齐**：
    - 录音中途新增通道自动动态加轨并按主轨帧数补静音对齐；声学校准或切换虚拟声卡前对进行中的录音弹窗确认并同步复位按钮状态。
    - 拦截误将 `CABLE Output` 接入为麦克风，以及虚拟麦写入与远端回传选到同一根虚拟线的回环自激配置。
    - 混合大会场默认抑制桌面全向麦对讲串入入耳耳机；刷新设备列表保留暂时离线的已接入通道，并支持换 USB 接收器按 `ContainerId`/物理槽位兜底匹配。
    - 配置文件 `config.json` 与 `presets.json` 迁至 `%AppData%\ConfAudioHub` 并改为临时文件原子写入（自动兼容迁移旧目录配置）；全局热键冲突与手机遥控退回 `localhost` 时给出明确提示。
  - **开源工程底盘**：新增 MIT `LICENSE` 与 `tests/ConfAudioHub.UnitTests`（6 项 xUnit 单元测试，覆盖 Dugan 零 GC、前置 RMS 分离度、环形缓冲预热、NLMS AEC、异步录音落盘与中途加轨静音对齐）。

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
