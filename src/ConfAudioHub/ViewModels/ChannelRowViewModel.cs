using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using ConfAudioHub.Models;
using ConfAudioHub.Services;

namespace ConfAudioHub.ViewModels;

public sealed class ChannelRowViewModel : INotifyPropertyChanged
{
    private static readonly SolidColorBrush LedOffBrush = new(Color.FromRgb(28, 37, 54));      // #1C2536
    private static readonly SolidColorBrush LedGreenBrush = new(Color.FromRgb(34, 197, 94));   // #22C55E
    private static readonly SolidColorBrush LedAmberBrush = new(Color.FromRgb(245, 158, 11));  // #F59E0B
    private static readonly SolidColorBrush LedRedBrush = new(Color.FromRgb(239, 68, 68));     // #EF4444
    private static readonly SolidColorBrush SilentDotBrush = new(Color.FromRgb(51, 65, 85));   // #334155

    private static readonly SolidColorBrush OnlineBg = new(Color.FromRgb(20, 83, 45));         // #14532D
    private static readonly SolidColorBrush OnlineFg = new(Color.FromRgb(134, 239, 172));      // #86EFAC
    private static readonly SolidColorBrush WarnBg = new(Color.FromRgb(120, 53, 15));          // #78350F
    private static readonly SolidColorBrush WarnFg = new(Color.FromRgb(253, 230, 138));        // #FDE68A
    private static readonly SolidColorBrush OfflineBg = new(Color.FromRgb(127, 29, 29));       // #7F1D1D
    private static readonly SolidColorBrush OfflineFg = new(Color.FromRgb(252, 165, 165));     // #FCA5A5
    private static readonly SolidColorBrush IdleBg = new(Color.FromRgb(30, 41, 59));           // #1E293B
    private static readonly SolidColorBrush IdleFg = new(Color.FromRgb(148, 163, 184));        // #94A3B8

    private bool _isSelectedForVirtualMic;
    private bool _isExpanded;
    private string _label;
    private string? _pairedRenderDeviceId;
    private string _pairedRenderDeviceName = LocalizationService.Get("Str_Chan_Unpaired", "未配对耳机听筒");
    private ChannelDeviceRole _deviceRole = ChannelDeviceRole.Speakerphone;
    private bool _muted;
    private bool _sendToConference = true;
    private bool _sendToLocalIntercom = false;
    private bool _receiveConferenceAudio = true;
    private bool _receiveLocalIntercom = false;
    private float _inputGainDb;
    private float _noiseGateThresholdDb = -45.0f;
    private int _acousticDelayMs;

    // Live telemetry & health observability
    private float _inputLevelDb = -90.0f;
    private string _volumeStatusText = LocalizationService.Get("Str_Vol_Silent", "   -- dB 无声");
    private string _rawConnectionState = "待机";
    private ChannelTelemetry? _lastTelemetry;
    private bool _hasJitterWarning;
    private bool _isPrimarySpeaker;
    private string _healthSummaryText = LocalizationService.Get("Str_Health_IdleInit", "待机 · 等待启动或试麦");

    public string ChannelId { get; }
    public string CaptureDeviceId { get; }
    public string DeviceName { get; }
    public string? HardwareSlot { get; }
    public string? ContainerId { get; }
    private readonly string _rawDeviceName;
    public string CategoryTag => DeviceOptionViewModel.DetectCategoryTag(_rawDeviceName);
    public bool IsLikelyVirtualCable { get; }

    public event Action<ChannelRowViewModel>? LiveParamChanged;
    public event Action<ChannelRowViewModel>? SelectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public ChannelRowViewModel(string channelId, AudioDeviceDto captureDevice)
    {
        ChannelId = channelId;
        CaptureDeviceId = captureDevice.Id;
        HardwareSlot = captureDevice.HardwareSlot;
        ContainerId = captureDevice.ContainerId;
        DeviceName = string.IsNullOrWhiteSpace(captureDevice.HardwareSlot) ? captureDevice.Name : $"{captureDevice.Name} ({captureDevice.HardwareSlot})";
        _rawDeviceName = captureDevice.Name;
        _deviceRole = DetectInitialRole(captureDevice.Name);
        _label = DeviceName;
        IsLikelyVirtualCable =
            captureDevice.Name.Contains("CABLE", StringComparison.OrdinalIgnoreCase) ||
            captureDevice.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase);
    }

    private static ChannelDeviceRole DetectInitialRole(string deviceName)
    {
        // Default to Speakerphone (Jabra Speak 750 / tabletop conference mic) unless name clearly indicates an in-ear headset
        if (deviceName.Contains("Jabra Speak", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("Speakerphone", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("Poly Sync", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("Conference", StringComparison.OrdinalIgnoreCase))
            return ChannelDeviceRole.Speakerphone;

        string[] headsetHints = { "AirPods", "Buds", "FreeBuds", "WF-", "WH-", "Earbud", "Earphone", "Shokz", "Beats", "Avantree", "BT-W", "QCY", "Edifier" };
        foreach (var hint in headsetHints)
        {
            if (deviceName.Contains(hint, StringComparison.OrdinalIgnoreCase))
                return ChannelDeviceRole.InEarHeadset;
        }
        return ChannelDeviceRole.Speakerphone;
    }

    public ChannelDeviceRole DeviceRole
    {
        get => _deviceRole;
        set
        {
            if (SetField(ref _deviceRole, value))
            {
                OnPropertyChanged(nameof(IsInEarHeadset));
                OnPropertyChanged(nameof(RoleToggleText));
                LiveParamChanged?.Invoke(this);
            }
        }
    }

    public bool IsInEarHeadset
    {
        get => _deviceRole == ChannelDeviceRole.InEarHeadset;
        set => DeviceRole = value ? ChannelDeviceRole.InEarHeadset : ChannelDeviceRole.Speakerphone;
    }

    public string RoleToggleText => _deviceRole == ChannelDeviceRole.InEarHeadset
        ? LocalizationService.Get("Str_Role_Headset", "🎧 入耳耳机")
        : LocalizationService.Get("Str_Role_Speakerphone", "🔊 全向麦");

    public bool IsSelectedForVirtualMic
    {
        get => _isSelectedForVirtualMic;
        set
        {
            if (SetField(ref _isSelectedForVirtualMic, value))
                SelectionChanged?.Invoke(this);
        }
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetField(ref _isExpanded, value))
            {
                OnPropertyChanged(nameof(DetailsVisibility));
                OnPropertyChanged(nameof(ExpandButtonText));
            }
        }
    }

    public Visibility DetailsVisibility => _isExpanded ? Visibility.Visible : Visibility.Collapsed;
    public string ExpandButtonText => _isExpanded
        ? LocalizationService.Get("Str_Btn_Collapse", "收起 ▴")
        : LocalizationService.Get("Str_Btn_Settings", "设置 ▾");

    public string Label
    {
        get => _label;
        set
        {
            if (SetField(ref _label, value))
                SelectionChanged?.Invoke(this);
        }
    }

    public string? PairedRenderDeviceId
    {
        get => _pairedRenderDeviceId;
        set
        {
            if (SetField(ref _pairedRenderDeviceId, value))
                SelectionChanged?.Invoke(this);
        }
    }

    public string PairedRenderDeviceName
    {
        get => _pairedRenderDeviceName;
        set => SetField(ref _pairedRenderDeviceName, value);
    }

    public bool Muted
    {
        get => _muted;
        set
        {
            if (SetField(ref _muted, value))
            {
                OnPropertyChanged(nameof(MuteButtonText));
                LiveParamChanged?.Invoke(this);
            }
        }
    }

    public string MuteButtonText => _muted
        ? LocalizationService.Get("Str_Btn_Muted", "已静音")
        : LocalizationService.Get("Str_Btn_Mute", "静音");

    public bool SendToConference
    {
        get => _sendToConference;
        set
        {
            if (SetField(ref _sendToConference, value))
                LiveParamChanged?.Invoke(this);
        }
    }

    public bool SendToLocalIntercom
    {
        get => _sendToLocalIntercom;
        set
        {
            if (SetField(ref _sendToLocalIntercom, value))
                LiveParamChanged?.Invoke(this);
        }
    }

    public bool ReceiveConferenceAudio
    {
        get => _receiveConferenceAudio;
        set
        {
            if (SetField(ref _receiveConferenceAudio, value))
                LiveParamChanged?.Invoke(this);
        }
    }

    public bool ReceiveLocalIntercom
    {
        get => _receiveLocalIntercom;
        set
        {
            if (SetField(ref _receiveLocalIntercom, value))
                LiveParamChanged?.Invoke(this);
        }
    }

    public float InputGainDb
    {
        get => _inputGainDb;
        set
        {
            if (SetField(ref _inputGainDb, value))
            {
                OnPropertyChanged(nameof(InputGainText));
                LiveParamChanged?.Invoke(this);
            }
        }
    }

    public string InputGainText => $"{_inputGainDb:+0;-0;0} dB";

    public float NoiseGateThresholdDb
    {
        get => _noiseGateThresholdDb;
        set
        {
            if (SetField(ref _noiseGateThresholdDb, value))
            {
                OnPropertyChanged(nameof(NoiseGateText));
                LiveParamChanged?.Invoke(this);
            }
        }
    }

    public string NoiseGateText => $"{_noiseGateThresholdDb:0} dB";

    public int AcousticDelayMs
    {
        get => _acousticDelayMs;
        set
        {
            if (SetField(ref _acousticDelayMs, Math.Clamp(value, 0, 140)))
                LiveParamChanged?.Invoke(this);
        }
    }

    public string VolumeStatusText
    {
        get => _volumeStatusText;
        private set => SetField(ref _volumeStatusText, value);
    }

    public string ConnectionState => LocalizeConnectionState(_rawConnectionState);

    private void SetRawConnectionState(string rawState)
    {
        if (_rawConnectionState == rawState) return;
        _rawConnectionState = rawState;
        OnPropertyChanged(nameof(ConnectionState));
        OnPropertyChanged(nameof(ConnectionBadgeBg));
        OnPropertyChanged(nameof(ConnectionBadgeFg));
    }

    private static string LocalizeConnectionState(string rawState) => rawState switch
    {
        "在线" => LocalizationService.Get("Str_Conn_Online", "在线"),
        "试麦" => LocalizationService.Get("Str_Conn_Preview", "试麦"),
        "重连中" => LocalizationService.Get("Str_Conn_Reconnecting", "重连中"),
        "已断开" => LocalizationService.Get("Str_Conn_Offline", "已断开"),
        _ => LocalizationService.Get("Str_Conn_Idle", "待机")
    };

    public Brush ConnectionBadgeBg => _rawConnectionState switch
    {
        "在线" or "试麦" => OnlineBg,
        "重连中" => WarnBg,
        "已断开" => OfflineBg,
        _ => IdleBg
    };

    public Brush ConnectionBadgeFg => _rawConnectionState switch
    {
        "在线" or "试麦" => OnlineFg,
        "重连中" => WarnFg,
        "已断开" => OfflineFg,
        _ => IdleFg
    };

    public Visibility JitterVisibility => _hasJitterWarning ? Visibility.Visible : Visibility.Collapsed;

    public bool IsPrimarySpeaker
    {
        get => _isPrimarySpeaker;
        private set
        {
            if (SetField(ref _isPrimarySpeaker, value))
                OnPropertyChanged(nameof(PrimarySpeakerVisibility));
        }
    }

    public Visibility PrimarySpeakerVisibility => _isPrimarySpeaker ? Visibility.Visible : Visibility.Collapsed;

    public string HealthSummaryText
    {
        get => _healthSummaryText;
        private set => SetField(ref _healthSummaryText, value);
    }

    public Brush VolumeIndicatorBrush =>
        _inputLevelDb >= -6.0f ? LedRedBrush :
        _inputLevelDb >= -18.0f ? LedAmberBrush :
        _inputLevelDb >= -55.0f ? LedGreenBrush :
        SilentDotBrush;

    public Brush Led1Brush => _inputLevelDb >= -55.0f ? LedGreenBrush : LedOffBrush;
    public Brush Led2Brush => _inputLevelDb >= -46.0f ? LedGreenBrush : LedOffBrush;
    public Brush Led3Brush => _inputLevelDb >= -38.0f ? LedGreenBrush : LedOffBrush;
    public Brush Led4Brush => _inputLevelDb >= -30.0f ? LedGreenBrush : LedOffBrush;
    public Brush Led5Brush => _inputLevelDb >= -24.0f ? LedGreenBrush : LedOffBrush;
    public Brush Led6Brush => _inputLevelDb >= -18.0f ? LedAmberBrush : LedOffBrush;
    public Brush Led7Brush => _inputLevelDb >= -12.0f ? LedAmberBrush : LedOffBrush;
    public Brush Led8Brush => _inputLevelDb >= -6.0f ? LedRedBrush : LedOffBrush;

    public void UpdateTelemetry(ChannelTelemetry t)
    {
        _lastTelemetry = t;
        _inputLevelDb = t.InputLevelDb;
        SetRawConnectionState(t.ConnectionState);

        if (_hasJitterWarning != t.HasJitterWarning)
        {
            _hasJitterWarning = t.HasJitterWarning;
            OnPropertyChanged(nameof(JitterVisibility));
        }
        IsPrimarySpeaker = t.IsPrimarySpeaker;

        VolumeStatusText =
            t.InputLevelDb >= -6.0f ? LocalizationService.Format("Str_Vol_ClipFmt", "{0,5:0.0} dB 过载", t.InputLevelDb) :
            t.InputLevelDb >= -18.0f ? LocalizationService.Format("Str_Vol_HotFmt", "{0,5:0.0} dB 偏大", t.InputLevelDb) :
            t.InputLevelDb >= -55.0f ? LocalizationService.Format("Str_Vol_OkFmt", "{0,5:0.0} dB 正常", t.InputLevelDb) :
            LocalizationService.Get("Str_Vol_Silent", "   -- dB 无声");

        string srText = t.NativeSampleRate > 0
            ? (t.NativeSampleRate <= 16000 ? $"{t.NativeSampleRate / 1000}kHz HFP" : $"{t.NativeSampleRate / 1000.0:0.#}kHz")
            : "--";

        HealthSummaryText = t.ConnectionState == "试麦"
            ? LocalizationService.Format("Str_Health_PreviewFmt", "试麦中 · 硬件采样率 {0}", srText)
            : LocalizationService.Format(
                "Str_Health_LiveFmt",
                "{0} · 缓冲 ~{1:0}ms · 声学对齐 {2}ms · 欠载/溢出 {3}/{4} · 自动混音 {5:0.0}dB",
                srText, t.EstimatedLatencyMs, _acousticDelayMs, t.UnderrunCount, t.OverflowCount, t.DuganGainDb);

        NotifyLeds();
    }

    public void ResetTelemetry()
    {
        _lastTelemetry = null;
        _inputLevelDb = -90.0f;
        SetRawConnectionState("待机");
        IsPrimarySpeaker = false;
        if (_hasJitterWarning)
        {
            _hasJitterWarning = false;
            OnPropertyChanged(nameof(JitterVisibility));
        }
        VolumeStatusText = LocalizationService.Get("Str_Vol_Silent", "   -- dB 无声");
        HealthSummaryText = LocalizationService.Get("Str_Health_IdleReset", "待机 · 可点击顶部「🎙 试麦」测试设备");
        NotifyLeds();
    }

    public void RefreshLocalizedLabels()
    {
        OnPropertyChanged(nameof(CategoryTag));
        OnPropertyChanged(nameof(RoleToggleText));
        OnPropertyChanged(nameof(ExpandButtonText));
        OnPropertyChanged(nameof(MuteButtonText));
        OnPropertyChanged(nameof(ConnectionState));
        if (string.IsNullOrWhiteSpace(_pairedRenderDeviceId))
        {
            PairedRenderDeviceName = LocalizationService.Get("Str_Chan_Unpaired", "未配对耳机听筒");
        }
        if (_lastTelemetry is not null)
        {
            UpdateTelemetry(_lastTelemetry);
        }
        else
        {
            VolumeStatusText = LocalizationService.Get("Str_Vol_Silent", "   -- dB 无声");
            HealthSummaryText = LocalizationService.Get("Str_Health_IdleReset", "待机 · 可点击顶部「🎙 试麦」测试设备");
        }
    }

    private void NotifyLeds()
    {
        OnPropertyChanged(nameof(VolumeIndicatorBrush));
        OnPropertyChanged(nameof(Led1Brush));
        OnPropertyChanged(nameof(Led2Brush));
        OnPropertyChanged(nameof(Led3Brush));
        OnPropertyChanged(nameof(Led4Brush));
        OnPropertyChanged(nameof(Led5Brush));
        OnPropertyChanged(nameof(Led6Brush));
        OnPropertyChanged(nameof(Led7Brush));
        OnPropertyChanged(nameof(Led8Brush));
    }

    public InputChannelConfig ToConfig() => new()
    {
        ChannelId = ChannelId,
        DeviceRole = DeviceRole,
        Label = string.IsNullOrWhiteSpace(Label) ? DeviceName : Label,
        CaptureDeviceId = CaptureDeviceId,
        PairedRenderDeviceId = string.IsNullOrWhiteSpace(PairedRenderDeviceId) ? null : PairedRenderDeviceId,
        HardwareSlot = HardwareSlot,
        ContainerId = ContainerId,
        Enabled = IsSelectedForVirtualMic,
        Muted = Muted,
        SendToConference = SendToConference,
        SendToLocalIntercom = SendToLocalIntercom,
        ReceiveConferenceAudio = ReceiveConferenceAudio,
        ReceiveLocalIntercom = ReceiveLocalIntercom,
        InputGainDb = InputGainDb,
        OutputGainDb = 0.0f,
        NoiseGateThresholdDb = NoiseGateThresholdDb,
        AcousticDelayMs = AcousticDelayMs,
        EnableAgc = true,
        EnableHighPass = true,
        EnableDenoiser = true
    };

    public void ApplySavedConfig(InputChannelConfig saved)
    {
        _isSelectedForVirtualMic = saved.Enabled;
        _deviceRole = saved.DeviceRole;
        _label = string.IsNullOrWhiteSpace(saved.Label) ? DeviceName : saved.Label;
        _pairedRenderDeviceId = saved.PairedRenderDeviceId;
        _muted = saved.Muted;
        _sendToConference = saved.SendToConference;
        _sendToLocalIntercom = saved.SendToLocalIntercom;
        _receiveConferenceAudio = saved.ReceiveConferenceAudio;
        _receiveLocalIntercom = saved.ReceiveLocalIntercom;
        _inputGainDb = saved.InputGainDb;
        _noiseGateThresholdDb = saved.NoiseGateThresholdDb;
        _acousticDelayMs = saved.AcousticDelayMs;
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
}
