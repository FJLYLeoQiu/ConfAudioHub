using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using ConfAudioHub.Models;

namespace ConfAudioHub.ViewModels;

/// <summary>
/// Represents an audio device option in ComboBox dropdowns with status pill, category tag,
/// hardware USB port slot tag (to distinguish identical USB Bluetooth dongles), and pure-white name.
/// </summary>
public sealed class DeviceOptionViewModel : INotifyPropertyChanged
{
    private static readonly SolidColorBrush DeviceNameBrush = new(Color.FromRgb(255, 255, 255));       // #FFFFFF
    private static readonly SolidColorBrush EmptyNameBrush = new(Color.FromRgb(148, 163, 184));        // #94A3B8

    private static readonly SolidColorBrush AssignedBadgeBg = new(Color.FromRgb(120, 53, 15));         // #78350F
    private static readonly SolidColorBrush AssignedBadgeFg = new(Color.FromRgb(253, 230, 138));       // #FDE68A
    private static readonly SolidColorBrush UnselectedBadgeBg = new(Color.FromRgb(30, 41, 59));        // #1E293B
    private static readonly SolidColorBrush UnselectedBadgeFg = new(Color.FromRgb(148, 163, 184));     // #94A3B8

    private bool _isAssigned;
    private string _assignedTo = string.Empty;

    public string Id { get; }
    public string RawName { get; }
    public string Flow { get; }
    public bool IsEmptyOption { get; }
    public string CategoryTag { get; }
    public string? HardwareSlot { get; }
    public string? ContainerId { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public DeviceOptionViewModel(AudioDeviceDto dto, bool isEmptyOption = false)
    {
        Id = dto.Id;
        RawName = dto.Name;
        Flow = dto.Flow;
        IsEmptyOption = isEmptyOption;
        HardwareSlot = dto.HardwareSlot;
        ContainerId = dto.ContainerId;
        CategoryTag = isEmptyOption ? string.Empty : DetectCategoryTag(dto.Name);
    }

    public static string DetectCategoryTag(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "[音频设备]";

        if (ContainsAny(name, "CABLE", "Virtual", "VB-Audio", "VoiceMeeter"))
            return "[虚拟声卡]";
        if (ContainsAny(name, "Bluetooth", "蓝牙", "Hands-Free", "Headset", "AirPods", "Buds", "TWS", "Earbuds", "FreeBuds"))
            return "[蓝牙]";
        if (ContainsAny(name, "Line", "线路"))
            return "[Line-In]";
        if (ContainsAny(name, "USB", "Dongle"))
            return "[USB]";
        return "[音频设备]";
    }

    private static bool ContainsAny(string source, params string[] keywords) =>
        keywords.Any(k => source.Contains(k, StringComparison.OrdinalIgnoreCase));

    public Visibility BadgeVisibility => IsEmptyOption ? Visibility.Collapsed : Visibility.Visible;

    public string DisplayNameWithSlot =>
        IsEmptyOption || string.IsNullOrWhiteSpace(HardwareSlot)
            ? RawName
            : $"{RawName} ({HardwareSlot})";

    public string StatusBadgeText =>
        IsEmptyOption ? string.Empty : (_isAssigned ? $"已选·{_assignedTo}" : "未选");

    public Brush StatusBadgeBg => _isAssigned ? AssignedBadgeBg : UnselectedBadgeBg;
    public Brush StatusBadgeFg => _isAssigned ? AssignedBadgeFg : UnselectedBadgeFg;
    public Brush NameBrush => IsEmptyOption ? EmptyNameBrush : DeviceNameBrush;

    public bool IsAssigned => _isAssigned;
    public string AssignedTo => _assignedTo;

    public void SetAssignment(string? ownerLabel)
    {
        if (IsEmptyOption) return;
        _isAssigned = !string.IsNullOrWhiteSpace(ownerLabel);
        _assignedTo = ownerLabel ?? string.Empty;

        OnPropertyChanged(nameof(IsAssigned));
        OnPropertyChanged(nameof(AssignedTo));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(StatusBadgeBg));
        OnPropertyChanged(nameof(StatusBadgeFg));
    }

    public override string ToString() => IsEmptyOption ? RawName : $"{StatusBadgeText} {CategoryTag} {DisplayNameWithSlot}";

    private void OnPropertyChanged([CallerMemberName] string? propName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
}
