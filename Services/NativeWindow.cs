using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Dingus.Services;

public static class NativeWindow
{
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    const int GWL_EXSTYLE = -20;
    const long WS_EX_TOPMOST = 0x8;
    static readonly IntPtr HWND_NOTOPMOST = new(-2);
    const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10;

    static readonly IntPtr HWND_TOPMOST = new(-1);
    const uint SWP_NOZORDER = 0x4, SWP_FRAMECHANGED = 0x20;

    /// <summary>
    /// Moves and sizes the window to these screen pixels in one step (one resize instead of four – setting Left, Top,
    /// Width and Height separately makes the picture jump through each in turn), optionally on top of everything.
    /// </summary>
    public static bool Place(Window w, System.Drawing.Rectangle px, bool topmost)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return false;
            return SetWindowPos(hwnd, topmost ? HWND_TOPMOST : IntPtr.Zero, px.Left, px.Top, px.Width, px.Height,
                SWP_FRAMECHANGED | (topmost ? 0 : SWP_NOZORDER));
        }
        catch { return false; }
    }

    /// <summary>True when Windows has this window "always on top" (whatever WPF's own Topmost says).</summary>
    public static bool IsTopmost(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        return hwnd != IntPtr.Zero && (GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64() & WS_EX_TOPMOST) != 0;
    }

    /// <summary>
    /// Makes sure Windows no longer keeps this window above other apps. Setting WPF's Topmost to false isn't always
    /// enough: the player's controls are a separate little window over the video, and Windows can leave it (or the
    /// window itself) "always on top" after full screen. Returns true if it had to fix something.
    /// </summary>
    public static bool ClearTopmost(Window w)
    {
        if (!IsTopmost(w)) return false;
        var hwnd = new WindowInteropHelper(w).Handle;
        SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        return true;
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
    const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    const int DWMWA_BORDER_COLOR = 34;
    const int DWMWA_CAPTION_COLOR = 35;
    const int DWMWA_TEXT_COLOR = 36;

    /// <summary>
    /// Dark native title bar (Windows 10 20H1+). On Windows 11 it's tinted to match the navigation
    /// rail, a step lighter than the page so it stands out as a title bar.
    /// </summary>
    public static void ApplyDarkTitleBar(Window w)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            int on = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int));
            int caption = ThemeService.TitleBarColorRef(); // matches the navigation rail (theme's surface colour)
            DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
            int text = 0x00F8F2EE;    // #EEF2F8
            DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref text, sizeof(int));
            int border = 0x003B2B23;  // #232B3B
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
        }
        catch { }
    }

    /// <summary>
    /// Turns off Windows' minimise/maximise/restore animations for this window, so switching full screen
    /// on and off is a single clean jump instead of an animation of each intermediate step.
    /// </summary>
    public static void DisableAnimations(Window w)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            int on = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref on, sizeof(int));
        }
        catch { }
    }

    /// <summary>Windows 11 rounded corners (off in full screen, so the picture reaches the corners).</summary>
    public static void RoundCorners(Window w, bool round)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            int pref = round ? 2 : 1; // DWMWCP_ROUND / DWMWCP_DONOTROUND
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
        }
        catch { }
    }

    /// <summary>
    /// How far a maximised window with its own title bar hangs off the screen edges (Windows sizes it to include
    /// the resize frame). The content is pulled in by this much so nothing is cut off.
    /// </summary>
    public static Thickness MaximisedOverhang(Window w)
    {
        try
        {
            const int SM_CXSIZEFRAME = 32, SM_CYSIZEFRAME = 33, SM_CXPADDEDBORDER = 92;
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(w);
            double x = (GetSystemMetrics(SM_CXSIZEFRAME) + GetSystemMetrics(SM_CXPADDEDBORDER)) / dpi.DpiScaleX;
            double y = (GetSystemMetrics(SM_CYSIZEFRAME) + GetSystemMetrics(SM_CXPADDEDBORDER)) / dpi.DpiScaleY;
            return new Thickness(x, y, x, y);
        }
        catch { return new Thickness(7); }
    }

    /// <summary>Starts a native window drag (used by the borderless mini player).</summary>
    public static void BeginDrag(Window w)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            const int WM_NCLBUTTONDOWN = 0x00A1, HTCAPTION = 2;
            ReleaseCapture();
            SendMessage(hwnd, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
        }
        catch { }
    }
}
