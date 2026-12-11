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

    public bool IsRegistered { get; }

    public GlobalHotkeyService(Window window, Action onMuteAll, Action onPrivateDiscussion)
    {
        _onMuteAll = onMuteAll;
        _onPrivateDiscussion = onPrivateDiscussion;

        var helper = new WindowInteropHelper(window);
        _hwnd = helper.EnsureHandle();
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);

        bool r1 = RegisterHotKey(_hwnd, HotkeyMuteAllId, ModControl | ModAlt, VkM);
        bool r2 = RegisterHotKey(_hwnd, HotkeyPrivateId, ModControl | ModAlt, VkP);
        IsRegistered = r1 || r2;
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
