using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace FreePartition.Wpf;

/// <summary>
/// Drop-in replacement for <see cref="System.Windows.MessageBox"/> (it is found first because it lives in this namespace)
/// that opens the box centered on its owner window. The native box is not always centered on the owner in a DPI-scaled
/// or recreated window, so the position is set while the box is being activated.
/// </summary>
internal static class MessageBox
{
    private const int WhCbt = 5;
    private const int HcbtActivate = 5;
    private const uint SwpNoSize = 0x1, SwpNoZOrder = 0x4, SwpNoActivate = 0x10;
    private const uint MonitorDefaultToNearest = 2;

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }

    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int idHook, HookProc proc, IntPtr module, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    public static MessageBoxResult Show(Window? owner, string text, string caption,
        MessageBoxButton button = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.None,
        MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        IntPtr ownerHandle = owner is null ? IntPtr.Zero : new WindowInteropHelper(owner).Handle;
        IntPtr hook = IntPtr.Zero;
        HookProc? proc = null;
        proc = (code, wParam, lParam) =>
        {
            if (code == HcbtActivate)
            {
                Center(wParam, ownerHandle);
                UnhookWindowsHookEx(hook);   // only the first activation is the box itself
            }
            return CallNextHookEx(hook, code, wParam, lParam);
        };
        hook = SetWindowsHookEx(WhCbt, proc, IntPtr.Zero, GetCurrentThreadId());
        try
        {
            return owner is null
                ? System.Windows.MessageBox.Show(text, caption, button, icon, defaultResult)
                : System.Windows.MessageBox.Show(owner, text, caption, button, icon, defaultResult);
        }
        finally
        {
            if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
            GC.KeepAlive(proc);
        }
    }

    public static MessageBoxResult Show(string text, string caption,
        MessageBoxButton button = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.None,
        MessageBoxResult defaultResult = MessageBoxResult.None) =>
        Show(null, text, caption, button, icon, defaultResult);

    private static void Center(IntPtr box, IntPtr owner)
    {
        if (owner == IntPtr.Zero || !GetWindowRect(box, out var b) || !GetWindowRect(owner, out var o)) return;

        int width = b.Right - b.Left, height = b.Bottom - b.Top;
        int x = o.Left + ((o.Right - o.Left) - width) / 2;
        int y = o.Top + ((o.Bottom - o.Top) - height) / 2;

        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (GetMonitorInfo(MonitorFromWindow(owner, MonitorDefaultToNearest), ref info))
        {
            x = Math.Clamp(x, info.Work.Left, Math.Max(info.Work.Left, info.Work.Right - width));
            y = Math.Clamp(y, info.Work.Top, Math.Max(info.Work.Top, info.Work.Bottom - height));
        }
        SetWindowPos(box, IntPtr.Zero, x, y, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }
}
