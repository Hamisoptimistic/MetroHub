using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace MetroHub.Core.Services;

[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Preserves Win32 SDK header names")]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Preserves Win32 SDK header names")]
internal static class NativeMethods
{
    #region DWM Mica & Backdrop

    [StructLayout(LayoutKind.Sequential)]
    public struct MARGINS
    {
        public int cxLeftWidth;
        public int cxRightWidth;
        public int cyTopHeight;
        public int cyBottomHeight;

        public MARGINS(int left, int right, int top, int bottom)
        {
            cxLeftWidth = left;
            cxRightWidth = right;
            cyTopHeight = top;
            cyBottomHeight = bottom;
        }
    }

    [DllImport("dwmapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

    [DllImport("dwmapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern int DwmFlush();

    public const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
    public const int DWMWA_CLOAK = 13;
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int DWMWCP_DEFAULT = 0;
    public const int DWMWCP_DONOTROUND = 1;
    public const int DWMWCP_ROUND = 2;
    public const int DWMWCP_ROUNDSMALL = 3;
    public const int DWMWA_BORDER_COLOR = 34;
    public const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);
    public const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    public const int DWMSBT_AUTO = 0;
    public const int DWMSBT_NONE = 1;
    public const int DWMSBT_MAINWINDOW = 2; // Mica
    public const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic
    public const int DWMSBT_TABBEDWINDOW = 4; // Mica Alt

    public static void ApplyMica(IntPtr hwnd, bool dark = true, int backdrop = DWMSBT_MAINWINDOW, int cornerPreference = DWMWCP_DEFAULT)
    {
        try
        {
            int darkVal = dark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkVal, sizeof(int)) != 0)
            {
                int oldDarkAttr = 19;
                _ = DwmSetWindowAttribute(hwnd, oldDarkAttr, ref darkVal, sizeof(int));
            }

            // Apply corner preference (e.g. sharp or rounded) if explicitly specified
            if (cornerPreference != DWMWCP_DEFAULT)
            {
                int cornerVal = cornerPreference;
                _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerVal, sizeof(int));
            }

            // Suppress the 1px DWM window border completely (DWMWA_COLOR_NONE = 0xFFFFFFFE)
            int borderVal = DWMWA_COLOR_NONE;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderVal, sizeof(int));

            MARGINS margins = new MARGINS(-1, -1, -1, -1);
            _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);

            int backdropVal = backdrop;
            int res = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdropVal, sizeof(int));
            if (res != 0)
            {
                // Fallback for Windows 11 Build 22000 (21H2)
                int trueVal = 1;
                _ = DwmSetWindowAttribute(hwnd, 1029, ref trueVal, sizeof(int));
            }

            // Inform DWM that the non-client frame and backdrop metrics have changed.
            // This forces DWM to recompute composition and apply the backdrop immediately on initial launch.
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "NativeMethods.ApplyMica");
        }
    }

    private const int WCA_ACCENT_POLICY = 19;
    private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct ACCENT_POLICY
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWCOMPOSITIONATTRIBDATA
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowCompositionAttribute(IntPtr hwnd, ref WINDOWCOMPOSITIONATTRIBDATA data);

    /// <summary>
    /// Applies live Windows 11 Acrylic blur behind a non-activating tool window so blur remains active
    /// even while another window holds foreground focus.
    /// </summary>
    public static void ApplyAcrylicBlurBehind(IntPtr hwnd, uint gradientColorAbgr, int cornerPreference = DWMWCP_DONOTROUND)
    {
        if (hwnd == IntPtr.Zero) return;

        try
        {
            int darkVal = 1;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkVal, sizeof(int));

            if (cornerPreference != DWMWCP_DEFAULT)
            {
                int cornerVal = cornerPreference;
                _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerVal, sizeof(int));
            }

            int borderVal = DWMWA_COLOR_NONE;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderVal, sizeof(int));

            MARGINS margins = new MARGINS(-1, -1, -1, -1);
            _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);

            var accent = new ACCENT_POLICY
            {
                AccentState = ACCENT_ENABLE_ACRYLICBLURBEHIND,
                AccentFlags = 2,
                GradientColor = gradientColorAbgr,
                AnimationId = 0
            };

            int size = Marshal.SizeOf<ACCENT_POLICY>();
            IntPtr accentPtr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, accentPtr, false);
                var data = new WINDOWCOMPOSITIONATTRIBDATA
                {
                    Attribute = WCA_ACCENT_POLICY,
                    Data = accentPtr,
                    SizeOfData = size
                };
                _ = SetWindowCompositionAttribute(hwnd, ref data);
            }
            finally
            {
                Marshal.FreeHGlobal(accentPtr);
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "NativeMethods.ApplyAcrylicBlurBehind");
        }
    }

    #endregion

    #region Resource Tracking

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

    public const uint GR_GDIOBJECTS = 0;
    public const uint GR_USEROBJECTS = 1;

    #endregion

    #region Hotkeys

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public const int WM_HOTKEY = 0x0312;
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_WIN = 0x0008;
    public const uint MOD_NOREPEAT = 0x4000;

    #endregion

    #region Monitor & Work Area

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    public struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern IntPtr MonitorFromPoint(POINT pt, int flags);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern bool GetCursorPos(out POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
        public POINT(int x, int y) { X = x; Y = y; }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern IntPtr MonitorFromWindow(IntPtr hWnd, int flags);

    public const int MONITOR_DEFAULTTONEAREST = 2;

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsWindowVisible(IntPtr hWnd);

    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TOPMOST = 0x00000008;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_APPWINDOW = 0x00040000;
    public const int WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
    public const int WS_EX_NOACTIVATE = 0x08000000;

    public const uint GW_HWNDPREV = 3;

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;
    public const uint SWP_SHOWWINDOW = 0x0040;
    public const uint SWP_HIDEWINDOW = 0x0080;

    [StructLayout(LayoutKind.Sequential)]
    internal struct DISPATCHERQUEUEOPTIONS
    {
        public int dwSize;
        public int threadType;
        public int apartmentType;
    }

    [DllImport("CoreMessaging.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern int CreateDispatcherQueueController(
        DISPATCHERQUEUEOPTIONS options,
        out IntPtr dispatcherQueueController);

    [StructLayout(LayoutKind.Sequential)]
    public struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetPropW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetProp(IntPtr hWnd, string lpString, IntPtr hData);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "FindWindowW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "FindWindowExW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);

    private const uint ABM_GETSTATE = 0x00000004;
    private const int ABS_AUTOHIDE = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public IntPtr lParam;
    }

    [DllImport("shell32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern UIntPtr SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

    public static bool IsTaskbarAutoHide()
    {
        try
        {
            APPBARDATA abd = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>() };
            uint state = (uint)SHAppBarMessage(ABM_GETSTATE, ref abd);
            return (state & ABS_AUTOHIDE) != 0;
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "NativeMethods.IsTaskbarAutoHide");
            return false;
        }
    }

    public static Rect GetActiveMonitorWorkArea(IntPtr hWnd = default, IntPtr foregroundHwnd = default)
    {
        try
        {
            IntPtr hMonitor = IntPtr.Zero;
            if (hWnd != IntPtr.Zero)
            {
                hMonitor = MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST);
            }

            if (hMonitor == IntPtr.Zero)
            {
                GetCursorPos(out POINT cursor);
                hMonitor = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
            }

            MONITORINFO mi = new MONITORINFO();
            mi.cbSize = Marshal.SizeOf<MONITORINFO>();

            if (GetMonitorInfo(hMonitor, ref mi))
            {
                // 1. If an active foreground window (e.g. YouTube in browser, PotPlayer, VLC) was running
                // fullscreen on this monitor, expand MetroHub to full monitor to cover the gap cleanly.
                if (foregroundHwnd != IntPtr.Zero && foregroundHwnd != hWnd && IsWindowVisible(foregroundHwnd))
                {
                    IntPtr foreMonitor = MonitorFromWindow(foregroundHwnd, MONITOR_DEFAULTTONEAREST);
                    if (foreMonitor == hMonitor && GetWindowRect(foregroundHwnd, out RECT foreRect))
                    {
                        if (foreRect.Left <= mi.rcMonitor.Left + 2 &&
                            foreRect.Top <= mi.rcMonitor.Top + 2 &&
                            foreRect.Right >= mi.rcMonitor.Right - 2 &&
                            foreRect.Bottom >= mi.rcMonitor.Bottom - 2)
                        {
                            string className = GetWindowClassName(foregroundHwnd);
                            if (className != "Progman" && className != "WorkerW" && className != "Shell_TrayWnd" && className != "Shell_SecondaryTrayWnd")
                            {
                                return new Rect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Width, mi.rcMonitor.Height);
                            }
                        }
                    }
                }

                // 2. When an exclusive fullscreen game closes, Explorer may not have finished restoring the
                // taskbar AppBar yet, causing rcWork to equal rcMonitor (full screen covering taskbar).
                // If rcWork equals rcMonitor, verify if Shell_TrayWnd or secondary taskbars are visible on this monitor
                // (and ensure Windows 11 Auto-Hide Taskbar is NOT enabled, where rcWork == rcMonitor is intentional).
                if (mi.rcWork.Height == mi.rcMonitor.Height && mi.rcWork.Width == mi.rcMonitor.Width && !IsTaskbarAutoHide())
                {
                    List<IntPtr> trayHwnds = new();
                    IntPtr primaryTray = FindWindow("Shell_TrayWnd", null);
                    if (primaryTray != IntPtr.Zero) trayHwnds.Add(primaryTray);

                    IntPtr secTray = IntPtr.Zero;
                    while ((secTray = FindWindowEx(IntPtr.Zero, secTray, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
                    {
                        trayHwnds.Add(secTray);
                    }

                    foreach (var trayHwnd in trayHwnds)
                    {
                        if (!IsWindowVisible(trayHwnd)) continue;
                        if (GetWindowRect(trayHwnd, out RECT trayRect))
                        {
                            // Check if this taskbar intersects the active monitor
                            if (trayRect.Left < mi.rcMonitor.Right && trayRect.Right > mi.rcMonitor.Left &&
                                trayRect.Top < mi.rcMonitor.Bottom && trayRect.Bottom > mi.rcMonitor.Top)
                            {
                                // 1. Bottom taskbar (default)
                                if (trayRect.Top > mi.rcMonitor.Top && trayRect.Bottom >= mi.rcMonitor.Bottom)
                                {
                                    mi.rcWork.Bottom = Math.Min(mi.rcWork.Bottom, trayRect.Top);
                                }
                                // 2. Top taskbar
                                else if (trayRect.Top <= mi.rcMonitor.Top && trayRect.Bottom < mi.rcMonitor.Bottom)
                                {
                                    mi.rcWork.Top = Math.Max(mi.rcWork.Top, trayRect.Bottom);
                                }
                                // 3. Left taskbar
                                else if (trayRect.Left <= mi.rcMonitor.Left && trayRect.Right < mi.rcMonitor.Right)
                                {
                                    mi.rcWork.Left = Math.Max(mi.rcWork.Left, trayRect.Right);
                                }
                                // 4. Right taskbar
                                else if (trayRect.Left > mi.rcMonitor.Left && trayRect.Right >= mi.rcMonitor.Right)
                                {
                                    mi.rcWork.Right = Math.Min(mi.rcWork.Right, trayRect.Left);
                                }
                                break;
                            }
                        }
                    }
                }

                return new Rect(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Width, mi.rcWork.Height);
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "NativeMethods.GetActiveMonitorWorkArea");
        }

        return SystemParameters.WorkArea;
    }

    #endregion

    #region Process Launching (Delegated to ProcessLauncherService)

    public static bool LaunchTarget(string path, string? args = null, bool runAsAdmin = false)
        => ProcessLauncherService.LaunchTarget(path, args, runAsAdmin);

    public static void LaunchTargetAsync(string path, string? args = null, bool runAsAdmin = false, string? displayName = null)
        => ProcessLauncherService.LaunchTargetAsync(path, args, runAsAdmin, displayName);

    public static string? ResolveWorkingDirectory(string path)
        => ProcessLauncherService.ResolveWorkingDirectory(path);

    #endregion

    #region Security & Shell Identity

    public const int LOAD_LIBRARY_SEARCH_DEFAULT_DIRS = 0x00001000;

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetDefaultDllDirectories(int directoryFlags);

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern int SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string appID);

    #endregion

    #region Window Activation & Foreground

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern bool AllowSetForegroundWindow(int dwProcessId);

    public const int ASFW_ANY = -1;

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern IntPtr DefWindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern int GetClassName(IntPtr hWnd, [Out] char[] lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern IntPtr GetDesktopWindow();

    public static string GetWindowClassName(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return string.Empty;
        try
        {
            char[] buffer = new char[256];
            int length = GetClassName(hWnd, buffer, buffer.Length);
            return length > 0 ? new string(buffer, 0, length) : string.Empty;
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "NativeMethods.GetWindowClassName");
            return string.Empty;
        }
    }

    public static void ForceForeground(IntPtr hWnd)
    {
        try
        {
            IntPtr foreHwnd = GetForegroundWindow();
            if (foreHwnd == hWnd) return;

            BringWindowToTop(hWnd);
            SetForegroundWindow(hWnd);
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "NativeMethods.ForceForeground");
        }
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "RegisterWindowMessageW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    public static readonly IntPtr HWND_BROADCAST = new IntPtr(0xffff);
    public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    public static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
    public static readonly uint WM_SHOW_METROHUB = RegisterWindowMessage("WM_SHOW_METROHUB_WAKE");

    public delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    public const uint EVENT_OBJECT_SHOW = 0x8002;
    public const uint WINEVENT_OUTOFCONTEXT = 0x0000;

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern IntPtr GetActiveWindow();

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern IntPtr WindowFromPoint(POINT Point);

    public const uint GA_PARENT = 1;
    public const uint GA_ROOT = 2;
    public const uint GA_ROOTOWNER = 3;

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    public const int WH_MOUSE_LL = 14;
    public const int WM_LBUTTONDOWN = 0x0201;
    public const int WM_NCLBUTTONDOWN = 0x00A1;
    public const int WM_RBUTTONDOWN = 0x0204;
    public const int WM_NCRBUTTONDOWN = 0x00A4;

    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    public delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    #endregion

    #region Shell Icon Metrics

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetSystemMetrics(int nIndex);

    private const int SM_CXSMICON = 49;

    /// <summary>
    /// Physical pixel size the shell paints small icons at (notification area,
    /// list views, window chrome) for the DPI of the calling thread.
    /// </summary>
    public static int SmallIconSize
    {
        get
        {
            try
            {
                int size = GetSystemMetrics(SM_CXSMICON);
                if (size >= 8 && size <= 256)
                {
                    return size;
                }
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "NativeMethods.SmallIconSize");
            }

            return 16; // Classic 100 % DPI small icon size
        }
    }

    #endregion

    #region Display Refresh Rate

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplaySettingsW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern bool EnumDisplaySettings(string? lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    public const int ENUM_CURRENT_SETTINGS = -1;

    private static string? _cachedRefreshRateDevice;
    private static int _cachedRefreshRate;
    private static DateTime _lastRefreshRateQuery = DateTime.MinValue;

    public static int GetScreenRefreshRate(IntPtr hWnd = default)
    {
        try
        {
            if (hWnd == IntPtr.Zero)
            {
                var app = Application.Current;
                if (app != null && app.Dispatcher.CheckAccess())
                {
                    var main = app.MainWindow;
                    if (main != null)
                    {
                        hWnd = new WindowInteropHelper(main).Handle;
                    }
                }
            }

            IntPtr hMonitor = IntPtr.Zero;
            if (hWnd != IntPtr.Zero)
            {
                hMonitor = MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST);
            }

            if (hMonitor == IntPtr.Zero)
            {
                if (GetCursorPos(out POINT cursor))
                {
                    hMonitor = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
                }
            }

            string? deviceName = null;
            if (hMonitor != IntPtr.Zero)
            {
                var mi = new MONITORINFOEX();
                mi.cbSize = Marshal.SizeOf<MONITORINFOEX>();
                if (GetMonitorInfo(hMonitor, ref mi) && !string.IsNullOrWhiteSpace(mi.szDevice))
                {
                    deviceName = mi.szDevice;
                }
            }

            if (_cachedRefreshRate > 0 &&
                string.Equals(deviceName, _cachedRefreshRateDevice, StringComparison.OrdinalIgnoreCase) &&
                (DateTime.UtcNow - _lastRefreshRateQuery).TotalSeconds < 2)
            {
                return _cachedRefreshRate;
            }

            var devMode = new DEVMODE();
            devMode.dmSize = (short)Marshal.SizeOf<DEVMODE>();
            if ((!string.IsNullOrEmpty(deviceName) && EnumDisplaySettings(deviceName, ENUM_CURRENT_SETTINGS, ref devMode)) ||
                EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, ref devMode))
            {
                if (devMode.dmDisplayFrequency >= 30 && devMode.dmDisplayFrequency <= 360)
                {
                    _cachedRefreshRate = devMode.dmDisplayFrequency;
                    _cachedRefreshRateDevice = deviceName;
                    _lastRefreshRateQuery = DateTime.UtcNow;
                    return _cachedRefreshRate;
                }
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "NativeMethods.GetScreenRefreshRate");
        }

        return _cachedRefreshRate > 0 ? _cachedRefreshRate : 60;
    }

    #region Power Status

    [StructLayout(LayoutKind.Sequential)]
    public struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    #endregion

    #region Shell Change Notify

    [StructLayout(LayoutKind.Sequential)]
    public struct SHChangeNotifyEntry
    {
        public IntPtr pIdl;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fRecursive;
    }

    public const int SHCNF_ACCEPT_INTERRUPTS = 0x0001;
    public const int SHCNF_ACCEPT_NON_INTERRUPTS = 0x0002;
    public const int SHCNE_ASSOCCHANGED = 0x08000000;
    public const int WM_SHNOTIFY = 0x0401; // WM_USER + 1

    [DllImport("shell32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern uint SHChangeNotifyRegister(
        IntPtr hwnd,
        int fSources,
        int fEvents,
        uint wMsg,
        int cEntries,
        ref SHChangeNotifyEntry pshe);

    [DllImport("shell32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SHChangeNotifyDeregister(uint ulID);

    #endregion

    #region Process & Wait Tracking

    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const uint SYNCHRONIZE = 0x00100000;
    public const uint WT_EXECUTEONLYONCE = 0x00000008;
    public const uint INFINITE = 0xFFFFFFFF;
    public static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    public delegate void WaitOrTimerCallback(IntPtr lpParameter, [MarshalAs(UnmanagedType.U1)] bool timerOrWaitFired);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern IntPtr OpenProcess(uint processAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool QueryFullProcessImageName(IntPtr hProcess, int flags, [Out] char[] lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern int GetPackageFamilyName(IntPtr hProcess, ref uint packageFamilyNameLength, [Out] char[] packageFamilyName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool RegisterWaitForSingleObject(
        out IntPtr phNewWaitObject,
        IntPtr hObject,
        WaitOrTimerCallback Callback,
        IntPtr Context,
        uint dwMilliseconds,
        uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UnregisterWait(IntPtr WaitHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UnregisterWaitEx(IntPtr WaitHandle, IntPtr CompletionEvent);

    public static string? TryGetProcessPath(IntPtr hProcess)
    {
        if (hProcess == IntPtr.Zero) return null;
        try
        {
            char[] buffer = new char[1024];
            int size = buffer.Length;
            if (QueryFullProcessImageName(hProcess, 0, buffer, ref size) && size > 0)
            {
                return new string(buffer, 0, size);
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "NativeMethods.TryGetProcessPath");
        }
        return null;
    }

    public static string? TryGetPackageFamilyName(IntPtr hProcess)
    {
        if (hProcess == IntPtr.Zero) return null;
        try
        {
            char[] buffer = new char[128];
            uint length = (uint)buffer.Length;
            int rc = GetPackageFamilyName(hProcess, ref length, buffer);
            if (rc == 0 && length > 1)
            {
                // length includes null terminator
                return new string(buffer, 0, (int)length).TrimEnd('\0');
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "NativeMethods.TryGetPackageFamilyName");
            return null;
        }
        return null;
    }

    #endregion

    #endregion
}

