using System.Windows;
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
        ActiveSectionTitle.Text = LocalizationService.Format(
            "Str_ActiveSection_Fmt", "已接入虚拟声卡（{0} 路）", ActiveChannels.Count);
        UnselectedSectionTitle.Text = LocalizationService.Format(
            "Str_UnselectedSection_Fmt", "其他未选设备（{0} 路）", UnselectedChannels.Count);

        int pairedHeadsetCount = ActiveChannels.Count(c => !string.IsNullOrWhiteSpace(c.PairedRenderDeviceId));
        MasterSummaryText.Text = LocalizationService.Format(
            "Str_MasterSummary_Fmt", "已接入输入：{0} 路 · 已配对耳机：{1} 路", ActiveChannels.Count, pairedHeadsetCount);

        RoomSpkEnabledToggle.Content = RoomSpkEnabledToggle.IsChecked == true
            ? LocalizationService.Get("Str_RoomPa_On", "已开启")
            : LocalizationService.Get("Str_RoomPa_Off", "已静音");

        LanRemoteToggle.Content = LanRemoteToggle.IsChecked == true
            ? LocalizationService.Get("Str_Lan_Running", "运行中")
            : LocalizationService.Get("Str_Lan_Start", "开启遥控");

        PrivateDiscussionBtn.Content = PrivateDiscussionBtn.IsChecked == true
            ? LocalizationService.Get("Str_Btn_PrivateExit", "🔓 结束私聊（恢复上麦）")
            : LocalizationService.Get("Str_Btn_PrivateEnter", "🔒 本地私下讨论 (Ctrl+Alt+P)");

        bool running = _engine.IsRunning;
        StatusBadgeText.Text = running
            ? LocalizationService.Get("Str_Status_Running", "● 运行中 · 48kHz")
            : LocalizationService.Get("Str_Status_Stopped", "● 已停止");

        ToggleEngineBtn.Content = running
            ? LocalizationService.Get("Str_Btn_StopMix", "停止混音")
            : LocalizationService.Get("Str_Btn_StartMix", "启动混音");

        FooterStatusText.Text = running
            ? LocalizationService.Format("Str_Footer_RunningFmt", "引擎运行中（48kHz / 10ms）· 已汇总 {0} 路输入 · 支持热插拔自动重连与全局热键。", ActiveChannels.Count)
            : LocalizationService.Format("Str_Footer_StoppedFmt", "就绪：已接入 {0} 路设备，点击「启动混音」开始，或点「🎙 试麦认领」测试设备。", ActiveChannels.Count);
    }
}
