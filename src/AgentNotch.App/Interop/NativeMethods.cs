using System.Runtime.InteropServices;

namespace AgentNotch.App.Interop;

/// <summary>
/// All Win32 interop in one place.
///
/// Why these particular APIs:
///  * WS_EX_NOACTIVATE  — the overlay must never take keyboard focus; clicking
///    Allow/Deny must leave the user's terminal/editor focused.
///  * WS_EX_TOOLWINDOW  — keep the overlay out of Alt-Tab and the taskbar.
///  * WS_EX_TOPMOST     — always-on-top (WPF Topmost also sets this; we assert it).
///  * RegisterHotKey    — because the window is non-activating it never receives
///    keyboard input, so Ctrl+Y / Ctrl+N / Ctrl+1..9 must be system-wide hotkeys,
///    registered only while a prompt is pending.
///  * AttachConsole     — a ConPTY-hosted CLI has no top-level window of its own;
///    attaching to its console and asking for the console window, then walking to
///    the root owner, resolves the real hosting terminal window.
///  * AttachThreadInput — SetForegroundWindow is subject to the foreground lock;
///    attaching our input queue to the foreground thread's is the documented
///    same-integrity workaround.
/// </summary>
internal static class NativeMethods
{
    // ---- Window ex-styles ----
    public const int GWL_EXSTYLE = -20;
    public const long WS_EX_TOPMOST = 0x00000008;
    public const long WS_EX_TRANSPARENT = 0x00000020;
    public const long WS_EX_TOOLWINDOW = 0x00000080;
    public const long WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    // ---- Z-order / positioning ----
    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public static readonly IntPtr HWND_NOTOPMOST = new(-2);
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_SHOWWINDOW = 0x0040;
    public const uint SWP_NOSENDCHANGING = 0x0400;
    public const uint GW_HWNDPREV = 3;
    public const int DWMWA_CLOAKED = 14;
    public const uint MONITOR_DEFAULTTOPRIMARY = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    // ---- Global hotkeys (WM_HOTKEY arrives on the window's message loop) ----
    public const int WM_SHOWWINDOW = 0x0018;
    public const int WM_WINDOWPOSCHANGED = 0x0047;
    public const int WM_HOTKEY = 0x0312;
    public const int WM_INPUT = 0x00FF;
    public const int WM_DISPLAYCHANGE = 0x007E;
    public const int WM_DPICHANGED = 0x02E0;
    public const int WM_DWMCOMPOSITIONCHANGED = 0x031E;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_NOREPEAT = 0x4000;

    // ---- Raw input keyboard (background key-up detection without focus or hooks) ----
    public const ushort HID_USAGE_PAGE_GENERIC = 0x01;
    public const ushort HID_USAGE_GENERIC_KEYBOARD = 0x06;
    public const uint RIDEV_REMOVE = 0x00000001;
    public const uint RIDEV_INPUTSINK = 0x00000100;
    public const uint RID_INPUT = 0x10000003;
    public const uint RIM_TYPEKEYBOARD = 1;
    public const ushort RI_KEY_BREAK = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    public struct RAWINPUTDEVICE
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RAWINPUTHEADER
    {
        public uint Type;
        public uint Size;
        public IntPtr Device;
        public IntPtr WParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RAWKEYBOARD
    {
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VKey;
        public uint Message;
        public uint ExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RAWINPUTKEYBOARD
    {
        public RAWINPUTHEADER Header;
        public RAWKEYBOARD Keyboard;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, out RAWINPUTKEYBOARD pData, ref uint pcbSize, uint cbSizeHeader);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vKey);

    // ---- Console resolution for terminal jump ----
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool FreeConsole();

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetConsoleWindow();

    public const uint GA_ROOTOWNER = 3;

    [DllImport("user32.dll")]
    public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    // ---- Foreground activation ----
    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool BringWindowToTop(IntPtr hWnd);

    /// <summary>
    /// What Alt-Tab itself uses. Not subject to the same foreground lock as
    /// SetForegroundWindow, so it is the fallback when that one is refused —
    /// otherwise the first click on a row silently does nothing and the user
    /// has to click again.
    /// </summary>
    [DllImport("user32.dll", SetLastError = true)]
    public static extern void SwitchToThisWindow(IntPtr hWnd, bool fAltTab);

    public const int SW_HIDE = 0;
    public const int SW_SHOWNOACTIVATE = 4;
    public const int SW_RESTORE = 9;
    public const int SW_SHOW = 5;

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    // ---- Window enumeration (fallback: find a window by process/title) ----
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    public static extern int GetWindowTextLength(IntPtr hWnd);

    /// <summary>Apply the overlay ex-style set and assert topmost Z-order without stealing focus.</summary>
    public static void MakeOverlay(IntPtr hwnd, bool forceZOrderReset = false)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;
        long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        ex |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex));

        if (IsIconic(hwnd) || !IsWindowVisible(hwnd))
            ShowWindow(hwnd, SW_SHOWNOACTIVATE);

        const uint flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW;
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, flags);

        // Windows frequently ignores HWND_TOPMOST when WS_EX_TOPMOST is already set,
        // even if the window was buried under Win+D, WorkerW, or a fullscreen transition.
        // A non-activating NOTOPMOST -> TOPMOST reset reliably re-inserts it at the top.
        if (forceZOrderReset || IsOccludedInZOrder(hwnd))
        {
            SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOSENDCHANGING);
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, flags);
        }
    }

    /// <summary>
    /// Hides and immediately re-shows the layered HWND without activating it, forcing DWM
    /// to move the window onto the current virtual desktop and re-commit a fresh surface
    /// after display changes, sleep/wake, or GPU/DWM resets.
    /// </summary>
    public static void BounceLayeredVisibility(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;
        ShowWindow(hwnd, SW_HIDE);
        ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        MakeOverlay(hwnd, forceZOrderReset: true);
    }

    /// <summary>True when the window still carries WS_EX_TOPMOST (can be cleared by DWM/fullscreen transitions).</summary>
    public static bool HasTopmostStyle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
        return (GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64() & WS_EX_TOPMOST) != 0;
    }

    /// <summary>Non-zero when DWM has cloaked the window (e.g. stranded on another Virtual Desktop).</summary>
    public static int GetCloakedState(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return 0;
        try
        {
            return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0
                ? cloaked
                : 0;
        }
        catch { return 0; }
    }

    /// <summary>Primary monitor bounds in physical screen pixels.</summary>
    public static bool TryGetPrimaryMonitorRect(out RECT rect)
    {
        rect = default;
        try
        {
            var hMon = MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTOPRIMARY);
            if (hMon == IntPtr.Zero) return false;
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(hMon, ref info)) return false;
            rect = info.rcMonitor;
            return rect.Width > 0 && rect.Height > 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// True when any visible, non-cloaked window sits ABOVE <paramref name="hwnd"/> in Z-order
    /// and overlaps the notch's visible top pill region (e.g. after Win+D, fullscreen exit,
    /// or another topmost window stealing the band).
    /// </summary>
    public static bool IsOccludedInZOrder(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !GetWindowRect(hwnd, out var self))
            return false;
        if (self.Width <= 0 || self.Height <= 0) return false;

        // Shrink horizontally past the 28px transparent shadow gutters when wide enough so
        // adjacent windows touching only the invisible gutter don't trigger false positives.
        int inset = self.Width > 120 ? 28 : 0;
        var pill = new RECT
        {
            Left = self.Left + inset,
            Top = self.Top,
            Right = self.Right - inset,
            Bottom = Math.Min(self.Bottom, self.Top + 36),
        };

        IntPtr cur = GetWindow(hwnd, GW_HWNDPREV);
        int guard = 0;
        while (cur != IntPtr.Zero && ++guard < 256)
        {
            if (IsWindowVisible(cur) && !IsIconic(cur) && GetCloakedState(cur) == 0
                && GetWindowRect(cur, out var other)
                && other.Width >= 16 && other.Height >= 16)
            {
                bool intersects = other.Left < pill.Right && other.Right > pill.Left
                                  && other.Top < pill.Bottom && other.Bottom > pill.Top;
                if (intersects)
                {
                    long otherEx = GetWindowLongPtr(cur, GWL_EXSTYLE).ToInt64();
                    bool clickThroughHelper = (otherEx & WS_EX_TRANSPARENT) != 0 && (otherEx & WS_EX_TOOLWINDOW) != 0;
                    if (!clickThroughHelper)
                        return true;
                }
            }
            cur = GetWindow(cur, GW_HWNDPREV);
        }
        return false;
    }
}
