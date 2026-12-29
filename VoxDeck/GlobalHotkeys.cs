using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Input;

namespace VoxDeck;

/// <summary>Low-level Windows global keyboard hook (works inside fullscreen games & Discord).</summary>
public sealed class GlobalHotkeyHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    private readonly LowLevelKeyboardProc _proc;
    private readonly HashSet<int> _pressedVks = [];
    private IntPtr _hookId;

    public bool IsCapturing { get; set; }
    public event Action<string>? HotkeyPressed;
    public event Action<string>? HotkeyCaptured;

    public GlobalHotkeyHook()
    {
        _proc = HookCallback;
    }

    public void Install()
    {
        if (_hookId != IntPtr.Zero) return;
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule!;
        _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(curModule.ModuleName), 0);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            int vk = Marshal.ReadInt32(lParam);

            if (msg is WM_KEYUP or WM_SYSKEYUP)
            {
                _pressedVks.Remove(vk);
            }
            else if (msg is WM_KEYDOWN or WM_SYSKEYDOWN)
            {
                // Ignore held-down key auto-repeat
                if (_pressedVks.Add(vk) && !IsModifierVk(vk))
                {
                    string combo = FormatCombo(vk);
                    if (!string.IsNullOrEmpty(combo))
                    {
                        if (IsCapturing)
                        {
                            IsCapturing = false;
                            HotkeyCaptured?.Invoke(combo);
                            return (IntPtr)1; // swallow key during capture
                        }
                        HotkeyPressed?.Invoke(combo);
                    }
                }
            }
        }
        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    private static bool IsModifierVk(int vk) =>
        vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x5B or 0x5C;

    private static bool IsKeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static string FormatCombo(int vk)
    {
        Key key = KeyInterop.KeyFromVirtualKey(vk);
        if (key == Key.None) return "";

        var parts = new List<string>(4);
        if (IsKeyDown(0x11)) parts.Add("Ctrl");
        if (IsKeyDown(0x12)) parts.Add("Alt");
        if (IsKeyDown(0x10)) parts.Add("Shift");

        string keyName = key switch
        {
            >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
            Key.OemPlus => "+",
            Key.OemMinus => "-",
            Key.OemPeriod => ".",
            Key.OemComma => ",",
            _ => key.ToString()
        };
        parts.Add(keyName);
        return string.Join("+", parts);
    }

    public void Dispose()
    {
        if (_hookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
        _pressedVks.Clear();
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
