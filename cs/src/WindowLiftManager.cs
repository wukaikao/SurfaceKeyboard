using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace GlideKey
{
    // Resolves true dock bounds (accounting for Windows 11 collapsed tablet taskbar and auto-hide)
    // and reserves a bottom AppBar + lifts floating foreground windows in full-width mode.
    sealed class WindowLiftManager : IDisposable
    {
        const uint ABM_NEW = 0x00000000;
        const uint ABM_REMOVE = 0x00000001;
        const uint ABM_QUERYPOS = 0x00000002;
        const uint ABM_SETPOS = 0x00000003;
        const uint ABM_GETSTATE = 0x00000004;
        const uint ABM_GETTASKBARPOS = 0x00000005;
        const uint ABS_AUTOHIDE = 0x00000001;
        const uint ABE_BOTTOM = 3;
        const uint WM_APPBAR_CALLBACK = 0x0400 + 42;
        const uint MONITOR_DEFAULTTONEAREST = 2;

        const int GWL_STYLE = -16;
        const int WS_THICKFRAME = 0x00040000;
        const uint SWP_NOZORDER = 0x0004;
        const uint SWP_NOACTIVATE = 0x0010;
        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        const uint GA_ROOT = 2;

        static readonly HashSet<string> SystemSearchProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "SearchHost",
            "SearchApp",
            "SearchUI",
            "StartMenuExperienceHost",
            "ShellExperienceHost"
        };

        static readonly HashSet<string> TaskbarOverlayClasses = new(StringComparer.OrdinalIgnoreCase)
        {
            "Shell_TrayWnd",
            "Shell_SecondaryTrayWnd",
            "NotifyIconOverflowWindow",
            "TopLevelWindowForOverflowXamlIsland"
        };

        static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
        {
            "Progman",
            "WorkerW",
            "Shell_TrayWnd",
            "Shell_SecondaryTrayWnd",
            "NotifyIconOverflowWindow",
            "TopLevelWindowForOverflowXamlIsland"
        };

        readonly AppBarHost host;
        bool appBarActive;
        Rectangle dockedScreenBounds;
        int dockedHeight;
        int dockedKeyboardTop;

        IntPtr liftedHwnd;
        LiftPlacement placement;
        readonly HashSet<IntPtr> userAdjusted = new();
        bool disposed;

        public WindowLiftManager()
        {
            host = new AppBarHost();
        }

        public static bool IsWindowsTabletTaskbarCollapsingEnabled()
        {
            try
            {
                using var adv = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
                if (adv?.GetValue("TaskbarAutoHideInTabletMode") is int autoHide && autoHide == 1)
                    return true;

                using var exp = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer");
                if (exp?.GetValue("TabletPostureTaskbar") is int posture)
                    return posture != 0;
            }
            catch { }
            // Windows 11 defaults to collapsing the taskbar in tablet posture when the value is absent.
            return true;
        }

        internal static bool IsSystemSearchOrTaskbarTarget(string processName, string className)
        {
            if (!string.IsNullOrEmpty(className) && TaskbarOverlayClasses.Contains(className))
                return true;
            if (!string.IsNullOrEmpty(processName))
            {
                string normalized = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? processName[..^4]
                    : processName;
                if (SystemSearchProcesses.Contains(normalized))
                    return true;
            }
            return false;
        }

        public static bool IsSystemSearchOrTaskbarWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            if (CheckWindowIsSystemSearchOrTaskbar(hwnd)) return true;
            IntPtr root = GetAncestor(hwnd, GA_ROOT);
            return root != IntPtr.Zero && root != hwnd && CheckWindowIsSystemSearchOrTaskbar(root);
        }

        static bool CheckWindowIsSystemSearchOrTaskbar(IntPtr hwnd)
        {
            var sb = new StringBuilder(64);
            int len = GetClassName(hwnd, sb, sb.Capacity);
            string className = len > 0 ? sb.ToString() : "";
            string procName = "";

            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != 0)
            {
                IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hProc != IntPtr.Zero)
                {
                    try
                    {
                        var pathBuf = new StringBuilder(512);
                        int cap = pathBuf.Capacity;
                        if (QueryFullProcessImageName(hProc, 0, pathBuf, ref cap) && cap > 0)
                            procName = Path.GetFileNameWithoutExtension(pathBuf.ToString());
                    }
                    finally
                    {
                        CloseHandle(hProc);
                    }
                }
            }

            return IsSystemSearchOrTaskbarTarget(procName, className);
        }

        public static Rectangle ResolveDockArea(
            Rectangle monitorBounds,
            Rectangle unobstructedWorkArea,
            Rectangle taskbarRect,
            bool taskbarVisible,
            bool taskbarAutoHide,
            bool isTabletMode,
            bool tabletTaskbarCollapses,
            float dpiScale,
            string dockBottomMode,
            bool forceAboveTaskbar = false)
        {
            int bottom = unobstructedWorkArea.Bottom;
            bool bottomTaskbarOnMonitor = !taskbarRect.IsEmpty
                && taskbarRect.Bottom >= monitorBounds.Bottom - 4
                && taskbarRect.Left < monitorBounds.Right
                && taskbarRect.Right > monitorBounds.Left
                && taskbarRect.Height < monitorBounds.Height / 3;

            if (forceAboveTaskbar)
            {
                int minTaskbarPx = (int)Math.Ceiling(52 * Math.Max(1f, dpiScale));
                int safeBottom = monitorBounds.Bottom - minTaskbarPx;
                if (bottomTaskbarOnMonitor && taskbarRect.Top < monitorBounds.Bottom)
                    safeBottom = Math.Min(safeBottom, taskbarRect.Top);
                if (unobstructedWorkArea.Bottom < monitorBounds.Bottom)
                    safeBottom = Math.Min(safeBottom, unobstructedWorkArea.Bottom);
                bottom = Math.Max(unobstructedWorkArea.Top + 200, safeBottom);
            }
            else if (string.Equals(dockBottomMode, "screen", StringComparison.OrdinalIgnoreCase))
            {
                bottom = monitorBounds.Bottom;
            }
            else if (string.Equals(dockBottomMode, "workarea", StringComparison.OrdinalIgnoreCase))
            {
                bottom = unobstructedWorkArea.Bottom;
            }
            else
            {
                bool collapsedHeight = bottomTaskbarOnMonitor && taskbarRect.Height <= (int)(32 * Math.Max(1f, dpiScale));
                bool hiddenOrOffscreen = !taskbarVisible || !bottomTaskbarOnMonitor || taskbarRect.Top >= monitorBounds.Bottom - 2;

                if (taskbarAutoHide || hiddenOrOffscreen || (isTabletMode && (tabletTaskbarCollapses || collapsedHeight)))
                    bottom = monitorBounds.Bottom;
                else if (bottomTaskbarOnMonitor)
                    bottom = Math.Min(monitorBounds.Bottom, taskbarRect.Top);
            }

            return Rectangle.FromLTRB(monitorBounds.Left, unobstructedWorkArea.Top, monitorBounds.Right, bottom);
        }

        public Rectangle GetDockArea(
            IntPtr targetHwnd,
            bool isTabletMode,
            float dpiScale,
            string dockBottomMode,
            out Rectangle monitorBounds)
        {
            Rectangle work;
            IntPtr hMon = MonitorFromWindow(targetHwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (hMon != IntPtr.Zero && GetMonitorInfo(hMon, ref mi))
            {
                monitorBounds = FromRECT(mi.rcMonitor);
                work = FromRECT(mi.rcWork);
            }
            else
            {
                var scr = targetHwnd != IntPtr.Zero ? Screen.FromHandle(targetHwnd) : Screen.PrimaryScreen;
                monitorBounds = scr.Bounds;
                work = scr.WorkingArea;
            }

            if (appBarActive && monitorBounds == dockedScreenBounds && dockedHeight > 0)
            {
                int restoredBottom = Math.Min(monitorBounds.Bottom, work.Bottom + dockedHeight);
                if (restoredBottom > work.Bottom)
                    work = Rectangle.FromLTRB(work.Left, work.Top, work.Right, restoredBottom);
            }

            var stateAbd = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>() };
            bool taskbarAutoHide = ((uint)SHAppBarMessage(ABM_GETSTATE, ref stateAbd) & ABS_AUTOHIDE) != 0;

            Rectangle taskbarRect = Rectangle.Empty;
            bool taskbarVisible = false;
            IntPtr trayWnd = FindWindow("Shell_TrayWnd", null);
            if (trayWnd != IntPtr.Zero && GetWindowRect(trayWnd, out var tr))
            {
                var candidateRect = FromRECT(tr);
                if (candidateRect.IntersectsWith(monitorBounds))
                {
                    taskbarRect = candidateRect;
                    taskbarVisible = IsWindowVisible(trayWnd);
                }
            }
            if (taskbarRect.IsEmpty)
            {
                IntPtr sec = IntPtr.Zero;
                while ((sec = FindWindowEx(IntPtr.Zero, sec, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
                {
                    if (GetWindowRect(sec, out var sr))
                    {
                        var candidateRect = FromRECT(sr);
                        if (candidateRect.IntersectsWith(monitorBounds))
                        {
                            taskbarRect = candidateRect;
                            taskbarVisible = IsWindowVisible(sec);
                            break;
                        }
                    }
                }
            }
            if (taskbarRect.IsEmpty)
            {
                var tbAbd = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = trayWnd };
                if (SHAppBarMessage(ABM_GETTASKBARPOS, ref tbAbd) != UIntPtr.Zero)
                    taskbarRect = FromRECT(tbAbd.rc);
            }

            bool forceAboveTaskbar = IsSystemSearchOrTaskbarWindow(targetHwnd);
            return ResolveDockArea(
                monitorBounds,
                work,
                taskbarRect,
                taskbarVisible,
                taskbarAutoHide,
                isTabletMode,
                IsWindowsTabletTaskbarCollapsingEnabled(),
                dpiScale,
                dockBottomMode,
                forceAboveTaskbar);
        }

        public void ApplyFullWidthLift(Rectangle monitorBounds, Rectangle dockArea, int keyboardTop, IntPtr foregroundTarget)
        {
            if (disposed || monitorBounds.IsEmpty || dockArea.IsEmpty) return;

            int clampedTop = Math.Clamp(keyboardTop, dockArea.Top + 160, dockArea.Bottom);
            if (!appBarActive || dockedScreenBounds != monitorBounds || dockedKeyboardTop != clampedTop)
            {
                UpdateAppBar(monitorBounds, clampedTop);
            }

            LiftFloatingWindow(foregroundTarget, dockArea, clampedTop);
        }

        public void RestoreAll()
        {
            RestoreFloatingWindow();
            userAdjusted.Clear();
            RemoveAppBar();
        }

        internal readonly record struct LiftPlacement(Rectangle Original, Rectangle LastPlaced)
        {
            public bool CanRestore(Rectangle current) => current == LastPlaced;

            public static LiftPlacement? Record(LiftPlacement? previous, Rectangle before,
                bool succeeded, Rectangle? actual)
            {
                if (!succeeded) return previous;
                if (actual is not { Width: > 0, Height: > 0 } bounds) return null;
                return bounds == before ? previous : new(previous?.Original ?? before, bounds);
            }
        }

        public static Rectangle ComputeLiftedRect(Rectangle windowRect, Rectangle baseWorkArea, int keyboardTop, bool resizable)
        {
            if (windowRect.Bottom <= keyboardTop)
                return windowRect;

            if (resizable && keyboardTop - windowRect.Top >= 220)
            {
                return new Rectangle(windowRect.Left, windowRect.Top, windowRect.Width, keyboardTop - windowRect.Top);
            }

            int newTop = Math.Max(baseWorkArea.Top, keyboardTop - windowRect.Height);
            int newHeight = windowRect.Height;
            if (resizable && newTop + newHeight > keyboardTop)
                newHeight = Math.Max(180, keyboardTop - newTop);
            return new Rectangle(windowRect.Left, newTop, windowRect.Width, newHeight);
        }

        void UpdateAppBar(Rectangle monitorBounds, int keyboardTop)
        {
            if (appBarActive && dockedScreenBounds != monitorBounds)
                RemoveAppBar();

            var abd = new APPBARDATA
            {
                cbSize = Marshal.SizeOf<APPBARDATA>(),
                hWnd = host.Handle,
                uCallbackMessage = WM_APPBAR_CALLBACK,
                uEdge = ABE_BOTTOM,
                rc = new RECT
                {
                    left = monitorBounds.Left,
                    top = keyboardTop,
                    right = monitorBounds.Right,
                    bottom = monitorBounds.Bottom
                }
            };

            if (!appBarActive)
            {
                SHAppBarMessage(ABM_NEW, ref abd);
                appBarActive = true;
            }

            SHAppBarMessage(ABM_QUERYPOS, ref abd);
            if (abd.rc.bottom <= keyboardTop)
            {
                RemoveAppBar();
                return;
            }
            abd.rc.top = Math.Min(keyboardTop, abd.rc.bottom);
            SHAppBarMessage(ABM_SETPOS, ref abd);

            dockedScreenBounds = monitorBounds;
            dockedKeyboardTop = keyboardTop;
            dockedHeight = Math.Max(0, abd.rc.bottom - abd.rc.top);
        }

        void RemoveAppBar()
        {
            if (!appBarActive) return;
            var abd = new APPBARDATA
            {
                cbSize = Marshal.SizeOf<APPBARDATA>(),
                hWnd = host.Handle
            };
            SHAppBarMessage(ABM_REMOVE, ref abd);
            appBarActive = false;
            dockedScreenBounds = Rectangle.Empty;
            dockedHeight = 0;
            dockedKeyboardTop = 0;
        }

        void LiftFloatingWindow(IntPtr hwnd, Rectangle baseWorkArea, int keyboardTop)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            {
                RestoreFloatingWindow();
                return;
            }

            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == Environment.ProcessId) return;

            if (IsZoomed(hwnd) || IsIconic(hwnd) || IsShellWindow(hwnd))
            {
                if (liftedHwnd == hwnd)
                {
                    liftedHwnd = IntPtr.Zero;
                    userAdjusted.Add(hwnd);
                }
                return;
            }

            if (liftedHwnd != IntPtr.Zero && liftedHwnd != hwnd)
                RestoreFloatingWindow();

            if (userAdjusted.Contains(hwnd)) return;
            if (!GetWindowRect(hwnd, out var raw)) return;
            var current = FromRECT(raw);
            if (current.Width <= 0 || current.Height <= 0) return;

            if (liftedHwnd == hwnd && !placement.CanRestore(current))
            {
                liftedHwnd = IntPtr.Zero;
                userAdjusted.Add(hwnd);
                return;
            }

            bool resizable = (GetWindowLong(hwnd, GWL_STYLE) & WS_THICKFRAME) != 0;
            Rectangle target = ComputeLiftedRect(current, baseWorkArea, keyboardTop, resizable);
            if (target != current)
            {
                bool moved = SetWindowPos(hwnd, IntPtr.Zero, target.Left, target.Top, target.Width, target.Height,
                    SWP_NOZORDER | SWP_NOACTIVATE);
                Rectangle? actual = moved && GetWindowRect(hwnd, out var placed) ? FromRECT(placed) : null;
                var next = LiftPlacement.Record(liftedHwnd == hwnd ? placement : null, current, moved, actual);
                if (next is { } tracked)
                {
                    liftedHwnd = hwnd;
                    placement = tracked;
                }
                else
                {
                    liftedHwnd = IntPtr.Zero;
                    if (moved && actual == null) userAdjusted.Add(hwnd);
                }
            }
        }

        void RestoreFloatingWindow()
        {
            if (liftedHwnd == IntPtr.Zero) return;
            IntPtr hwnd = liftedHwnd;
            Rectangle orig = placement.Original;
            liftedHwnd = IntPtr.Zero;

            if (IsWindow(hwnd) && !IsZoomed(hwnd) && !IsIconic(hwnd))
            {
                if (!GetWindowRect(hwnd, out var raw) || !placement.CanRestore(FromRECT(raw)))
                {
                    userAdjusted.Add(hwnd);
                    return;
                }
                SetWindowPos(hwnd, IntPtr.Zero, orig.Left, orig.Top, orig.Width, orig.Height,
                    SWP_NOZORDER | SWP_NOACTIVATE);
            }
        }

        static bool IsShellWindow(IntPtr hwnd)
        {
            var sb = new StringBuilder(64);
            int len = GetClassName(hwnd, sb, sb.Capacity);
            if (len > 0 && ShellClasses.Contains(sb.ToString()))
                return true;
            return IsSystemSearchOrTaskbarWindow(hwnd);
        }

        static Rectangle FromRECT(RECT r) => Rectangle.FromLTRB(r.left, r.top, r.right, r.bottom);

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            RestoreAll();
            host.DestroyHandle();
        }

        sealed class AppBarHost : NativeWindow
        {
            public AppBarHost() => CreateHandle(new CreateParams());
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int left, top, right, bottom; }

        [StructLayout(LayoutKind.Sequential)]
        struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct APPBARDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uCallbackMessage;
            public uint uEdge;
            public RECT rc;
            public IntPtr lParam;
        }

        [DllImport("shell32.dll")] static extern UIntPtr SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
        [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string lpClassName, string lpWindowName);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string lpszWindow);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr hObject);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    }
}
