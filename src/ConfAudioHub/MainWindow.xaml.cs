using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using ConfAudioHub.Engine;
using ConfAudioHub.Models;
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
    private static readonly SolidColorBrush RunningFg = new(Color.FromRgb(34, 197, 94));
    private static readonly SolidColorBrush StoppedBg = new(Color.FromRgb(35, 44, 61));
    private static readonly SolidColorBrush StoppedFg = new(Color.FromRgb(148, 163, 184));
    private static readonly SolidColorBrush AccentBrush = new(Color.FromRgb(59, 130, 246));
    private static readonly SolidColorBrush DangerBg = new(Color.FromRgb(185, 28, 28));

    private readonly AudioRoutingEngine _engine = new();
    private readonly DispatcherTimer _telemetryTimer;
    private readonly string _configPath = Path.Combine(AppContext.BaseDirectory, "config.json");

    private EngineConfig _savedConfig = new();
    private bool _suppressReload;

    public ObservableCollection<ChannelRowViewModel> ChannelRows { get; } = new();
    public ObservableCollection<AudioDeviceDto> RenderDeviceOptions { get; } = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
        ChannelsItemsControl.ItemsSource = ChannelRows;

        LoadSavedConfig();
        RefreshDeviceList();

        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _telemetryTimer.Tick += TelemetryTimer_Tick;
        _telemetryTimer.Start();
    }

    private void LoadSavedConfig()
    {
        if (!File.Exists(_configPath)) return;
        try
        {
            var cfg = JsonSerializer.Deserialize<EngineConfig>(File.ReadAllText(_configPath), JsonOpts);
            if (cfg is not null)
                _savedConfig = cfg;
        }
        catch { }
    }

    private void PersistConfig(EngineConfig cfg)
    {
        try
        {
            File.WriteAllText(_configPath, JsonSerializer.Serialize(cfg, JsonOpts));
        }
        catch { }
    }

    private void RefreshDeviceList()
    {
        _suppressReload = true;
        try
        {
            var devices = _engine.ListDevices();
            var captures = devices.Where(d => d.Flow == "Capture").ToList();
            var renders = devices.Where(d => d.Flow == "Render").ToList();

            var emptyRender = new AudioDeviceDto(string.Empty, "-- 未选择 --", "Render", false);
            var emptyCapture = new AudioDeviceDto(string.Empty, "-- 未选择 --", "Capture", false);

            var renderComboList = new List<AudioDeviceDto> { emptyRender };
            renderComboList.AddRange(renders);

            var captureComboList = new List<AudioDeviceDto> { emptyCapture };
            captureComboList.AddRange(captures);

            RenderDeviceOptions.Clear();
            foreach (var r in renderComboList)
                RenderDeviceOptions.Add(r);

            VirtualMicCombo.ItemsSource = renderComboList;
            RoomSpkCombo.ItemsSource = renderComboList;
            VirtualSpkCombo.ItemsSource = captureComboList;

            // Auto-pick VB-Cable if first run and user has not chosen yet
            string micId = _savedConfig.VirtualMicRenderDeviceId;
            if (string.IsNullOrWhiteSpace(micId))
            {
                micId = renders.FirstOrDefault(r => r.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase))?.Id ?? string.Empty;
            }
            VirtualMicCombo.SelectedValue = micId;
            VirtualSpkCombo.SelectedValue = _savedConfig.VirtualSpeakerCaptureDeviceId ?? string.Empty;
            RoomSpkCombo.SelectedValue = _savedConfig.RoomSpeakerRenderDeviceId ?? string.Empty;
            DuganCheckBox.IsChecked = _savedConfig.EnableDuganAutoMix;

            // Populate every active Capture device as a selectable row
            var savedByCaptureId = _savedConfig.Channels
                .Where(c => !string.IsNullOrWhiteSpace(c.CaptureDeviceId))
                .GroupBy(c => c.CaptureDeviceId)
                .ToDictionary(g => g.Key, g => g.First());

            foreach (var old in ChannelRows)
            {
                old.LiveParamChanged -= OnRowLiveParamChanged;
                old.SelectionChanged -= OnRowSelectionChanged;
            }
            ChannelRows.Clear();
            foreach (var cap in captures)
            {
                string chId = savedByCaptureId.TryGetValue(cap.Id, out var prev)
                    ? prev.ChannelId
                    : Guid.NewGuid().ToString("N")[..8];

                var row = new ChannelRowViewModel(chId, cap);
                if (prev is not null)
                {
                    row.ApplySavedConfig(prev);
                }

                row.LiveParamChanged += OnRowLiveParamChanged;
                row.SelectionChanged += OnRowSelectionChanged;
                ChannelRows.Add(row);
            }

            UpdateFooterHint();
        }
        finally
        {
            _suppressReload = false;
        }
    }

    private EngineConfig BuildConfigFromUi()
    {
        return new EngineConfig
        {
            VirtualMicRenderDeviceId = VirtualMicCombo.SelectedValue as string ?? string.Empty,
            VirtualSpeakerCaptureDeviceId = VirtualSpkCombo.SelectedValue as string ?? string.Empty,
            RoomSpeakerRenderDeviceId = string.IsNullOrWhiteSpace(RoomSpkCombo.SelectedValue as string)
                ? null
                : RoomSpkCombo.SelectedValue as string,
            EnableDuganAutoMix = DuganCheckBox.IsChecked == true,
            ConferenceMasterGainDb = _savedConfig.ConferenceMasterGainDb,
            RemoteReturnGainDb = _savedConfig.RemoteReturnGainDb,
            LocalIntercomGainDb = _savedConfig.LocalIntercomGainDb,
            Channels = ChannelRows.Select(r => r.ToConfig()).ToList()
        };
    }

    private void OnRowLiveParamChanged(ChannelRowViewModel row)
    {
        if (_suppressReload) return;
        _engine.PatchChannel(row.ChannelId, ch =>
        {
            ch.Muted = row.Muted;
            ch.SendToConference = row.SendToConference;
            ch.SendToLocalIntercom = row.SendToLocalIntercom;
            ch.ReceiveConferenceAudio = row.ReceiveConferenceAudio;
            ch.ReceiveLocalIntercom = row.ReceiveLocalIntercom;
            ch.InputGainDb = row.InputGainDb;
            ch.NoiseGateThresholdDb = row.NoiseGateThresholdDb;
        });
    }

    private void OnRowSelectionChanged(ChannelRowViewModel row)
    {
        if (_suppressReload) return;
        UpdateFooterHint();
        if (_engine.IsRunning)
        {
            ApplyAndPersistConfig();
        }
    }

    private void ApplyAndPersistConfig()
    {
        var cfg = BuildConfigFromUi();
        _savedConfig = cfg;
        PersistConfig(cfg);
        _engine.UpdateConfig(cfg);
    }

    private void RefreshDevices_Click(object sender, RoutedEventArgs e)
    {
        _savedConfig = BuildConfigFromUi();
        RefreshDeviceList();
    }

    private void SaveConfig_Click(object sender, RoutedEventArgs e)
    {
        ApplyAndPersistConfig();
        FooterStatusText.Text = $"配置已保存到 {_configPath}（已选 {ChannelRows.Count(r => r.IsSelectedForVirtualMic)} 路虚拟声卡输入）";
    }

    private void ToggleEngine_Click(object sender, RoutedEventArgs e)
    {
        if (_engine.IsRunning)
        {
            _engine.Stop();
            UpdateRunningVisuals(false);
            return;
        }

        var cfg = BuildConfigFromUi();
        if (string.IsNullOrWhiteSpace(cfg.VirtualMicRenderDeviceId))
        {
            MessageBox.Show(
                "请先在上方选择「虚拟麦克风写入端」（例如 CABLE Input (VB-Audio Virtual Cable)）。",
                "未选择虚拟声卡",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (!cfg.Channels.Any(c => c.Enabled))
        {
            MessageBox.Show(
                "请至少勾选 1 路蓝牙耳机或 Line-In 设备作为虚拟声卡的输入。",
                "未勾选输入通道",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        _savedConfig = cfg;
        PersistConfig(cfg);
        _engine.UpdateConfig(cfg);
        var warnings = _engine.Start();
        UpdateRunningVisuals(_engine.IsRunning);
        if (warnings.Count > 0)
        {
            MessageBox.Show(
                string.Join("\n", warnings),
                "部分音频设备打开失败",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void BridgeCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_suppressReload) return;
        if (_engine.IsRunning)
            ApplyAndPersistConfig();
    }

    private void DuganCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressReload) return;
        if (_engine.IsRunning)
            ApplyAndPersistConfig();
    }

    private void SelectAllPhysical_Click(object sender, RoutedEventArgs e)
    {
        _suppressReload = true;
        foreach (var row in ChannelRows)
        {
            if (!row.IsLikelyVirtualCable)
                row.IsSelectedForVirtualMic = true;
        }
        _suppressReload = false;
        UpdateFooterHint();
        if (_engine.IsRunning) ApplyAndPersistConfig();
    }

    private void UnselectAll_Click(object sender, RoutedEventArgs e)
    {
        _suppressReload = true;
        foreach (var row in ChannelRows)
            row.IsSelectedForVirtualMic = false;
        _suppressReload = false;
        UpdateFooterHint();
        if (_engine.IsRunning) ApplyAndPersistConfig();
    }

    private void UpdateRunningVisuals(bool running)
    {
        StatusBadge.Background = running ? RunningBg : StoppedBg;
        StatusBadgeText.Foreground = running ? RunningFg : StoppedFg;
        StatusBadgeText.Text = running ? "运行中 · 48kHz / 10ms" : "已停止";

        ToggleEngineBtn.Content = running ? "停止混音引擎" : "启动混音引擎";
        ToggleEngineBtn.Background = running ? DangerBg : AccentBrush;
        ToggleEngineBtn.BorderBrush = running ? DangerBg : AccentBrush;
        UpdateFooterHint();
    }

    private void UpdateFooterHint()
    {
        int selectedCount = ChannelRows.Count(r => r.IsSelectedForVirtualMic);
        FooterStatusText.Text = _engine.IsRunning
            ? $"引擎运行中（48kHz / 10ms）· 当前已汇总 {selectedCount} 路输入至虚拟麦克风 · 勾选/取消通道将自动热重载。"
            : $"就绪：已勾选 {selectedCount} 路设备作为虚拟声卡输入，点击「启动混音引擎」开始实时混音。";
    }

    private static double DbToPct(float db) => Math.Clamp(((db + 60.0) / 60.0) * 100.0, 0.0, 100.0);

    private void TelemetryTimer_Tick(object? sender, EventArgs e)
    {
        var t = _engine.GetTelemetry();
        ConfOutMeter.Value = DbToPct(t.ConferenceOutLevelDb);
        RemoteInMeter.Value = DbToPct(t.RemoteInLevelDb);

        var statsMap = t.Channels.ToDictionary(c => c.ChannelId);
        foreach (var row in ChannelRows)
        {
            if (statsMap.TryGetValue(row.ChannelId, out var ch))
            {
                row.InputLevelPct = DbToPct(ch.InputLevelDb);
                row.VoiceActive = ch.VoiceActive;
                row.DuganGainText = $"自动混音: {ch.DuganGainDb:0.0} dB";
                row.DriftText = $"时钟同步: {ch.ResampleRatio:0.0000}x";
            }
            else
            {
                row.InputLevelPct = 0;
                row.VoiceActive = false;
                row.DuganGainText = "自动混音: 0.0 dB";
                row.DriftText = "时钟同步: 1.0000x";
            }
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _telemetryTimer.Stop();
        PersistConfig(BuildConfigFromUi());
        _engine.Dispose();
    }
}
