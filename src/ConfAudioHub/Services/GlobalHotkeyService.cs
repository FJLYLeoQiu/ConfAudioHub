using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ConfAudioHub.Services;

/// <summary>
/// Registers system-wide Win32 hotkeys so users can mute or toggle private local discussion
/// even while presenting full-screen slides or focused inside meeting software.
///   Ctrl + Alt + M -> Toggle Mute All
///   Ctrl + Alt + P -> Toggle Local Private Discussion
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const int HotkeyMuteAllId = 9001;
    private const int HotkeyPrivateId = 9002;
    private const uint VkM = 0x4D;
    private const uint VkP = 0x50;

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly IntPtr _hwnd;
    private readonly HwndSource? _source;
    private readonly Action _onMuteAll;
    private readonly Action _onPrivateDiscussion;

    public bool MuteAllRegistered { get; }
    public bool PrivateDiscussionRegistered { get; }
    public bool IsRegistered => MuteAllRegistered || PrivateDiscussionRegistered;
    public string? ConflictWarning { get; }

    public GlobalHotkeyService(Window window, Action onMuteAll, Action onPrivateDiscussion)
    {
        _onMuteAll = onMuteAll;
        _onPrivateDiscussion = onPrivateDiscussion;

        var helper = new WindowInteropHelper(window);
        _hwnd = helper.EnsureHandle();
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);

        MuteAllRegistered = RegisterHotKey(_hwnd, HotkeyMuteAllId, ModControl | ModAlt, VkM);
        PrivateDiscussionRegistered = RegisterHotKey(_hwnd, HotkeyPrivateId, ModControl | ModAlt, VkP);

        var failed = new List<string>();
        if (!MuteAllRegistered) failed.Add(LocalizationService.Get("Str_Hotkey_MuteAll", "Ctrl+Alt+M（全体静音）"));
        if (!PrivateDiscussionRegistered) failed.Add(LocalizationService.Get("Str_Hotkey_Private", "Ctrl+Alt+P（私下讨论）"));
        if (failed.Count > 0)
        {
            string sep = LocalizationService.Get("Str_Hotkey_Separator", "、");
            ConflictWarning = LocalizationService.Format(
                "Str_Hotkey_ConflictFmt",
                "全局热键被其他软件占用：{0}（不影响界面按钮点击）",
                string.Join(sep, failed));
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            int id = wParam.ToInt32();
            if (id == HotkeyMuteAllId)
            {
                _onMuteAll();
                handled = true;
            }
            else if (id == HotkeyPrivateId)
            {
                _onPrivateDiscussion();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_hwnd != IntPtr.Zero)
        {
            try { UnregisterHotKey(_hwnd, HotkeyMuteAllId); } catch { }
            try { UnregisterHotKey(_hwnd, HotkeyPrivateId); } catch { }
        }
        _source?.RemoveHook(WndProc);
    }
}
