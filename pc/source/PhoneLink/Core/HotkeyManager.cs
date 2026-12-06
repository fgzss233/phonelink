using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace PhoneLink;

/// <summary>全局热键：RegisterHotKey 挂在主窗口句柄上，组合从配置读取（例 Ctrl+Alt+S）。</summary>
public sealed class HotkeyManager : IDisposable
{
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    const int WM_HOTKEY = 0x0312;
    const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8;

    readonly Dictionary<int, Action> _map = new();
    HwndSource? _source;
    IntPtr _registeredHwnd;               // 注册时用的句柄：反注册必须对同一句柄（句柄重建时错配=热键泄漏）
    int _nextId = 1;

    /// <summary>把 WndProc 挂进窗口消息链（幂等：同一窗口重复调用只挂一次）。
    /// 不挂 Hook 的话 RegisterHotKey 虽然成功，WM_HOTKEY 无人接收，热键整体失效。</summary>
    public void Hook(Window window)
    {
        var source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
        if (_source == source) return;
        _source?.RemoveHook(WndProc);
        _source = source;
        _source.AddHook(WndProc);
    }

    /// <summary>清空全部并重新注册。单项为 (组合键, 名称, 动作)。</summary>
    public void ReRegisterAll(IntPtr hwnd, (string combo, string name, Action act)[] items)
    {
        foreach (var id in _map.Keys.ToArray()) UnregisterHotKey(_registeredHwnd, id);
        _registeredHwnd = hwnd;
        _map.Clear();
        foreach (var (combo, name, act) in items)
        {
            if (string.IsNullOrWhiteSpace(combo)) continue;
            if (!TryParse(combo, out var mods, out var vk))
            {
                Log.Warn($"热键[{name}]组合无法识别: {combo}（例: Ctrl+Alt+S）");
                continue;
            }
            var id = _nextId++;
            if (RegisterHotKey(hwnd, id, mods, vk)) _map[id] = act;
            else Log.Warn($"热键[{name}]（{combo}）注册失败，可能被其他程序占用");
        }
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && _map.TryGetValue(wParam.ToInt32(), out var act))
        {
            try { act(); }
            catch (Exception ex) { Log.Error($"热键动作异常: {ex.Message}"); }
            handled = true;
        }
        return IntPtr.Zero;
    }

    static bool TryParse(string combo, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        var parts = combo.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        var key = parts[^1].ToUpperInvariant();
        foreach (var p in parts.Take(parts.Length - 1))
            switch (p.ToUpperInvariant())
            {
                case "CTRL" or "CONTROL": mods |= MOD_CONTROL; break;
                case "ALT": mods |= MOD_ALT; break;
                case "SHIFT": mods |= MOD_SHIFT; break;
                case "WIN" or "WINDOWS": mods |= MOD_WIN; break;
                default: return false;
            }
        if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0]))
            vk = key[0];                       // 'A'-'Z' / '0'-'9' 与 VK 码一致
        else if (key.Length >= 2 && key[0] == 'F' && int.TryParse(key[1..], out var f) && f is >= 1 and <= 12)
            vk = (uint)(0x70 + f - 1);         // VK_F1=0x70
        else return false;
        if (mods == 0) return false;           // 无修饰键的全局热键会劫持整个键盘，必须拒绝
        return true;
    }

    public void Dispose()
    {
        if (_source != null) _source.RemoveHook(WndProc);
        foreach (var id in _map.Keys) UnregisterHotKey(_registeredHwnd, id);
        _map.Clear();
    }
}
