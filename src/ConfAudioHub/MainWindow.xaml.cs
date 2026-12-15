using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ConfAudioHub.Engine;
using ConfAudioHub.Models;
using ConfAudioHub.Services;
using ConfAudioHub.ViewModels;

namespace ConfAudioHub;

public partial class MainWindow : Window
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static readonly SolidColorBrush RunningBg = new(Color.FromArgb(46, 34, 197, 94));
    private static readonly SolidColorBrush RunningFg = new(Color.FromRgb(74, 222, 128));
    private static readonly SolidColorBrush PreviewBg = new(Color.FromArgb(46, 59, 130, 246));
    private static readonly SolidColorBrush PreviewFg = new(Color.FromRgb(147, 197, 253));
    private static readonly SolidColorBrush StoppedBg = new(Color.FromRgb(32, 41, 59));
    private static readonly SolidColorBrush StoppedFg = new(Color.FromRgb(148, 163, 184));
    private static readonly SolidColorBrush AccentBrush = new(Color.FromRgb(59, 130, 246));
    private static readonly SolidColorBrush DangerBg = new(Color.FromRgb(220, 38, 38));
    private static readonly SolidColorBrush RecordIdleBg = new(Color.FromRgb(42, 27, 36));

    private static readonly SolidColorBrush LedOff = new(Color.FromRgb(28, 37, 54));
    private static readonly SolidColorBrush LedGreen = new(Color.FromRgb(34, 197, 94));
    private static readonly SolidColorBrush LedAmber = new(Color.FromRgb(245, 158, 11));
    private static readonly SolidColorBrush LedRed = new(Color.FromRgb(239, 68, 68));
    private static readonly SolidColorBrush DuckActiveBg = new(Color.FromRgb(69, 42, 14));
    private static readonly SolidColorBrush DuckActiveFg = new(Color.FromRgb(253, 224, 71));
    private static readonly SolidColorBrush DuckIdleBg = new(Color.FromRgb(20, 28, 43));
    private static readonly SolidColorBrush DuckIdleFg = new(Color.FromRgb(124, 144, 176));
    private static readonly SolidColorBrush PerfDotIdle = new(Color.FromRgb(100, 116, 139));
    private static readonly SolidColorBrush SceneIdleBg = new(Color.FromRgb(30, 39, 59));
    private static readonly SolidColorBrush SceneIdleBorder = new(Color.FromRgb(38, 51, 74));
    private static readonly SolidColorBrush SceneActiveBg = new(Color.FromRgb(17, 69, 67));
    private static readonly SolidColorBrush SceneActiveBorder = new(Color.FromRgb(20, 184, 166));

    private readonly AudioRoutingEngine _engine = new();
    private readonly PresetManager _presetManager = new();
    private readonly DispatcherTimer _telemetryTimer;
    private readonly string _configPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ConfAudioHub",
        "config.json");
    private readonly string _legacyConfigPath = Path.Combine(AppContext.BaseDirectory, "config.json");

    private readonly List<ChannelRowViewModel> _allChannels = new();

    private SystemTrayService? _trayService;
    private GlobalHotkeyService? _hotkeyService;
    private LanRemoteControlServer? _lanRemote;
    private HealthCheckResult? _lastHealthCheck;
    private EngineConfig _savedConfig = new();
    private bool _suppressReload = true;
    private bool _allowRealExit;
    private string _resolvedMeetingMicName = string.Empty;
    private readonly Process _currentProcess = Process.GetCurrentProcess();
    private DateTime _lastPerfSampleUtc = DateTime.UtcNow;
    private TimeSpan _lastCpuTime = TimeSpan.Zero;
    private int _perfTickCounter;

    private readonly Border[] _masterOutLeds;
    private readonly Border[] _masterInLeds;
    private readonly Border[] _roomSpkLeds;

    public ObservableCollection<ChannelRowViewModel> ActiveChannels { get; } = new();
    public ObservableCollection<ChannelRowViewModel> UnselectedChannels { get; } = new();
    public ObservableCollection<DeviceOptionViewModel> RenderDeviceOptions { get; } = new();
    public ObservableCollection<DeviceOptionViewModel> CaptureDeviceOptions { get; } = new();
    public ObservableCollection<PresetEntry> Presets { get; } = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;

        ActiveChannelsItemsControl.ItemsSource = ActiveChannels;
        UnselectedChannelsItemsControl.ItemsSource = UnselectedChannels;
        PresetCombo.ItemsSource = Presets;

        _masterOutLeds = new[] { MasterOutLed1, MasterOutLed2, MasterOutLed3, MasterOutLed4, MasterOutLed5, MasterOutLed6, MasterOutLed7, MasterOutLed8 };
        _masterInLeds = new[] { MasterInLed1, MasterInLed2, MasterInLed3, MasterInLed4, MasterInLed5, MasterInLed6, MasterInLed7, MasterInLed8 };
        _roomSpkLeds = new[] { RoomSpkLed1, RoomSpkLed2, RoomSpkLed3, RoomSpkLed4, RoomSpkLed5, RoomSpkLed6, RoomSpkLed7, RoomSpkLed8 };

        _engine.DevicesChanged += () => Dispatcher.BeginInvoke(() =>
        {
            FooterStatusText.Text = LocalizationService.Get("Str_Footer_DeviceChanged", "检测到系统音频设备变更：正在自动保活重连已接入通道（未接入设备可点「刷新」更新列表）。");
        });

        _engine.RecordingFaulted += err => Dispatcher.BeginInvoke(() =>
        {
            RecordBtn.IsEnabled = true;
            RecordBtn.Content = LocalizationService.Get("Str_Btn_StartRec", "⏺ 开始分轨录制");
            RecordBtn.Background = RecordIdleBg;
            RecordingStatusText.Text = LocalizationService.Get("Str_Rec_Faulted", "⚠ 录制已异常中止（通话不受影响）");
            FooterStatusText.Text = err;
            MessageBox.Show(err, LocalizationService.Get("Str_Dlg_RecDiskWarn", "多轨录音磁盘告警"), MessageBoxButton.OK, MessageBoxImage.Warning);
        });

        _engine.RecordingWarning += warn => Dispatcher.BeginInvoke(() =>
        {
            FooterStatusText.Text = LocalizationService.Format("Str_Footer_RecWarnFmt", "⚠ 录音提示：{0}", warn);
        });

        LoadSavedConfig();
        RefreshPresetsList();
        RefreshDeviceList();
        RunStartupHealthCheck(showDialog: false);
        HighlightActiveSceneButton(SceneJabraBtn);

        bool needBridgeSetup = string.IsNullOrWhiteSpace(VirtualMicCombo.SelectedValue as string);
        BridgeDrawerToggle.IsChecked = needBridgeSetup;
        BridgeDrawer.Visibility = needBridgeSetup ? Visibility.Visible : Visibility.Collapsed;

        _trayService = new SystemTrayService(
            onShowWindow: () => Dispatcher.Invoke(RestoreFromTray),
            onToggleEngine: () => Dispatcher.Invoke(() => ToggleEngine_Click(this, new RoutedEventArgs())),
            onToggleMuteAll: () => Dispatcher.Invoke(ToggleMuteAllHotkey),
            onExitApp: () => Dispatcher.Invoke(ForceExitApplication)
        );

        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _telemetryTimer.Tick += TelemetryTimer_Tick;
        _telemetryTimer.Start();
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _hotkeyService = new GlobalHotkeyService(
            this,
            onMuteAll: () => Dispatcher.Invoke(ToggleMuteAllHotkey),
            onPrivateDiscussion: () => Dispatcher.Invoke(() =>
            {
                PrivateDiscussionBtn.IsChecked = !(PrivateDiscussionBtn.IsChecked == true);
                PrivateDiscussion_Click(this, new RoutedEventArgs());
            })
        );
        var incompleteRecs = MultitrackRecorder.FindIncompleteSessions();
        if (incompleteRecs.Count > 0)
        {
            int repairedFiles = 0;
            foreach (var dir in incompleteRecs)
                repairedFiles += MultitrackRecorder.RepairIncompleteSession(dir);
            FooterStatusText.Text = repairedFiles > 0
                ? LocalizationService.Format("Str_Footer_RecRecoverRepairedFmt", "检测到 {0} 份上次异常中断的录音会话，已自动修复 {1} 个未封口 WAV 文件头，可点击录音目录查看。", incompleteRecs.Count, repairedFiles)
                : LocalizationService.Format("Str_Footer_RecRecoverKeptFmt", "检测到 {0} 份上次异常中断的录音会话（已自动保留已写盘的 WAV 分轨，可点击录音目录查看）。", incompleteRecs.Count);
        }
        if (!string.IsNullOrWhiteSpace(_hotkeyService.ConflictWarning))
            FooterStatusText.Text = _hotkeyService.ConflictWarning;
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeWindow_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowRootBorder is null) return;
        WindowRootBorder.Padding = WindowState == WindowState.Maximized ? new Thickness(6) : new Thickness(0);
    }

    public void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void ForceExitApplication()
    {
        _allowRealExit = true;
        Close();
    }

    private void ToggleMuteAllHotkey()
    {
        if (ActiveChannels.Count == 0) return;
        bool allMuted = ActiveChannels.All(c => c.Muted);
        foreach (var ch in ActiveChannels)
            ch.Muted = !allMuted;
        FooterStatusText.Text = allMuted ? LocalizationService.Get("Str_Footer_HotkeyUnmuted", "热键触发：已取消全体静音。") : LocalizationService.Get("Str_Footer_HotkeyMuted", "热键触发：已全体静音。");
    }

    private void LoadSavedConfig()
    {
        string pathToRead = File.Exists(_configPath)
            ? _configPath
            : (File.Exists(_legacyConfigPath) ? _legacyConfigPath : string.Empty);
        if (string.IsNullOrEmpty(pathToRead)) return;
        try
        {
            var cfg = JsonSerializer.Deserialize<EngineConfig>(File.ReadAllText(pathToRead), JsonOpts);
            if (cfg is not null)
                _savedConfig = cfg;
        }
        catch { }
    }

    private void PersistConfig(EngineConfig cfg)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            string tmp = _configPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, JsonOpts));
            File.Move(tmp, _configPath, overwrite: true);
        }
        catch { }
    }

    private void RefreshPresetsList()
    {
        Presets.Clear();
        foreach (var p in _presetManager.LoadAll())
            Presets.Add(p);
        if (Presets.Count > 0 && PresetCombo.SelectedIndex < 0)
            PresetCombo.SelectedIndex = 0;
    }

    private void RefreshDeviceList()
    {
        _suppressReload = true;
        try
        {
            var devices = _engine.ListDevices();
            var captures = devices.Where(d => d.Flow == "Capture").ToList();
            var renders = devices.Where(d => d.Flow == "Render").ToList();

            RenderDeviceOptions.Clear();
            RenderDeviceOptions.Add(new DeviceOptionViewModel(new AudioDeviceDto(string.Empty, LocalizationService.Get("Str_Opt_NoOutput", "-- 未选择输出设备 --"), "Render", false), true));
            foreach (var r in renders)
                RenderDeviceOptions.Add(new DeviceOptionViewModel(r));

            CaptureDeviceOptions.Clear();
            CaptureDeviceOptions.Add(new DeviceOptionViewModel(new AudioDeviceDto(string.Empty, LocalizationService.Get("Str_Opt_NoInput", "-- 未选择采集设备 --"), "Capture", false), true));
            foreach (var c in captures)
                CaptureDeviceOptions.Add(new DeviceOptionViewModel(c));

            VirtualMicCombo.ItemsSource = RenderDeviceOptions;
            RoomSpkCombo.ItemsSource = RenderDeviceOptions;
            VirtualSpkCombo.ItemsSource = CaptureDeviceOptions;

            string micId = _savedConfig.VirtualMicRenderDeviceId;
            if (string.IsNullOrWhiteSpace(micId))
            {
                micId = renders.FirstOrDefault(r => r.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase))?.Id ?? string.Empty;
            }
            VirtualMicCombo.SelectedValue = micId;
            VirtualSpkCombo.SelectedValue = _savedConfig.VirtualSpeakerCaptureDeviceId ?? string.Empty;
            RoomSpkCombo.SelectedValue = _savedConfig.RoomSpeakerRenderDeviceId ?? string.Empty;
            DuganCheckBox.IsChecked = _savedConfig.EnableDuganAutoMix;
            DenoiserCheckBox.IsChecked = _savedConfig.EnableGlobalDenoiser;
            SoftwareAecCheckBox.IsChecked = _savedConfig.EnableSoftwareAec;
            RemoteDuckingCheckBox.IsChecked = _savedConfig.EnableRemoteDucking;
            RoomSpkEnabledToggle.IsChecked = _savedConfig.RoomSpeakerEnabled;
            RoomSpkEnabledToggle.Content = _savedConfig.RoomSpeakerEnabled ? LocalizationService.Get("Str_RoomPa_On", "已开启") : LocalizationService.Get("Str_RoomPa_Off", "已静音");
            RoomSpkGainSlider.Value = _savedConfig.RoomSpeakerGainDb;
            RoomSpkGainText.Text = $"{_savedConfig.RoomSpeakerGainDb:+0;-0;0} dB";

            var savedChannels = _savedConfig.Channels
                .Where(c => !string.IsNullOrWhiteSpace(c.CaptureDeviceId))
                .ToList();
            var matchedSavedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            _allChannels.Clear();
            foreach (var cap in captures)
            {
                InputChannelConfig? prev = savedChannels.FirstOrDefault(c =>
                    !matchedSavedIds.Contains(c.ChannelId) &&
                    string.Equals(c.CaptureDeviceId, cap.Id, StringComparison.OrdinalIgnoreCase));

                if (prev is null && !string.IsNullOrWhiteSpace(cap.ContainerId))
                {
                    prev = savedChannels.FirstOrDefault(c =>
                        !matchedSavedIds.Contains(c.ChannelId) &&
                        !string.IsNullOrWhiteSpace(c.ContainerId) &&
                        string.Equals(c.ContainerId, cap.ContainerId, StringComparison.OrdinalIgnoreCase));
                }

                if (prev is null && !string.IsNullOrWhiteSpace(cap.HardwareSlot))
                {
                    prev = savedChannels.FirstOrDefault(c =>
                        !matchedSavedIds.Contains(c.ChannelId) &&
                        !string.IsNullOrWhiteSpace(c.HardwareSlot) &&
                        string.Equals(c.HardwareSlot, cap.HardwareSlot, StringComparison.OrdinalIgnoreCase));
                }

                string chId;
                if (prev is not null)
                {
                    matchedSavedIds.Add(prev.ChannelId);
                    chId = prev.ChannelId;
                }
                else
                {
                    chId = Guid.NewGuid().ToString("N")[..8];
                }

                var row = new ChannelRowViewModel(chId, cap);
                if (prev is not null)
                {
                    row.ApplySavedConfig(prev);
                }
                else
                {
                    row.DeviceRole = InferDefaultDeviceRole(cap.Name);
                    if (!string.IsNullOrWhiteSpace(cap.ContainerId))
                    {
                        // Auto-pair Capture & Render on the exact same USB Bluetooth Dongle via ContainerId
                        var matchingRender = renders.FirstOrDefault(r =>
                            !string.IsNullOrWhiteSpace(r.ContainerId) &&
                            r.ContainerId.Equals(cap.ContainerId, StringComparison.OrdinalIgnoreCase));
                        if (matchingRender is not null)
                            row.PairedRenderDeviceId = matchingRender.Id;
                    }
                }

                row.LiveParamChanged += OnRowLiveParamChanged;
                row.SelectionChanged += OnRowSelectionChanged;
                _allChannels.Add(row);
            }

            // Preserve previously enabled channels that are temporarily offline so "刷新" never wipes their names/gains
            foreach (var offline in savedChannels.Where(c => c.Enabled && !matchedSavedIds.Contains(c.ChannelId)))
            {
                var placeholderDto = new AudioDeviceDto(
                    offline.CaptureDeviceId,
                    string.IsNullOrWhiteSpace(offline.Label) ? LocalizationService.Get("Str_Chan_OfflineFallback", "离线设备") : offline.Label,
                    "Capture",
                    false,
                    offline.HardwareSlot,
                    offline.ContainerId);
                var row = new ChannelRowViewModel(offline.ChannelId, placeholderDto);
                row.ApplySavedConfig(offline);
                row.LiveParamChanged += OnRowLiveParamChanged;
                row.SelectionChanged += OnRowSelectionChanged;
                _allChannels.Add(row);
            }

            RebuildChannelGroups();
            UpdateDeviceAssignmentStates();
            UpdateFooterHint();
        }
        finally
        {
            _suppressReload = false;
        }
    }

    private void RebuildChannelGroups()
    {
        ActiveChannels.Clear();
        UnselectedChannels.Clear();

        foreach (var ch in _allChannels)
        {
            if (ch.IsSelectedForVirtualMic)
                ActiveChannels.Add(ch);
            else
                UnselectedChannels.Add(ch);
        }

        ActiveSectionTitle.Text = LocalizationService.Format("Str_ActiveSection_Fmt", "已接入虚拟声卡（{0} 路）", ActiveChannels.Count);
        UnselectedSectionTitle.Text = LocalizationService.Format("Str_UnselectedSection_Fmt", "其他未选设备（{0} 路）", UnselectedChannels.Count);
        EmptyActiveHint.Visibility = ActiveChannels.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (ActiveChannels.Count == 0)
            UnselectedExpander.IsExpanded = true;
    }

    private void UpdateDeviceAssignmentStates()
    {
        string virtualMicId = VirtualMicCombo.SelectedValue as string ?? string.Empty;
        string virtualSpkId = VirtualSpkCombo.SelectedValue as string ?? string.Empty;
        string roomSpkId = RoomSpkCombo.SelectedValue as string ?? string.Empty;

        var renderOwners = new Dictionary<string, List<string>>();
        void AddRenderOwner(string? id, string owner)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            if (!renderOwners.TryGetValue(id, out var list))
            {
                list = new List<string>();
                renderOwners[id] = list;
            }
            list.Add(owner);
        }

        AddRenderOwner(virtualMicId, LocalizationService.Get("Str_Owner_VirtualMic", "虚拟麦克风"));
        AddRenderOwner(roomSpkId, LocalizationService.Get("Str_Owner_RoomPa", "公共音箱"));

        foreach (var row in _allChannels)
        {
            if (!string.IsNullOrWhiteSpace(row.PairedRenderDeviceId))
            {
                string shortLabel = string.IsNullOrWhiteSpace(row.Label) ? LocalizationService.Get("Str_Owner_Participant", "参会者") : row.Label;
                if (shortLabel.Length > 10) shortLabel = shortLabel[..10] + "…";
                AddRenderOwner(row.PairedRenderDeviceId, shortLabel);
            }
        }

        var renderNameById = new Dictionary<string, string>();
        foreach (var opt in RenderDeviceOptions)
        {
            if (!opt.IsEmptyOption)
            {
                renderNameById[opt.Id] = $"{opt.CategoryTag} {opt.RawName}";
                string? owner = renderOwners.TryGetValue(opt.Id, out var owners) ? string.Join("/", owners) : null;
                opt.SetAssignment(owner);
            }
        }

        var captureOwners = new Dictionary<string, List<string>>();
        void AddCaptureOwner(string? id, string owner)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            if (!captureOwners.TryGetValue(id, out var list))
            {
                list = new List<string>();
                captureOwners[id] = list;
            }
            list.Add(owner);
        }

        AddCaptureOwner(virtualSpkId, LocalizationService.Get("Str_Owner_VirtualSpk", "虚拟扬声器"));
        foreach (var row in _allChannels)
        {
            if (row.IsSelectedForVirtualMic)
                AddCaptureOwner(row.CaptureDeviceId, LocalizationService.Get("Str_Owner_InMix", "已接入混音"));
        }

        foreach (var opt in CaptureDeviceOptions)
        {
            if (!opt.IsEmptyOption)
            {
                string? owner = captureOwners.TryGetValue(opt.Id, out var owners) ? string.Join("/", owners) : null;
                opt.SetAssignment(owner);
            }
        }

        foreach (var row in _allChannels)
        {
            if (!string.IsNullOrWhiteSpace(row.PairedRenderDeviceId) &&
                renderNameById.TryGetValue(row.PairedRenderDeviceId, out var outName))
                row.PairedRenderDeviceName = LocalizationService.Format("Str_Chan_PairedFmt", "听筒：{0}", outName);
            else
                row.PairedRenderDeviceName = LocalizationService.Get("Str_Chan_Unpaired", "未配对耳机听筒");
        }

        var selectedMicRender = RenderDeviceOptions.FirstOrDefault(o => !o.IsEmptyOption && o.Id == virtualMicId);
        _resolvedMeetingMicName = ResolvePairedMeetingInputName(selectedMicRender?.RawName);

        MeetingMicNameText.Text = string.IsNullOrWhiteSpace(_resolvedMeetingMicName)
            ? LocalizationService.Get("Str_Bridge_SelectVirtualMic", "点击右侧「⚙ 虚拟声卡」选择通道")
            : _resolvedMeetingMicName;

        var selectedSpkCapture = CaptureDeviceOptions.FirstOrDefault(o => !o.IsEmptyOption && o.Id == virtualSpkId);
        string meetingSpkName = ResolvePairedMeetingOutputName(selectedSpkCapture?.RawName);
        int pairedHeadsetCount = ActiveChannels.Count(r => !string.IsNullOrWhiteSpace(r.PairedRenderDeviceId));

        MeetingSpkHintText.Text = string.IsNullOrWhiteSpace(meetingSpkName)
            ? LocalizationService.Get("Str_Bridge_MeetingSpkUnsetLong", "视频会议「扬声器」：未配置远端回传通道（如需耳机听会议声，请选择 CABLE-B Output）")
            : LocalizationService.Format("Str_Bridge_MeetingSpkFmt", "视频会议「扬声器 / 输出设备」请选择：{0}", meetingSpkName);

        var selectedRoomRender = RenderDeviceOptions.FirstOrDefault(o => !o.IsEmptyOption && o.Id == roomSpkId);
        RoomSpkNameText.Text = selectedRoomRender is not null
            ? $"{selectedRoomRender.CategoryTag} {selectedRoomRender.DisplayNameWithSlot}"
            : LocalizationService.Get("Str_RoomPa_UnselectedLong", "未选择（在「⚙ 虚拟声卡」中指定耳机口/调音台）");
        MasterSummaryText.Text = LocalizationService.Format("Str_MasterSummary_Fmt", "已接入输入：{0} 路 · 已配对耳机：{1} 路", ActiveChannels.Count, pairedHeadsetCount);
    }

    private string ResolvePairedMeetingInputName(string? renderRawName)
    {
        if (string.IsNullOrWhiteSpace(renderRawName)) return string.Empty;
        string expected = renderRawName.Contains("Input", StringComparison.OrdinalIgnoreCase)
            ? renderRawName.Replace("Input", "Output", StringComparison.OrdinalIgnoreCase)
            : renderRawName;

        var exactMatch = CaptureDeviceOptions.FirstOrDefault(c =>
            !c.IsEmptyOption && c.RawName.Equals(expected, StringComparison.OrdinalIgnoreCase));
        if (exactMatch is not null) return exactMatch.RawName;

        var fuzzyMatch = CaptureDeviceOptions.FirstOrDefault(c =>
            !c.IsEmptyOption && c.RawName.Contains("Output", StringComparison.OrdinalIgnoreCase) && c.IsVirtualCable);
        return fuzzyMatch?.RawName ?? expected;
    }

    private string ResolvePairedMeetingOutputName(string? captureRawName)
    {
        if (string.IsNullOrWhiteSpace(captureRawName)) return string.Empty;
        string expected = captureRawName.Contains("Output", StringComparison.OrdinalIgnoreCase)
            ? captureRawName.Replace("Output", "Input", StringComparison.OrdinalIgnoreCase)
            : captureRawName;

        var exactMatch = RenderDeviceOptions.FirstOrDefault(r =>
            !r.IsEmptyOption && r.RawName.Equals(expected, StringComparison.OrdinalIgnoreCase));
        return exactMatch?.RawName ?? expected;
    }

    private EngineConfig BuildConfigFromUi() => new()
    {
        VirtualMicRenderDeviceId = VirtualMicCombo?.SelectedValue as string ?? string.Empty,
        VirtualSpeakerCaptureDeviceId = VirtualSpkCombo?.SelectedValue as string ?? string.Empty,
        RoomSpeakerRenderDeviceId = string.IsNullOrWhiteSpace(RoomSpkCombo?.SelectedValue as string)
            ? null : RoomSpkCombo?.SelectedValue as string,
        RoomSpeakerEnabled = RoomSpkEnabledToggle?.IsChecked == true,
        RoomSpeakerGainDb = (float)(RoomSpkGainSlider?.Value ?? 0.0),
        EnableDuganAutoMix = DuganCheckBox?.IsChecked == true,
        EnableGlobalDenoiser = DenoiserCheckBox?.IsChecked == true,
        EnableSoftwareAec = SoftwareAecCheckBox?.IsChecked == true,
        EnableRemoteDucking = RemoteDuckingCheckBox?.IsChecked == true,
        EnableSmartPickup = _savedConfig.EnableSmartPickup,
        RemoteDuckingAttenuationDb = _savedConfig.RemoteDuckingAttenuationDb,
        ConferenceMasterGainDb = _savedConfig.ConferenceMasterGainDb,
        RemoteReturnGainDb = _savedConfig.RemoteReturnGainDb,
        LocalIntercomGainDb = _savedConfig.LocalIntercomGainDb,
        Channels = _allChannels.Select(r => r.ToConfig()).ToList()
    };

    private void OpenTutorial_Click(object sender, RoutedEventArgs e)
    {
        var win = new TutorialWindow { Owner = this };
        win.ShowDialog();
    }

    private void ApplySceneRouting(ChannelDeviceRole? forceRole, bool roomSpkOn, bool duckingOn, string statusMsg)
    {
        foreach (var ch in _allChannels)
        {
            if (forceRole.HasValue)
                ch.DeviceRole = forceRole.Value;

            bool isHeadset = ch.DeviceRole == ChannelDeviceRole.InEarHeadset;
            ch.SendToConference = true;
            ch.ReceiveConferenceAudio = isHeadset || (!roomSpkOn && forceRole == ChannelDeviceRole.Speakerphone);
            ch.SendToLocalIntercom = forceRole != ChannelDeviceRole.Speakerphone;
            ch.ReceiveLocalIntercom = isHeadset;
        }

        RoomSpkEnabledToggle.IsChecked = roomSpkOn;
        RoomSpkEnabledToggle.Content = roomSpkOn ? LocalizationService.Get("Str_RoomPa_On", "已开启") : LocalizationService.Get("Str_RoomPa_Off", "已静音");
        _engine.SetRoomSpeakerLive(roomSpkOn, (float)RoomSpkGainSlider.Value);

        RemoteDuckingCheckBox.IsChecked = duckingOn;
        _engine.SetRemoteDuckingLive(duckingOn, _savedConfig.RemoteDuckingAttenuationDb);
        DuganCheckBox.IsChecked = true;
        DenoiserCheckBox.IsChecked = true;
        FooterStatusText.Text = statusMsg;
    }

    private void HighlightActiveSceneButton(Button activeBtn)
    {
        Button[] all = { SceneJabraBtn, SceneJabraPaBtn, SceneHeadsetBtn, SceneHybridBtn };
        foreach (var btn in all)
        {
            bool on = ReferenceEquals(btn, activeBtn);
            btn.Background = on ? SceneActiveBg : SceneIdleBg;
            btn.BorderBrush = on ? SceneActiveBorder : SceneIdleBorder;
        }
    }

    private void ApplyJabraDefaultMode_Click(object sender, RoutedEventArgs e)
    {
        HighlightActiveSceneButton(SceneJabraBtn);
        ApplySceneRouting(ChannelDeviceRole.Speakerphone, roomSpkOn: false, duckingOn: false,
            LocalizationService.Get("Str_Footer_SceneJabra", "已切换为「Jabra 默认模式」：关闭本地对讲与现场音响防啸叫，开启 Dugan 自动混音。"));
    }

    private void ApplyJabraPaMode_Click(object sender, RoutedEventArgs e)
    {
        HighlightActiveSceneButton(SceneJabraPaBtn);
        ApplySceneRouting(ChannelDeviceRole.Speakerphone, roomSpkOn: true, duckingOn: true,
            LocalizationService.Get("Str_Footer_SceneJabraPa", "已切换为「Jabra 拾音 + 大厅调音台」：Jabra 专职拾音，已自动开启远端外放防回声闪避。"));
    }

    private void ApplyInEarHeadsetMode_Click(object sender, RoutedEventArgs e)
    {
        HighlightActiveSceneButton(SceneHeadsetBtn);
        ApplySceneRouting(ChannelDeviceRole.InEarHeadset, roomSpkOn: false, duckingOn: false,
            LocalizationService.Get("Str_Footer_SceneHeadset", "已切换为「入耳式蓝牙耳机场景」：开启听远端 + N-1 本地对讲（严格排除本人声音防回声）。"));
    }

    private void ApplyHybridHallMode_Click(object sender, RoutedEventArgs e)
    {
        HighlightActiveSceneButton(SceneHybridBtn);
        int spkCount = ActiveChannels.Count(c => c.DeviceRole == ChannelDeviceRole.Speakerphone);
        int hsCount = ActiveChannels.Count(c => c.DeviceRole == ChannelDeviceRole.InEarHeadset);
        ApplySceneRouting(null, roomSpkOn: true, duckingOn: true,
            LocalizationService.Format("Str_Footer_SceneHybridFmt", "已切换为「混合大会场」：{0} 路全向麦（纯拾音+防回声）+ 现场音响 + {1} 路入耳耳机（听远端+现场）。", spkCount, hsCount));
    }

    private void PreviewMicToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_engine.IsRunning)
        {
            PreviewMicToggle.IsChecked = false;
            FooterStatusText.Text = LocalizationService.Get("Str_Footer_AlreadyRunning", "混音引擎已在运行中，各通道实时音量灯已开启。");
            return;
        }

        if (PreviewMicToggle.IsChecked == true)
        {
            var candidates = _allChannels
                .Where(c => !c.IsLikelyVirtualCable)
                .Select(c => (c.ChannelId, c.CaptureDeviceId, c.Label));
            _engine.StartPreviewMeters(candidates);
            UnselectedExpander.IsExpanded = true;
            StatusBadge.Background = PreviewBg;
            StatusBadgeText.Foreground = PreviewFg;
            StatusBadgeText.Text = LocalizationService.Get("Str_Status_Previewing", "试麦认领中");
            FooterStatusText.Text = LocalizationService.Get("Str_Footer_PreviewOn", "试麦模式已开启：对着任意蓝牙耳机说话，对应设备的 8 段音量灯会立刻跳动！");
        }
        else
        {
            _engine.StopPreviewMeters();
            UpdateRunningVisuals(false);
            FooterStatusText.Text = LocalizationService.Get("Str_Footer_PreviewOff", "已退出试麦模式。");
        }
    }

    private async void PlayChime_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not ChannelRowViewModel row) return;
        if (string.IsNullOrWhiteSpace(row.PairedRenderDeviceId))
        {
            MessageBox.Show(LocalizationService.Get("Str_Dlg_SelectPairedFirst", "请先为该通道选择配对的耳机听筒设备。"), LocalizationService.Get("Str_Dlg_Notice", "提示"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        btn.IsEnabled = false;
        FooterStatusText.Text = LocalizationService.Format("Str_Footer_ChimeFmt", "正在向「{0}」播放确认提示音...", row.PairedRenderDeviceName);
        await _engine.PlayTestChimeAsync(row.PairedRenderDeviceId);
        btn.IsEnabled = true;
    }

    private void ToggleRecording_Click(object sender, RoutedEventArgs e)
    {
        if (!_engine.IsRunning)
        {
            MessageBox.Show(LocalizationService.Get("Str_Dlg_StartMixBeforeRec", "请先点击右上角「启动混音」，再开始多轨分角色录制。"), LocalizationService.Get("Str_Dlg_Notice", "提示"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_engine.IsRecording || _engine.RecorderState == RecorderState.Stopping)
        {
            string? dir = _engine.StopRecording();
            if (_engine.RecorderState == RecorderState.Stopping)
            {
                RecordBtn.IsEnabled = false;
                RecordBtn.Content = LocalizationService.Get("Str_Btn_FlushingRec", "⏳ 收尾落盘中...");
                RecordBtn.Background = StoppedBg;
                RecordingStatusText.Text = LocalizationService.Get("Str_Rec_FlushingHint", "⏳ 后台写盘收尾中，请稍候...");
                FooterStatusText.Text = LocalizationService.Get("Str_Footer_RecFlushing", "录音正在后台完成最后落盘，收尾完成后将自动保存关闭。");
            }
            else
            {
                RecordBtn.IsEnabled = true;
                RecordBtn.Content = LocalizationService.Get("Str_Btn_StartRec", "⏺ 开始分轨录制");
                RecordBtn.Background = RecordIdleBg;
                RecordingStatusText.Text = LocalizationService.Format("Str_Rec_SavedFmt", "已保存至：{0}", dir);
                FooterStatusText.Text = LocalizationService.Format("Str_Footer_RecSavedFmt", "多轨分角色录音已保存（每路独立 WAV + session_manifest.json）：{0}", dir);
            }
        }
        else
        {
            try
            {
                string dir = _engine.StartRecording();
                RecordBtn.IsEnabled = true;
                RecordBtn.Content = LocalizationService.Get("Str_Btn_StopRec", "⏹ 停止录制");
                RecordBtn.Background = DangerBg;
                RecordingStatusText.Text = LocalizationService.Get("Str_Rec_Starting", "录制中 00:00:00");
                FooterStatusText.Text = LocalizationService.Format("Str_Footer_RecStartedFmt", "正在多轨分角色录制到：{0}", dir);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, LocalizationService.Get("Str_Dlg_RecStartFailed", "无法开始录制"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void OpenRecordingsFolder_Click(object sender, RoutedEventArgs e)
    {
        string dir = _engine.LastRecordingDirectory ?? MultitrackRecorder.DefaultRecordingsBaseDir;
        Directory.CreateDirectory(dir);
        try
        {
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch { }
    }

    private void ApplyPreset_Click(object sender, RoutedEventArgs e)
    {
        if (PresetCombo.SelectedItem is not PresetEntry entry) return;
        _savedConfig = entry.Config;
        PersistConfig(_savedConfig);
        bool wasRunning = _engine.IsRunning;
        RefreshDeviceList();
        if (wasRunning)
            _engine.UpdateConfig(BuildConfigFromUi());
        FooterStatusText.Text = LocalizationService.Format("Str_Footer_PresetAppliedFmt", "已切换到会议预设：「{0}」。", entry.Name);
    }

    private void SavePreset_Click(object sender, RoutedEventArgs e)
    {
        string name = NewPresetNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show(LocalizationService.Get("Str_Dlg_EnterPresetName", "请先输入预设名称。"), LocalizationService.Get("Str_Dlg_Notice", "提示"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var cfg = BuildConfigFromUi();
        _presetManager.SavePreset(name, cfg);
        RefreshPresetsList();
        PresetCombo.SelectedValue = name;
        FooterStatusText.Text = LocalizationService.Format("Str_Footer_PresetSavedFmt", "已保存会议室预设：「{0}」。", name);
    }

    private void DeletePreset_Click(object sender, RoutedEventArgs e)
    {
        if (PresetCombo.SelectedItem is not PresetEntry entry) return;
        _presetManager.DeletePreset(entry.Name);
        RefreshPresetsList();
        FooterStatusText.Text = LocalizationService.Format("Str_Footer_PresetDeletedFmt", "已删除预设：「{0}」。", entry.Name);
    }

    private void BridgeDrawerToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (BridgeDrawer is null) return;
        BridgeDrawer.Visibility = BridgeDrawerToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool HasVirtualCableLoopbackConflict(out string reason)
    {
        reason = string.Empty;
        string micId = VirtualMicCombo.SelectedValue as string ?? string.Empty;
        string spkId = VirtualSpkCombo.SelectedValue as string ?? string.Empty;
        if (string.IsNullOrWhiteSpace(micId) || string.IsNullOrWhiteSpace(spkId)) return false;

        var micOpt = RenderDeviceOptions.FirstOrDefault(o => !o.IsEmptyOption && o.Id == micId);
        var spkOpt = CaptureDeviceOptions.FirstOrDefault(o => !o.IsEmptyOption && o.Id == spkId);
        if (micOpt is null || spkOpt is null) return false;

        string expectedPairedCapture = ResolvePairedMeetingInputName(micOpt.RawName);
        if (!string.IsNullOrWhiteSpace(expectedPairedCapture) &&
            string.Equals(expectedPairedCapture, spkOpt.RawName, StringComparison.OrdinalIgnoreCase))
        {
            reason = LocalizationService.Format("Str_Dlg_LoopbackReasonFmt", "虚拟麦克风写入（{0}）与远端会议回传（{1}）属于同一根虚拟声卡线，会产生严重回声自激！\n\n请将远端会议回传改选为第二根虚拟线（如 CABLE-B Output）或留空。", micOpt.RawName, spkOpt.RawName);
            return true;
        }
        return false;
    }

    private void ResetRecordingButtonVisuals(string statusMsg)
    {
        RecordBtn.IsEnabled = true;
        RecordBtn.Content = LocalizationService.Get("Str_Btn_StartRec", "⏺ 开始分轨录制");
        RecordBtn.Background = RecordIdleBg;
        RecordingStatusText.Text = statusMsg;
    }

    private void BridgeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressReload) return;
        UpdateDeviceAssignmentStates();
        if (HasVirtualCableLoopbackConflict(out string loopReason))
        {
            MessageBox.Show(loopReason, LocalizationService.Get("Str_Dlg_LoopbackTitle", "虚拟声卡回环告警"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        if (_engine.IsRunning)
        {
            bool isRoomSpeakerOnly = ReferenceEquals(sender, RoomSpkCombo);
            if (!isRoomSpeakerOnly)
            {
                string recHint = _engine.IsRecording ? LocalizationService.Get("Str_Dlg_BridgeRestartRecHint", "\n当前正在进行的多轨录音也会被停止并保存。") : string.Empty;
                var res = MessageBox.Show(
                    LocalizationService.Format("Str_Dlg_BridgeRestartBodyFmt", "会议正在运行中，更换虚拟声卡通道需要重启混音引擎，会议音频将短暂中断约 1 秒。{0}\n\n是否确认切换？", recHint),
                    LocalizationService.Get("Str_Dlg_BridgeRestartTitle", "确认切换虚拟声卡"), MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                if (res != MessageBoxResult.OK)
                {
                    _suppressReload = true;
                    try
                    {
                        VirtualMicCombo.SelectedValue = _savedConfig.VirtualMicRenderDeviceId ?? string.Empty;
                        VirtualSpkCombo.SelectedValue = _savedConfig.VirtualSpeakerCaptureDeviceId ?? string.Empty;
                        UpdateDeviceAssignmentStates();
                    }
                    finally
                    {
                        _suppressReload = false;
                    }
                    return;
                }
                if (_engine.IsRecording)
                    ResetRecordingButtonVisuals(LocalizationService.Get("Str_Rec_StoppedByBridge", "已因切换虚拟声卡自动停止并保存"));
            }

            string? prevRoomId = _savedConfig.RoomSpeakerRenderDeviceId;
            string? swapWarning = ApplyAndPersistConfig();
            if (isRoomSpeakerOnly)
            {
                if (!string.IsNullOrWhiteSpace(swapWarning))
                {
                    _suppressReload = true;
                    try
                    {
                        RoomSpkCombo.SelectedValue = prevRoomId ?? string.Empty;
                        UpdateDeviceAssignmentStates();
                    }
                    finally
                    {
                        _suppressReload = false;
                    }
                    _savedConfig = BuildConfigFromUi();
                    PersistConfig(_savedConfig);
                    FooterStatusText.Text = $"⚠ {swapWarning}";
                    MessageBox.Show(swapWarning, LocalizationService.Get("Str_Dlg_PaSwapFailed", "现场音响切换失败"), MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                else if (string.IsNullOrWhiteSpace(RoomSpkCombo.SelectedValue as string))
                {
                    FooterStatusText.Text = LocalizationService.Get("Str_Footer_PaOff", "已关闭现场音响 / 调音台输出（会议音频未中断）。");
                }
                else
                {
                    FooterStatusText.Text = LocalizationService.Get("Str_Footer_PaSwapped", "现场音响 / 调音台输出已无缝热切换（会议音频未中断）。");
                }
            }
        }
    }

    private void CopyMeetingMicName_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_resolvedMeetingMicName))
        {
            BridgeDrawerToggle.IsChecked = true;
            FooterStatusText.Text = LocalizationService.Get("Str_Footer_SelectCableFirst", "请先在虚拟声卡设置中选择写入通道（如 CABLE Input）。");
            return;
        }
        Clipboard.SetText(_resolvedMeetingMicName);
        FooterStatusText.Text = LocalizationService.Format("Str_Footer_CopiedMicFmt", "已复制会议麦克风名称：{0}", _resolvedMeetingMicName);
    }

    private void AddChannel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is ChannelRowViewModel row)
        {
            if (row.IsLikelyVirtualCable)
            {
                var confirm = MessageBox.Show(
                    LocalizationService.Format("Str_Dlg_VirtualAddBodyFmt", "「{0}」是虚拟声卡通道，将其作为麦克风接入混音容易导致回环啸叫！\n\n确定要强行接入吗？", row.DeviceName),
                    LocalizationService.Get("Str_Dlg_VirtualAddTitle", "防止虚拟声卡回环"), MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.OK) return;
            }
            row.IsSelectedForVirtualMic = true;
        }
    }

    private void RemoveChannel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is ChannelRowViewModel row)
        {
            row.IsExpanded = false;
            row.IsSelectedForVirtualMic = false;
        }
    }

    private void OnRowLiveParamChanged(ChannelRowViewModel row)
    {
        if (_suppressReload) return;
        _engine.PatchChannel(row.ChannelId, ch =>
        {
            ch.DeviceRole = row.DeviceRole;
            ch.Muted = row.Muted;
            ch.SendToConference = row.SendToConference;
            ch.SendToLocalIntercom = row.SendToLocalIntercom;
            ch.ReceiveConferenceAudio = row.ReceiveConferenceAudio;
            ch.ReceiveLocalIntercom = row.ReceiveLocalIntercom;
            ch.InputGainDb = row.InputGainDb;
            ch.NoiseGateThresholdDb = row.NoiseGateThresholdDb;
            ch.AcousticDelayMs = row.AcousticDelayMs;
        });
    }

    private void CommitChannelSelectionChange()
    {
        RebuildChannelGroups();
        UpdateDeviceAssignmentStates();
        UpdateFooterHint();
        if (_engine.IsRunning) ApplyAndPersistConfig();
    }

    private void OnRowSelectionChanged(ChannelRowViewModel row)
    {
        if (_suppressReload) return;
        CommitChannelSelectionChange();
    }

    private string? ApplyAndPersistConfig()
    {
        var cfg = BuildConfigFromUi();
        _savedConfig = cfg;
        PersistConfig(cfg);
        return _engine.UpdateConfig(cfg);
    }

    private void RefreshDevices_Click(object sender, RoutedEventArgs e)
    {
        _savedConfig = BuildConfigFromUi();
        RefreshDeviceList();
    }

    private void SaveConfig_Click(object sender, RoutedEventArgs e)
    {
        ApplyAndPersistConfig();
        FooterStatusText.Text = LocalizationService.Format("Str_Footer_ConfigSavedFmt", "配置已保存（已接入 {0} 路输入至虚拟声卡）。", ActiveChannels.Count);
    }

    private void ToggleEngine_Click(object sender, RoutedEventArgs e)
    {
        if (_engine.IsRunning)
        {
            _engine.Stop();
            RecordBtn.IsEnabled = true;
            RecordBtn.Content = LocalizationService.Get("Str_Btn_StartRec", "⏺ 开始分轨录制");
            RecordBtn.Background = RecordIdleBg;
            UpdateRunningVisuals(false);
            return;
        }

        PreviewMicToggle.IsChecked = false;
        var cfg = BuildConfigFromUi();
        if (string.IsNullOrWhiteSpace(cfg.VirtualMicRenderDeviceId))
        {
            BridgeDrawerToggle.IsChecked = true;
            MessageBox.Show(LocalizationService.Get("Str_Dlg_NoVirtualMicBody", "请先在「⚙ 虚拟声卡」中选择虚拟声卡写入通道（例如 CABLE Input）。"), LocalizationService.Get("Str_Dlg_NoVirtualMicTitle", "未选择虚拟声卡"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (ActiveChannels.Count == 0)
        {
            UnselectedExpander.IsExpanded = true;
            MessageBox.Show(LocalizationService.Get("Str_Dlg_NoInputBody", "请先在下方点击「+ 接入」选择至少 1 路蓝牙耳机或 Line-In 输入设备。"), LocalizationService.Get("Str_Dlg_NoInputTitle", "未接入输入通道"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (HasVirtualCableLoopbackConflict(out string loopReason))
        {
            BridgeDrawerToggle.IsChecked = true;
            MessageBox.Show(loopReason, LocalizationService.Get("Str_Dlg_LoopbackBlockTitle", "虚拟声卡回环拦截"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _savedConfig = cfg;
        PersistConfig(cfg);
        _engine.UpdateConfig(cfg);
        var startReport = _engine.Start();
        UpdateRunningVisuals(_engine.IsRunning);

        var startWarnings = new List<string>();
        if (!startReport.VirtualMicReady)
            startWarnings.Add(LocalizationService.Get("Str_Dlg_WarnVirtualMic", "• 虚拟声卡写入通道（CABLE Input）打开失败，腾讯会议将听不到声音。"));
        if (startReport.VirtualSpeakerConfigured && !startReport.VirtualSpeakerReady)
            startWarnings.Add(LocalizationService.Get("Str_Dlg_WarnRemoteReturn", "• 远端会议回传通道（CABLE-B Output）打开失败，听筒将听不到线上发言。"));
        if (startReport.RoomSpeakerConfigured && cfg.RoomSpeakerEnabled && !startReport.RoomSpeakerReady)
            startWarnings.Add(LocalizationService.Get("Str_Dlg_WarnRoomPa", "• 现场调音台 / 3.5mm 耳机口打开失败，后台将持续尝试重连。"));
        if (startReport.ActiveChannelsReady < startReport.ActiveChannelsRequested)
            startWarnings.Add(LocalizationService.Format("Str_Dlg_WarnMicsFmt", "• 有 {0} 路麦克风未就绪，后台每 1.5 秒自动重连。", startReport.ActiveChannelsRequested - startReport.ActiveChannelsReady));

        if (startWarnings.Count > 0)
        {
            MessageBox.Show(
                LocalizationService.Get("Str_Dlg_EndpointWarnHeader", "混音引擎已启动，但以下端点打开失败（后台会自动重连）：\n\n") + string.Join("\n", startWarnings),
                LocalizationService.Get("Str_Dlg_EndpointWarnTitle", "音频端点告警"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RoomSpkLive_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressReload) return;
        bool on = RoomSpkEnabledToggle.IsChecked == true;
        RoomSpkEnabledToggle.Content = on ? LocalizationService.Get("Str_RoomPa_On", "已开启") : LocalizationService.Get("Str_RoomPa_Off", "已静音");
        _engine.SetRoomSpeakerLive(on, (float)RoomSpkGainSlider.Value);
        FooterStatusText.Text = on ? LocalizationService.Get("Str_Footer_PaEnabled", "已开启现场调音台 / 耳机口远端声音输出。") : LocalizationService.Get("Str_Footer_PaMuted", "已静音现场调音台 / 耳机口输出（蓝牙耳机不受影响）。");
    }

    private void RoomSpkGainSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (RoomSpkGainText is null) return;
        float db = (float)e.NewValue;
        RoomSpkGainText.Text = $"{db:+0;-0;0} dB";
        if (_suppressReload) return;
        _engine.SetRoomSpeakerLive(RoomSpkEnabledToggle.IsChecked == true, db);
    }

    private static ChannelDeviceRole InferDefaultDeviceRole(string deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
            return ChannelDeviceRole.Speakerphone;
        bool isSpeakerphone =
            deviceName.Contains("Speak", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("Speakerphone", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("全向", StringComparison.OrdinalIgnoreCase);
        if (isSpeakerphone)
            return ChannelDeviceRole.Speakerphone;

        bool isHeadset =
            deviceName.Contains("耳机", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("Headset", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("Ear", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("Buds", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("AirPods", StringComparison.OrdinalIgnoreCase);
        return isHeadset ? ChannelDeviceRole.InEarHeadset : ChannelDeviceRole.Speakerphone;
    }

    private void DuganCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressReload || DenoiserCheckBox is null) return;
        _engine.SetDspFlagsLive(DuganCheckBox.IsChecked == true, DenoiserCheckBox.IsChecked == true);
        _savedConfig = BuildConfigFromUi();
        PersistConfig(_savedConfig);
    }

    private void DenoiserCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressReload || DuganCheckBox is null) return;
        _engine.SetDspFlagsLive(DuganCheckBox.IsChecked == true, DenoiserCheckBox.IsChecked == true);
        _savedConfig = BuildConfigFromUi();
        PersistConfig(_savedConfig);
    }

    private void RemoteDuckingCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressReload || RemoteDuckingStatusText is null) return;
        bool on = RemoteDuckingCheckBox.IsChecked == true;
        _engine.SetRemoteDuckingLive(on, _savedConfig.RemoteDuckingAttenuationDb);
        RemoteDuckingStatusText.Text = on ? LocalizationService.Get("Str_Ducking_Standby", "闪避状态：待命中（远端发声时自动压低全向麦）") : LocalizationService.Get("Str_Ducking_Off", "闪避状态：未开启");
    }

    private void PrivateDiscussion_Click(object sender, RoutedEventArgs e)
    {
        bool enteringPrivate = PrivateDiscussionBtn.IsChecked == true;
        _engine.SetPrivateDiscussion(enteringPrivate);
        if (enteringPrivate)
        {
            PrivateDiscussionBtn.Content = LocalizationService.Get("Str_Btn_PrivateExit", "🔓 结束私聊（恢复上麦）");
            _trayService?.UpdateState(TrayVisualState.PrivateDiscussion, ActiveChannels.Count);
            FooterStatusText.Text = LocalizationService.Get("Str_Footer_PrivateEnter", "已进入「本地私下讨论」模式（引擎全局拦截）：远端与分轨录音均已静音，切换场景或新接麦也不会泄密。");
        }
        else
        {
            PrivateDiscussionBtn.Content = LocalizationService.Get("Str_Btn_PrivateEnter", "🔒 本地私下讨论 (Ctrl+Alt+P)");
            _trayService?.UpdateState(_engine.IsRunning ? TrayVisualState.Running : TrayVisualState.Stopped, ActiveChannels.Count);
            FooterStatusText.Text = LocalizationService.Get("Str_Footer_PrivateExit", "已结束私聊，恢复会议上麦发言与分轨录音。");
        }
    }

    private void MuteAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var ch in ActiveChannels) ch.Muted = true;
        FooterStatusText.Text = LocalizationService.Get("Str_Footer_MuteAll", "已将所有接入通道一键静音。");
    }

    private void UnmuteAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var ch in ActiveChannels) ch.Muted = false;
        FooterStatusText.Text = LocalizationService.Get("Str_Footer_UnmuteAll", "已取消所有通道静音。");
    }

    private void MuteByRole(ChannelDeviceRole role, string roleName, string keepName)
    {
        int cnt = 0;
        foreach (var ch in ActiveChannels.Where(c => c.DeviceRole == role))
        {
            ch.Muted = true;
            cnt++;
        }
        FooterStatusText.Text = LocalizationService.Format("Str_Footer_MuteRoleFmt", "已单独静音 {0} 路{1}（{2}保持发言）。", cnt, roleName, keepName);
    }

    private void MuteSpeakerphones_Click(object sender, RoutedEventArgs e) =>
        MuteByRole(ChannelDeviceRole.Speakerphone, LocalizationService.Get("Str_RoleName_Speakers", "桌面全向麦"), LocalizationService.Get("Str_RoleName_Headsets", "入耳耳机"));

    private void MuteHeadsets_Click(object sender, RoutedEventArgs e) =>
        MuteByRole(ChannelDeviceRole.InEarHeadset, LocalizationService.Get("Str_RoleName_Headsets", "入耳蓝牙耳机"), LocalizationService.Get("Str_RoleName_Speakers", "桌面全向麦"));

    private void SoftwareAecCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressReload || RemoteDuckingCheckBox is null || FooterStatusText is null) return;
        _engine.SetRemoteDuckingLive(
            RemoteDuckingCheckBox.IsChecked == true,
            _savedConfig.RemoteDuckingAttenuationDb,
            SoftwareAecCheckBox.IsChecked == true);
        FooterStatusText.Text = SoftwareAecCheckBox.IsChecked == true
            ? LocalizationService.Get("Str_Footer_AecOn", "已开启软件参考回声消除 (NLMS AEC)，双讲插话更清晰。")
            : LocalizationService.Get("Str_Footer_AecOff", "已关闭软件参考回声消除 (NLMS AEC)。");
    }

    private async void AutoCalibrate_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveChannels.Count == 0)
        {
            MessageBox.Show(LocalizationService.Get("Str_Dlg_CalibNeedInput", "请先接入至少 1 路 Jabra 或蓝牙麦克风后再进行声学校准。"), LocalizationService.Get("Str_Dlg_Notice", "提示"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string liveWarning = _engine.IsRunning
            ? LocalizationService.Get("Str_Dlg_CalibRunningWarn", "⚠ 注意：当前会议混音正在运行！执行完整声学校准将暂停会议音频约 3 秒并播放探测音") +
              (_engine.IsRecording ? LocalizationService.Get("Str_Dlg_CalibRunningRecHint", "，同时会停止并保存当前多轨录音") : "") + LocalizationService.Get("Str_Dlg_CalibRunningEnd", "。\n建议在会前空闲时执行。\n\n")
            : string.Empty;

        var confirm = MessageBox.Show(
            liveWarning +
            LocalizationService.Get("Str_Dlg_CalibBody", "即将开始约 3 秒的声学自动校准：\n\n1. 前 1 秒请保持会议室安静（测环境底噪与最佳噪声门限）。\n2. 随后音响或耳机将播放 0.2 秒探测音，测算声学延时与回声耦合度。\n3. 测算结果将自动更新各通道配置并保存。\n\n是否立即开始？"),
            _engine.IsRunning ? LocalizationService.Get("Str_Dlg_CalibTitleRunning", "会议中断确认 — 声学自动校准") : LocalizationService.Get("Str_Dlg_CalibTitle", "声学自动校准"),
            MessageBoxButton.OKCancel,
            _engine.IsRunning ? MessageBoxImage.Warning : MessageBoxImage.Question);

        if (confirm != MessageBoxResult.OK) return;

        bool wasRunning = _engine.IsRunning;
        if (wasRunning)
        {
            bool wasRecording = _engine.IsRecording;
            _engine.Stop();
            if (wasRecording)
                ResetRecordingButtonVisuals(LocalizationService.Get("Str_Rec_StoppedByCalib", "已因声学校准自动停止并保存"));
        }
        if (_engine.IsPreviewing)
        {
            _engine.StopPreviewMeters();
            PreviewMicToggle.IsChecked = false;
        }

        AutoCalibrateBtn.IsEnabled = false;
        AutoCalibrateBtn.Content = LocalizationService.Get("Str_Btn_AutoCalibrating", "⏳ 正在校准（请保持安静）...");
        FooterStatusText.Text = LocalizationService.Get("Str_Footer_Calibrating", "声学自动校准中：正在测量环境底噪与声学环路延时...");

        try
        {
            string? roomId = RoomSpkCombo.SelectedValue as string;
            var fallbackSpeaker = ActiveChannels.FirstOrDefault(c =>
                c.DeviceRole == ChannelDeviceRole.Speakerphone && !string.IsNullOrWhiteSpace(c.PairedRenderDeviceId));
            string? probeRenderId = !string.IsNullOrWhiteSpace(roomId) ? roomId : fallbackSpeaker?.PairedRenderDeviceId;
            string probeName = !string.IsNullOrWhiteSpace(roomId)
                ? (RoomSpkNameText.Text ?? LocalizationService.Get("Str_Calib_FallbackPa", "现场调音台/耳机口"))
                : (fallbackSpeaker?.Label ?? LocalizationService.Get("Str_Calib_FallbackSpk", "全向麦扬声器"));

            var chConfigs = ActiveChannels.Select(c => c.ToConfig()).ToList();
            var report = await AcousticCalibrator.RunAsync(chConfigs, probeRenderId, probeName);

            _suppressReload = true;
            try
            {
                foreach (var res in report.Channels)
                {
                    var row = ActiveChannels.FirstOrDefault(c => c.ChannelId == res.ChannelId);
                    if (row is null) continue;
                    row.NoiseGateThresholdDb = res.SuggestedGateDb;
                    row.AcousticDelayMs = res.MeasuredDelayMs;
                    row.InputGainDb = Math.Clamp(row.InputGainDb + res.SuggestedInputGainDeltaDb, -18f, 18f);
                }

                RemoteDuckingCheckBox.IsChecked = report.SuggestedRemoteDucking;
                _savedConfig.RemoteDuckingAttenuationDb = report.SuggestedDuckingAttenuationDb;
            }
            finally
            {
                _suppressReload = false;
            }

            ApplyAndPersistConfig();
            if (wasRunning)
            {
                _engine.Start();
                UpdateRunningVisuals(_engine.IsRunning);
            }

            string detailLines = string.Join("\n", report.Channels.Select(c =>
                LocalizationService.Format("Str_Dlg_CalibLineFmt", "• {0}：底噪 {1:0.0}dB → 门限 {2:0}dB | 延时 {3}ms | 耦合 {4:0}% | 增益微调 {5:+0;-0;0}dB", c.Label, c.NoiseFloorDb, c.SuggestedGateDb, c.MeasuredDelayMs, c.EchoCouplingRatio * 100, c.SuggestedInputGainDeltaDb)));

            FooterStatusText.Text = report.SummaryText;
            MessageBox.Show($"{report.SummaryText}\n\n{detailLines}", LocalizationService.Get("Str_Dlg_CalibDoneTitle", "声学校准完成（配置已自动更新）"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            AutoCalibrateBtn.IsEnabled = true;
            AutoCalibrateBtn.Content = LocalizationService.Get("Str_Btn_AutoCalibrate", "🎯 一键声学自动校准（测底噪/延时）");
        }
    }

    private void HealthCheck_Click(object sender, RoutedEventArgs e) => RunStartupHealthCheck(showDialog: true);

    private void RunStartupHealthCheck(bool showDialog)
    {
        var devices = _engine.ListDevices();
        _lastHealthCheck = StartupHealthChecker.RunCheck(devices);
        HealthCheckBtn.Content = _lastHealthCheck.SummaryBadgeText;
        HealthCheckBtn.Foreground = _lastHealthCheck.HasPrimaryVbCable && !_lastHealthCheck.HasDefaultConflict
            ? RunningFg
            : DuckActiveFg;
        if (showDialog)
        {
            MessageBox.Show(_lastHealthCheck.DetailReport, LocalizationService.Get("Str_HealthCheck_DialogTitle", "ConfAudioHub 环境自检报告"), MessageBoxButton.OK,
                _lastHealthCheck.HasPrimaryVbCable ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
    }

    private void LanRemoteToggle_Click(object sender, RoutedEventArgs e)
    {
        if (LanRemoteToggle.IsChecked == true)
        {
            _lanRemote ??= new LanRemoteControlServer(
                getStatus: () => _engine.GetTelemetry(),
                handleCommand: cmd => Dispatcher.Invoke(() =>
                {
                    switch (cmd)
                    {
                        case "mute-all": MuteAll_Click(this, new RoutedEventArgs()); break;
                        case "unmute-all": UnmuteAll_Click(this, new RoutedEventArgs()); break;
                        case "toggle-private":
                            PrivateDiscussionBtn.IsChecked = !(PrivateDiscussionBtn.IsChecked == true);
                            PrivateDiscussion_Click(this, new RoutedEventArgs());
                            break;
                        case "toggle-record":
                            if (_engine.IsRunning) ToggleRecording_Click(this, new RoutedEventArgs());
                            break;
                    }
                })
            );

            if (_lanRemote.Start(5188))
            {
                LanRemoteToggle.Content = LocalizationService.Get("Str_Lan_Running", "运行中");
                if (_lanRemote.IsLocalhostOnly)
                {
                    LanRemoteUrlText.Text = LocalizationService.Format("Str_Lan_LocalOnlyFmt", "仅本机可访问（手机访问请用管理员启动）：{0}", _lanRemote.DisplayUrl);
                    FooterStatusText.Text = LocalizationService.Format("Str_Footer_LanLocalFmt", "遥控台已启动（仅限本机，非管理员权限无法监听局域网）：{0}", _lanRemote.DisplayUrl);
                }
                else
                {
                    LanRemoteUrlText.Text = LocalizationService.Format("Str_Lan_ReadyFmt", "可信内网手机打开（128位口令）：{0}", _lanRemote.DisplayUrl);
                    FooterStatusText.Text = LocalizationService.Format("Str_Footer_LanReadyFmt", "手机遥控台已启动（HTTP 局域网模式，请仅在可信内网使用）：{0}", _lanRemote.DisplayUrl);
                }
            }
            else
            {
                LanRemoteToggle.IsChecked = false;
                LanRemoteUrlText.Text = LocalizationService.Get("Str_Lan_PortBusy", "端口 5188 占用或无权限");
            }
        }
        else
        {
            _lanRemote?.Stop();
            LanRemoteToggle.Content = LocalizationService.Get("Str_Lan_Start", "开启遥控");
            LanRemoteUrlText.Text = LocalizationService.Get("Str_Lan_Hint", "未开启 · 开启后手机浏览器可远程静音/私聊");
        }
    }

    private void SelectAllPhysical_Click(object sender, RoutedEventArgs e)
    {
        _suppressReload = true;
        foreach (var row in _allChannels)
        {
            if (!row.IsLikelyVirtualCable) row.IsSelectedForVirtualMic = true;
        }
        _suppressReload = false;
        CommitChannelSelectionChange();
    }

    private void UnselectAll_Click(object sender, RoutedEventArgs e)
    {
        _suppressReload = true;
        foreach (var row in _allChannels)
        {
            row.IsExpanded = false;
            row.IsSelectedForVirtualMic = false;
        }
        _suppressReload = false;
        CommitChannelSelectionChange();
    }

    private void ExitApp_Click(object sender, RoutedEventArgs e) => ForceExitApplication();

    private void UpdateRunningVisuals(bool running)
    {
        StatusBadge.Background = running ? RunningBg : StoppedBg;
        StatusBadgeText.Foreground = running ? RunningFg : StoppedFg;
        StatusBadgeText.Text = running ? LocalizationService.Get("Str_Status_Running", "● 运行中 · 48kHz") : LocalizationService.Get("Str_Status_Stopped", "● 已停止");

        ToggleEngineBtn.Content = running ? LocalizationService.Get("Str_Btn_StopMix", "停止混音") : LocalizationService.Get("Str_Btn_StartMix", "启动混音");
        ToggleEngineBtn.Background = running ? DangerBg : AccentBrush;
        ToggleEngineBtn.BorderBrush = running ? DangerBg : AccentBrush;

        var trayState = !running
            ? TrayVisualState.Stopped
            : (PrivateDiscussionBtn.IsChecked == true ? TrayVisualState.PrivateDiscussion : TrayVisualState.Running);
        _trayService?.UpdateState(trayState, ActiveChannels.Count);

        UpdateFooterHint();
    }

    private void UpdateFooterHint()
    {
        FooterStatusText.Text = _engine.IsRunning
            ? LocalizationService.Format("Str_Footer_RunningFmt", "引擎运行中（48kHz / 10ms）· 已汇总 {0} 路输入 · 支持热插拔自动重连与全局热键。", ActiveChannels.Count)
            : LocalizationService.Format("Str_Footer_StoppedFmt", "就绪：已接入 {0} 路设备，点击「启动混音」开始，或点「🎙 试麦认领」测试设备。", ActiveChannels.Count);
    }

    private static void UpdateLedStrip(Border[] leds, float db)
    {
        float[] thresholds = { -55f, -46f, -38f, -30f, -24f, -18f, -12f, -6f };
        for (int i = 0; i < leds.Length; i++)
        {
            if (db >= thresholds[i])
                leds[i].Background = i >= 7 ? LedRed : (i >= 5 ? LedAmber : LedGreen);
            else
                leds[i].Background = LedOff;
        }
    }

    private void TelemetryTimer_Tick(object? sender, EventArgs e)
    {
        var t = _engine.GetTelemetry();
        UpdateLedStrip(_masterOutLeds, t.ConferenceOutLevelDb);
        UpdateLedStrip(_masterInLeds, t.RemoteInLevelDb);
        UpdateLedStrip(_roomSpkLeds, t.RoomSpeakerOutLevelDb);

        MasterOutDbText.Text = t.ConferenceOutLevelDb > -85f ? $"{t.ConferenceOutLevelDb:0.0} dB" : "-- dB";
        MasterInDbText.Text = t.RemoteInLevelDb > -85f ? $"{t.RemoteInLevelDb:0.0} dB" : "-- dB";
        DenoiserBackendText.Text = LocalizationService.Format("Str_Dsp_DenoiserFmt", "降噪引擎：{0}（放 rnnoise.dll 自动升级 AI）", t.ActiveDenoiserBackend);
        if (RemoteDuckingCheckBox.IsChecked == true)
        {
            bool duckingNow = t.RemoteDuckingGainDb < -1.0f;
            RemoteDuckingBadge.Background = duckingNow ? DuckActiveBg : DuckIdleBg;
            RemoteDuckingStatusText.Foreground = duckingNow ? DuckActiveFg : DuckIdleFg;
            RemoteDuckingStatusText.Text = duckingNow
                ? LocalizationService.Format("Str_Ducking_ActiveFmt", "⚡ 防回声压低中（{0:0.0} dB）", t.RemoteDuckingGainDb)
                : LocalizationService.Get("Str_Ducking_Standby", "闪避状态：待命中（远端发声自动压低全向麦）");
        }
        else
        {
            RemoteDuckingBadge.Background = DuckIdleBg;
            RemoteDuckingStatusText.Foreground = DuckIdleFg;
            RemoteDuckingStatusText.Text = LocalizationService.Get("Str_Ducking_Off", "闪避状态：未开启");
        }

        // Update bottom performance bar once per second (20 * 50ms)
        if (++_perfTickCounter >= 20)
        {
            _perfTickCounter = 0;
            try
            {
                _currentProcess.Refresh();
                var nowUtc = DateTime.UtcNow;
                var cpuTime = _currentProcess.TotalProcessorTime;
                double elapsedMs = (nowUtc - _lastPerfSampleUtc).TotalMilliseconds;
                double cpuPct = elapsedMs > 100 && _lastCpuTime != TimeSpan.Zero
                    ? Math.Clamp((cpuTime - _lastCpuTime).TotalMilliseconds / (elapsedMs * Environment.ProcessorCount) * 100.0, 0.0, 100.0)
                    : 0.0;
                _lastPerfSampleUtc = nowUtc;
                _lastCpuTime = cpuTime;

                double memMb = _currentProcess.WorkingSet64 / (1024.0 * 1024.0);
                string modeTxt = !string.IsNullOrWhiteSpace(t.BridgeHealthWarning)
                    ? $"⚠ {t.BridgeHealthWarning}"
                    : (t.IsRunning ? (t.IsPrivateDiscussion ? LocalizationService.Get("Str_Mode_Private", "🔒 私聊中") : LocalizationService.Get("Str_Mode_Running", "运行正常")) : (t.IsPreviewing ? LocalizationService.Get("Str_Mode_Preview", "试麦中") : LocalizationService.Get("Str_Mode_Idle", "待机")));
                FooterStateDot.Fill = !string.IsNullOrWhiteSpace(t.BridgeHealthWarning)
                    ? LedRed
                    : (t.IsRunning ? (t.IsPrivateDiscussion ? LedAmber : LedGreen) : (t.IsPreviewing ? PreviewFg : PerfDotIdle));
                FooterPerfText.Text = LocalizationService.Format("Str_Footer_PerfFmt", "{0}  |  {1} 路接入  |  48kHz / 10ms  |  CPU {2:0.0}%  |  内存 {3:0.0} MB", modeTxt, ActiveChannels.Count, cpuPct, memMb);
            }
            catch { }
        }

        if (t.RecorderState == "Stopping")
        {
            RecordBtn.IsEnabled = false;
            RecordBtn.Content = LocalizationService.Get("Str_Btn_FlushingRec", "⏳ 收尾落盘中...");
            RecordingStatusText.Text = t.RecordingQueueDepth > 0
                ? LocalizationService.Format("Str_Rec_FlushingQueueFmt", "⏳ 后台写盘收尾中（剩余队列 {0}）...", t.RecordingQueueDepth)
                : LocalizationService.Get("Str_Rec_FlushingHint", "⏳ 后台写盘收尾中...");
        }
        else if (t.IsRecording)
        {
            if (!RecordBtn.IsEnabled)
                RecordBtn.IsEnabled = true;
            if (t.RecordingDroppedFrames > 0 || t.RecordingQueueDepth > 256)
                RecordingStatusText.Text = LocalizationService.Format("Str_Rec_LiveQueueFmt", "⏺ 录制中 {0}（队列 {1} | 丢帧 {2}）", t.RecordingDurationText, t.RecordingQueueDepth, t.RecordingDroppedFrames);
            else
                RecordingStatusText.Text = LocalizationService.Format("Str_Rec_LiveFmt", "⏺ 录制中 {0}（独立分轨 WAV）", t.RecordingDurationText);
        }
        else if (!RecordBtn.IsEnabled)
        {
            RecordBtn.IsEnabled = true;
            RecordBtn.Content = LocalizationService.Get("Str_Btn_StartRec", "⏺ 开始分轨录制");
            RecordBtn.Background = RecordIdleBg;
            string? savedDir = _engine.LastRecordingDirectory;
            RecordingStatusText.Text = !string.IsNullOrWhiteSpace(savedDir) ? LocalizationService.Format("Str_Rec_SavedFmt", "已保存至：{0}", savedDir) : LocalizationService.Get("Str_Rec_NotRecording", "未录制");
        }

        var statsMap = t.Channels.ToDictionary(c => c.ChannelId);
        foreach (var row in _allChannels)
        {
            if (statsMap.TryGetValue(row.ChannelId, out var ch))
                row.UpdateTelemetry(ch);
            else
                row.ResetTelemetry();
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // Guard against accidental close while meeting is running -> minimize to tray
        if (!_allowRealExit)
        {
            e.Cancel = true;
            Hide();
            _trayService?.ShowMinimizeHintOnce();
            return;
        }

        _telemetryTimer.Stop();
        PersistConfig(BuildConfigFromUi());
        _lanRemote?.Dispose();
        _hotkeyService?.Dispose();
        _trayService?.Dispose();
        _engine.Dispose();
    }
}
