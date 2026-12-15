using System.Windows;
using ConfAudioHub.Engine;
using ConfAudioHub.Services;

namespace ConfAudioHub;

public partial class MainWindow : Window
{
    private bool _localizationWired;

    private void LanguageToggleBtn_Loaded(object sender, RoutedEventArgs e)
    {
        if (_localizationWired) return;
        _localizationWired = true;

        LocalizationService.LanguageChanged += OnLanguageChanged;
        Closed += (_, _) => LocalizationService.LanguageChanged -= OnLanguageChanged;
        OnLanguageChanged();
    }

    private void ToggleLanguage_Click(object sender, RoutedEventArgs e)
    {
        LocalizationService.ToggleLanguage();
    }

    private void OnLanguageChanged()
    {
        foreach (var ch in _allChannels)
        {
            ch.RefreshLocalizedLabels();
        }
        foreach (var opt in RenderDeviceOptions)
        {
            opt.RefreshLocalizedLabels();
        }
        foreach (var opt in CaptureDeviceOptions)
        {
            opt.RefreshLocalizedLabels();
        }

        ActiveSectionTitle.Text = LocalizationService.Format(
            "Str_ActiveSection_Fmt", "已接入虚拟声卡（{0} 路）", ActiveChannels.Count);
        UnselectedSectionTitle.Text = LocalizationService.Format(
            "Str_UnselectedSection_Fmt", "其他未选设备（{0} 路）", UnselectedChannels.Count);

        UpdateDeviceAssignmentStates();
        RunStartupHealthCheck(showDialog: false);

        RoomSpkEnabledToggle.Content = RoomSpkEnabledToggle.IsChecked == true
            ? LocalizationService.Get("Str_RoomPa_On", "已开启")
            : LocalizationService.Get("Str_RoomPa_Off", "已静音");

        LanRemoteToggle.Content = LanRemoteToggle.IsChecked == true
            ? LocalizationService.Get("Str_Lan_Running", "运行中")
            : LocalizationService.Get("Str_Lan_Start", "开启遥控");
        if (LanRemoteToggle.IsChecked != true)
        {
            LanRemoteUrlText.Text = LocalizationService.Get("Str_Lan_Hint", "未开启 · 开启后手机浏览器可远程静音/私聊");
        }

        PrivateDiscussionBtn.Content = PrivateDiscussionBtn.IsChecked == true
            ? LocalizationService.Get("Str_Btn_PrivateExit", "🔓 结束私聊（恢复上麦）")
            : LocalizationService.Get("Str_Btn_PrivateEnter", "🔒 本地私下讨论 (Ctrl+Alt+P)");

        if (AutoCalibrateBtn.IsEnabled)
        {
            AutoCalibrateBtn.Content = LocalizationService.Get("Str_Btn_AutoCalibrate", "🎯 一键声学自动校准（测底噪/延时）");
        }

        if (!_engine.IsRecording && _engine.RecorderState != RecorderState.Stopping)
        {
            RecordBtn.Content = LocalizationService.Get("Str_Btn_StartRec", "⏺ 开始分轨录制");
        }

        string presetText = NewPresetNameBox.Text.Trim();
        if (string.IsNullOrEmpty(presetText) ||
            presetText == "4台Jabra会议室" ||
            presetText == "4-Jabra Conference Room")
        {
            NewPresetNameBox.Text = LocalizationService.Get("Str_Preset_DefaultName", "4台Jabra会议室");
        }

        _trayService?.RefreshLocalizedLabels();
        _perfTickCounter = 20;
        UpdateRunningVisuals(_engine.IsRunning);
    }
}
