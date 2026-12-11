using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace ConfAudioHub.Services;

public enum TrayVisualState
{
    Stopped,
    Running,
    PrivateDiscussion
}

/// <summary>
/// Manages the Windows notification tray icon to prevent accidental meeting audio cutoff
/// when clicking the window close button.
/// </summary>
public sealed class SystemTrayService : IDisposable
{
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly Drawing.Icon _stoppedIcon;
    private readonly Drawing.Icon _runningIcon;
    private readonly Drawing.Icon _privateIcon;
    private bool _balloonShown;

    public SystemTrayService(
        Action onShowWindow,
        Action onToggleEngine,
        Action onToggleMuteAll,
        Action onExitApp)
    {
        _stoppedIcon = CreateDotIcon(Drawing.Color.FromArgb(148, 163, 184));
        _runningIcon = CreateDotIcon(Drawing.Color.FromArgb(34, 197, 94));
        _privateIcon = CreateDotIcon(Drawing.Color.FromArgb(245, 158, 11));

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("显示 ConfAudioHub 面板", null, (_, _) => onShowWindow());
        menu.Items.Add("启动 / 停止混音引擎", null, (_, _) => onToggleEngine());
        menu.Items.Add("全体静音 / 取消静音 (Ctrl+Alt+M)", null, (_, _) => onToggleMuteAll());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("彻底退出 ConfAudioHub", null, (_, _) => onExitApp());

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _stoppedIcon,
            Text = "ConfAudioHub - 已停止",
            Visible = true,
            ContextMenuStrip = menu
        };

        _notifyIcon.DoubleClick += (_, _) => onShowWindow();
    }

    public void UpdateState(TrayVisualState state, int activeInputs)
    {
        _notifyIcon.Icon = state switch
        {
            TrayVisualState.Running => _runningIcon,
            TrayVisualState.PrivateDiscussion => _privateIcon,
            _ => _stoppedIcon
        };

        string status = state switch
        {
            TrayVisualState.Running => $"运行中 ({activeInputs}路)",
            TrayVisualState.PrivateDiscussion => "本地私下讨论中",
            _ => "已停止"
        };

        string tip = $"ConfAudioHub - {status}";
        _notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    public void ShowMinimizeHintOnce()
    {
        if (_balloonShown) return;
        _balloonShown = true;
        _notifyIcon.ShowBalloonTip(
            2500,
            "ConfAudioHub 已最小化到托盘",
            "音频引擎仍在后台运行以防误断会议。双击托盘图标恢复面板，右键可彻底退出。",
            WinForms.ToolTipIcon.Info);
    }

    private static Drawing.Icon CreateDotIcon(Drawing.Color color)
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            using var bgBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(19, 25, 36));
            g.FillEllipse(bgBrush, 1, 1, 30, 30);
            using var dotBrush = new Drawing.SolidBrush(color);
            g.FillEllipse(dotBrush, 6, 6, 20, 20);
        }
        IntPtr hIcon = bmp.GetHicon();
        return Drawing.Icon.FromHandle(hIcon);
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _stoppedIcon.Dispose();
        _runningIcon.Dispose();
        _privateIcon.Dispose();
    }
}
