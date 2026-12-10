using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using ConfAudioHub.Models;

namespace ConfAudioHub.ViewModels;

public sealed class ChannelRowViewModel : INotifyPropertyChanged
{
    private static readonly SolidColorBrush VadOnBrush = new(Color.FromRgb(34, 197, 94));
    private static readonly SolidColorBrush VadOffBrush = new(Color.FromRgb(51, 65, 85));

    private bool _isSelectedForVirtualMic;
    private string _label;
    private string? _pairedRenderDeviceId = string.Empty;
    private bool _muted;
    private bool _sendToConference = true;
    private bool _sendToLocalIntercom = true;
    private bool _receiveConferenceAudio = true;
    private bool _receiveLocalIntercom = true;
    private float _inputGainDb;
    private float _noiseGateThresholdDb = -45.0f;

    // Live telemetry
    private double _inputLevelPct;
    private bool _voiceActive;
    private string _duganGainText = "自动混音: 0.0 dB";
    private string _driftText = "时钟同步: 1.0000x";

    public string ChannelId { get; }
    public string CaptureDeviceId { get; }
    public string DeviceName { get; }
    public bool IsLikelyVirtualCable { get; }

    public event Action<ChannelRowViewModel>? LiveParamChanged;
    public event Action<ChannelRowViewModel>? SelectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public ChannelRowViewModel(string channelId, AudioDeviceDto captureDevice)
    {
        ChannelId = channelId;
        CaptureDeviceId = captureDevice.Id;
        DeviceName = captureDevice.Name;
        _label = captureDevice.Name;
        IsLikelyVirtualCable =
            captureDevice.Name.Contains("CABLE", StringComparison.OrdinalIgnoreCase) ||
            captureDevice.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase);
    }

    public bool IsSelectedForVirtualMic
    {
        get => _isSelectedForVirtualMic;
        set
        {
            if (SetField(ref _isSelectedForVirtualMic, value))
                SelectionChanged?.Invoke(this);
        }
    }

    public string Label
    {
        get => _label;
        set => SetField(ref _label, value);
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

    public bool Muted
    {
        get => _muted;
        set
        {
            if (SetField(ref _muted, value))
                LiveParamChanged?.Invoke(this);
        }
    }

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

    public double InputLevelPct
    {
        get => _inputLevelPct;
        set => SetField(ref _inputLevelPct, value);
    }

    public bool VoiceActive
    {
        get => _voiceActive;
        set
        {
            if (SetField(ref _voiceActive, value))
                OnPropertyChanged(nameof(VadBrush));
        }
    }

    public Brush VadBrush => _voiceActive ? VadOnBrush : VadOffBrush;

    public string DuganGainText
    {
        get => _duganGainText;
        set => SetField(ref _duganGainText, value);
    }

    public string DriftText
    {
        get => _driftText;
        set => SetField(ref _driftText, value);
    }

    public InputChannelConfig ToConfig() => new()
    {
        ChannelId = ChannelId,
        Label = string.IsNullOrWhiteSpace(Label) ? DeviceName : Label,
        CaptureDeviceId = CaptureDeviceId,
        PairedRenderDeviceId = string.IsNullOrWhiteSpace(PairedRenderDeviceId) ? null : PairedRenderDeviceId,
        Enabled = IsSelectedForVirtualMic,
        Muted = Muted,
        SendToConference = SendToConference,
        SendToLocalIntercom = SendToLocalIntercom,
        ReceiveConferenceAudio = ReceiveConferenceAudio,
        ReceiveLocalIntercom = ReceiveLocalIntercom,
        InputGainDb = InputGainDb,
        OutputGainDb = 0.0f,
        NoiseGateThresholdDb = NoiseGateThresholdDb,
        EnableAgc = true,
        EnableHighPass = true
    };

    public void ApplySavedConfig(InputChannelConfig saved)
    {
        _isSelectedForVirtualMic = saved.Enabled;
        _label = string.IsNullOrWhiteSpace(saved.Label) ? DeviceName : saved.Label;
        _pairedRenderDeviceId = string.IsNullOrWhiteSpace(saved.PairedRenderDeviceId) ? string.Empty : saved.PairedRenderDeviceId;
        _muted = saved.Muted;
        _sendToConference = saved.SendToConference;
        _sendToLocalIntercom = saved.SendToLocalIntercom;
        _receiveConferenceAudio = saved.ReceiveConferenceAudio;
        _receiveLocalIntercom = saved.ReceiveLocalIntercom;
        _inputGainDb = saved.InputGainDb;
        _noiseGateThresholdDb = saved.NoiseGateThresholdDb;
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
