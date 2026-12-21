using System.Runtime.InteropServices;
using System.Windows.Input;

namespace Earshot.App.Services;

/// <summary>
/// System-wide shortcuts (e.g. Ctrl+Alt+M), delivered through a message-only window. It is a plain
/// Win32 window, not a WPF HwndSource: any HwndSource starts WPF's GPU renderer (~45 MB) even unseen.
/// </summary>
public sealed class HotkeyService : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;

    private readonly MessageWindow _source;
    private readonly Dictionary<string, int> _ids = new();
    private readonly HashSet<int> _registered = new();

    public HotkeyService()
    {
        _source = new MessageWindow(OnHotkey);
    }

    /// <summary>Raised with the name the shortcut was registered under.</summary>
    public event EventHandler<string>? Pressed;

    /// <summary>
    /// Registers (or replaces) the shortcut called <paramref name="name"/>, e.g. "Ctrl+Alt+M".
    /// Returns false if it is invalid or another app already owns it.
    /// </summary>
    public bool Register(string name, string gesture)
    {
        if (!_ids.TryGetValue(name, out int id)) _ids[name] = id = 0xE5 + _ids.Count;
        Unregister(id);
        if (string.IsNullOrWhiteSpace(gesture)) return true; // cleared
        if (!TryParse(gesture, out uint modifiers, out uint vk)) return false;
        if (!RegisterHotKey(_source.Handle, id, modifiers | MOD_NOREPEAT, vk)) return false;
        _registered.Add(id);
        return true;
    }

    public static bool TryParse(string gesture, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;
        var parts = gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return false; // require at least one modifier

        foreach (var part in parts[..^1])
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control": modifiers |= MOD_CONTROL; break;
                case "alt": modifiers |= MOD_ALT; break;
                case "shift": modifiers |= MOD_SHIFT; break;
                case "win" or "windows": modifiers |= MOD_WIN; break;
                default: return false;
            }
        }

        if (!Enum.TryParse(parts[^1], ignoreCase: true, out Key key))
        {
            if (parts[^1].Length == 1 && char.IsDigit(parts[^1][0])) key = Key.D0 + (parts[^1][0] - '0');
            else return false;
        }
        vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        return vk != 0 && modifiers != 0;
    }

    private void OnHotkey(int id)
    {
        foreach (var (name, value) in _ids)
            if (value == id) Pressed?.Invoke(this, name);
    }

    private sealed class MessageWindow : System.Windows.Forms.NativeWindow
    {
        private readonly Action<int> _hotkey;

        public MessageWindow(Action<int> hotkey)
        {
            _hotkey = hotkey;
            CreateHandle(new System.Windows.Forms.CreateParams { Caption = "EbbHotkey", Parent = new IntPtr(-3) }); // HWND_MESSAGE
        }

        protected override void WndProc(ref System.Windows.Forms.Message m)
        {
            if (m.Msg == WM_HOTKEY) _hotkey(m.WParam.ToInt32());
            else base.WndProc(ref m);
        }
    }

    private void Unregister(int id)
    {
        if (_registered.Remove(id)) UnregisterHotKey(_source.Handle, id);
    }

    public void Dispose()
    {
        foreach (var id in _registered.ToList()) Unregister(id);
        _source.DestroyHandle();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
