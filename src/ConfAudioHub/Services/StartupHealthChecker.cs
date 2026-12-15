using ConfAudioHub.Models;

namespace ConfAudioHub.Services;

public sealed record HealthCheckResult(
    bool HasPrimaryVbCable,
    bool HasSecondaryVbCable,
    bool HasDefaultConflict,
    string SummaryBadgeText,
    string DetailReport
);

/// <summary>
/// 10-second pre-flight environment checker: verifies VB-Cable virtual drivers,
/// detects Windows default communication device hijacking by newly plugged speakerphones,
/// and prepares actionable guidance before a meeting starts.
/// </summary>
public static class StartupHealthChecker
{
    public static HealthCheckResult RunCheck(IReadOnlyList<AudioDeviceDto> devices)
    {
        var captures = devices.Where(d => d.Flow == "Capture").ToList();
        var renders = devices.Where(d => d.Flow == "Render").ToList();

        bool hasCableIn = renders.Any(r => r.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase));
        bool hasCableOut = captures.Any(c => c.Name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase));
        bool hasPrimary = hasCableIn && hasCableOut;

        bool hasCableBIn = renders.Any(r =>
            r.Name.Contains("CABLE-B Input", StringComparison.OrdinalIgnoreCase) ||
            r.Name.Contains("CABLE-A Input", StringComparison.OrdinalIgnoreCase));
        bool hasCableBOut = captures.Any(c =>
            c.Name.Contains("CABLE-B Output", StringComparison.OrdinalIgnoreCase) ||
            c.Name.Contains("CABLE-A Output", StringComparison.OrdinalIgnoreCase));
        bool hasSecondary = hasCableBIn && hasCableBOut;

        var defaultCapture = captures.FirstOrDefault(c => c.IsDefault);
        var defaultRender = renders.FirstOrDefault(r => r.IsDefault);

        bool defaultConflict =
            (defaultCapture is not null && defaultCapture.Name.Contains("CABLE", StringComparison.OrdinalIgnoreCase)) ||
            (defaultRender is not null && defaultRender.Name.Contains("CABLE", StringComparison.OrdinalIgnoreCase));

        var lines = new List<string>();
        lines.Add(hasPrimary
            ? LocalizationService.Get("Str_HealthCheck_PrimaryOk", "✅ 主虚拟声卡 (VB-Cable) 已就绪：可用于汇总多路 Jabra / 蓝牙麦给腾讯会议。")
            : LocalizationService.Get("Str_HealthCheck_PrimaryMissing", "❌ 未检测到主虚拟声卡 (VB-Cable)：请安装 VB-Cable（可通过 winget install VB-Audio.VBCABLE 或官网安装）。"));

        lines.Add(hasSecondary
            ? LocalizationService.Get("Str_HealthCheck_SecondaryOk", "✅ 第二路虚拟通道 (VB-Cable A/B) 已就绪：可将腾讯会议线上发言转发给入耳耳机与大厅调音台。")
            : LocalizationService.Get("Str_HealthCheck_SecondaryMissing", "⚠️ 未检测到第二路虚拟通道 (CABLE-B)：若需把腾讯会议声音转发给蓝牙耳机或调音台，建议安装 VB-Cable A+B。"));

        if (defaultConflict)
        {
            lines.Add(LocalizationService.Get("Str_HealthCheck_DefaultConflict", "⚠️ Windows 系统默认通信设备当前指向了虚拟声卡 (CABLE)，可能导致系统提示音或本地播放器无声，建议在系统声音设置中将默认播放设备改回电脑内置喇叭/耳机。"));
        }
        else
        {
            string notDetected = LocalizationService.Get("Str_HealthCheck_NotDetected", "未检测到");
            lines.Add(LocalizationService.Format(
                "Str_HealthCheck_DefaultOkFmt",
                "✅ 系统默认设备正常：播放「{0}」 / 录音「{1}」。",
                defaultRender?.Name ?? notDetected,
                defaultCapture?.Name ?? notDetected));
        }

        string badge = !hasPrimary
            ? LocalizationService.Get("Str_HealthCheck_MissingCable", "⚠ 缺少虚拟声卡")
            : (!hasSecondary
                ? LocalizationService.Get("Str_HealthCheck_OneWay", "⚠ 仅单向可用")
                : (defaultConflict
                    ? LocalizationService.Get("Str_HealthCheck_Conflict", "⚠ 默认设备冲突")
                    : LocalizationService.Get("Str_HealthCheck_Ok", "✓ 环境自检正常")));

        return new HealthCheckResult(
            hasPrimary,
            hasSecondary,
            defaultConflict,
            badge,
            string.Join(Environment.NewLine + Environment.NewLine, lines)
        );
    }
}
