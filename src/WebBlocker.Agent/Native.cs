using System.Runtime.InteropServices;
using System.Text;
using Accessibility;

namespace WebBlocker.Agent;

internal static class Native
{
    [DllImport("user32.dll")] public static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hwnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, nuint extra);

    [DllImport("oleacc.dll")]
    public static extern int AccessibleObjectFromWindow(nint hwnd, int objectId, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible? acc);

    [DllImport("oleacc.dll")]
    public static extern int AccessibleChildren(IAccessible parent, int start, int count,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] object[] children, out int obtained);

    public const int OBJID_CLIENT = -4;
    public const int STATE_SYSTEM_FOCUSED = 0x4;
    public static Guid IID_IAccessible = new("618736e0-3c3d-11cf-810c-00aa00389b71");

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

    public static string WindowTitle(nint hwnd)
    {
        var sb = new StringBuilder(512);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    /// <summary>How long since the last mouse or keyboard input anywhere on the PC.</summary>
    public static TimeSpan IdleTime()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.dwTime));
    }

    /// <summary>Presses Ctrl+W: closes the current tab in every major browser.</summary>
    public static void PressCtrlW()
    {
        const byte VK_CONTROL = 0x11, VK_W = 0x57;
        const uint KEYUP = 0x2;
        keybd_event(VK_CONTROL, 0, 0, 0);
        keybd_event(VK_W, 0, 0, 0);
        keybd_event(VK_W, 0, KEYUP, 0);
        keybd_event(VK_CONTROL, 0, KEYUP, 0);
    }
}
