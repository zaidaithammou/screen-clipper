using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ScreenClipper;

public sealed class HotkeyManager : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_NONE = 0x0000;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly Dictionary<int, Action> _actions = new();
    private int _nextId = 1;
    private readonly Control _host;

    public HotkeyManager(Control host)
    {
        _host = host;
    }

    public void Register(string keys, Action action)
    {
        var (mods, vk) = Parse(keys);
        if (vk == 0) return;

        var id = _nextId++;
        if (RegisterHotKey(_host.Handle, id, mods, vk))
        {
            _actions[id] = action;
        }
    }

    public void HandleMessage(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && _actions.TryGetValue(m.WParam.ToInt32(), out var action))
        {
            action();
        }
    }

    public void Clear()
    {
        foreach (var id in _actions.Keys)
        {
            UnregisterHotKey(_host.Handle, id);
        }
        _actions.Clear();
    }

    private static (uint mods, uint vk) Parse(string keys)
    {
        uint mods = MOD_NONE;
        uint vk = 0;

        foreach (var part in keys.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToUpperInvariant())
            {
                case "CTRL":
                case "CONTROL":
                    mods |= MOD_CONTROL;
                    break;
                case "ALT":
                    mods |= MOD_ALT;
                    break;
                case "SHIFT":
                    mods |= MOD_SHIFT;
                    break;
                case "WIN":
                case "WINDOWS":
                    mods |= MOD_WIN;
                    break;
                default:
                    if (Enum.TryParse<Keys>(part, true, out var key) && key != Keys.None)
                    {
                        vk = (uint)key;
                    }
                    break;
            }
        }

        return (mods, vk);
    }

    public void Dispose()
    {
        Clear();
    }
}
