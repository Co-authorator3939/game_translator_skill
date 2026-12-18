using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

namespace GameTranslator
{
    public class DisplayInfo
    {
        public int Index;
        public string Device;
        public bool IsPrimary;
        public Rectangle Bounds;
        public Rectangle WorkArea;
        public bool IsPortrait { get { return Bounds.Height > Bounds.Width; } }
    }

    public class WindowTarget
    {
        public IntPtr Hwnd;
        public string Title;
        public string ProcessName;
        public Rectangle ClientRect;
        public bool IsMinimized;
        public bool IsVisible;
    }

    public static class Native
    {
        public const int WM_HOTKEY = 0x0312;
        public const uint MOD_ALT = 0x0001;
        public const uint MOD_CONTROL = 0x0002;
        public const uint MOD_SHIFT = 0x0004;
        public const uint MOD_WIN = 0x0008;
        public const uint MOD_NOREPEAT = 0x4000;

        public const uint WDA_NONE = 0x00000000;
        public const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

        public const int GWL_EXSTYLE = -20;
        public const int WS_EX_TRANSPARENT = 0x00000020;
        public const int WS_EX_TOOLWINDOW = 0x00000080;
        public const int WS_EX_NOACTIVATE = 0x08000000;

        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_SHOWWINDOW = 0x0040;
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);

        private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szDevice;
        }

        private delegate bool MonitorEnumProc(IntPtr hMon, IntPtr hdc, ref RECT rc, IntPtr data);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
        [DllImport("user32.dll")]
        private static extern int GetWindowTextLength(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);
        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll")]
        public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")]
        public static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")]
        public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT lpPoint);

        public static void MakeClickThroughNoActivate(IntPtr hwnd)
        {
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        }

        public static void SetClickThrough(IntPtr hwnd, bool clickThrough)
        {
            if (hwnd == IntPtr.Zero) return;
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            int desired = clickThrough
                ? (ex | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW)
                : ((ex & ~WS_EX_TRANSPARENT) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
            if (desired != ex)
                SetWindowLong(hwnd, GWL_EXSTYLE, desired);
        }

        public static void InitDpi()
        {
            try
            {
                if (!SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
                    SetProcessDPIAware();
            }
            catch
            {
                try { SetProcessDPIAware(); } catch { }
            }
        }

        public static List<DisplayInfo> GetDisplays()
        {
            var list = new List<DisplayInfo>();
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr hMon, IntPtr hdc, ref RECT rc, IntPtr data)
            {
                var mi = new MONITORINFOEX();
                mi.cbSize = Marshal.SizeOf(typeof(MONITORINFOEX));
                if (GetMonitorInfo(hMon, ref mi))
                {
                    list.Add(new DisplayInfo
                    {
                        Index = list.Count,
                        Device = mi.szDevice,
                        IsPrimary = (mi.dwFlags & 1) != 0,
                        Bounds = Rectangle.FromLTRB(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom),
                        WorkArea = Rectangle.FromLTRB(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom)
                    });
                }
                return true;
            }, IntPtr.Zero);
            return list;
        }

        public static DisplayInfo GetPrimaryDisplay()
        {
            var displays = GetDisplays();
            foreach (var d in displays)
                if (d.IsPrimary) return d;
            return displays.Count > 0 ? displays[0] : new DisplayInfo { Bounds = new Rectangle(0, 0, 1920, 1080), WorkArea = new Rectangle(0, 0, 1920, 1040), IsPrimary = true };
        }

        /// <summary>
        /// Splits the right-most secondary portrait monitor (or fallback secondary monitor) into
        /// Top / Middle / Bottom thirds and returns the Bottom third WorkArea rectangle in physical pixels.
        /// Never hardcodes pixel sizes or resolutions.
        /// </summary>
        public static Rectangle GetDefaultCompanionRect()
        {
            var displays = GetDisplays();
            DisplayInfo primary = GetPrimaryDisplay();
            DisplayInfo chosen = null;

            // 1) Prefer right-side portrait secondary monitor (right of primary)
            foreach (var d in displays)
            {
                if (d.IsPrimary) continue;
                if (d.IsPortrait && d.Bounds.Left >= primary.Bounds.Right - 10)
                {
                    if (chosen == null || d.Bounds.Left > chosen.Bounds.Left)
                        chosen = d;
                }
            }
            // 2) Fallback: any portrait secondary monitor
            if (chosen == null)
            {
                foreach (var d in displays)
                {
                    if (!d.IsPrimary && d.IsPortrait) { chosen = d; break; }
                }
            }
            // 3) Fallback: right-most secondary monitor
            if (chosen == null)
            {
                foreach (var d in displays)
                {
                    if (d.IsPrimary) continue;
                    if (chosen == null || d.Bounds.Left > chosen.Bounds.Left)
                        chosen = d;
                }
            }

            if (chosen != null)
            {
                Rectangle w = chosen.WorkArea;
                if (chosen.IsPortrait)
                {
                    // Split vertically into 3 equal thirds: place in bottom 1/3
                    int h = w.Height / 3;
                    return new Rectangle(w.Left, w.Bottom - h, w.Width, h);
                }
                else
                {
                    // Landscape secondary: right-side 40%, bottom half or comfortable panel
                    int width = Math.Max(420, (int)(w.Width * 0.42));
                    int height = Math.Max(420, (int)(w.Height * 0.55));
                    return new Rectangle(w.Right - width, w.Bottom - height, width, height);
                }
            }

            // Single-monitor fallback: bottom-right compact panel
            Rectangle pw = primary.WorkArea;
            int fw = Math.Max(420, (int)(pw.Width * 0.32));
            int fh = Math.Max(360, (int)(pw.Height * 0.36));
            return new Rectangle(pw.Right - fw - 16, pw.Bottom - fh - 16, fw, fh);
        }

        public static bool IsRectOnAnyDisplay(Rectangle r)
        {
            if (r.Width < 200 || r.Height < 180) return false;
            int cx = r.Left + r.Width / 2;
            int cy = r.Top + r.Height / 2;
            foreach (var d in GetDisplays())
            {
                if (d.Bounds.Contains(cx, cy)) return true;
            }
            return false;
        }

        public static WindowTarget FindTargetWindow(List<string> processNames, List<string> titleContains)
        {
            WindowTarget best = null;
            int bestScore = -1;

            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (!IsWindowVisible(hWnd)) return true;
                int len = GetWindowTextLength(hWnd);
                if (len <= 0) return true;
                var sb = new StringBuilder(len + 1);
                GetWindowText(hWnd, sb, sb.Capacity);
                string title = sb.ToString();

                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                string procName = "";
                try
                {
                    using (var p = Process.GetProcessById((int)pid))
                        procName = p.ProcessName;
                }
                catch
                {
                    // Elevated or anti-cheat process may deny ProcessName query from a non-elevated caller;
                    // do NOT skip the window—still allow matching via window_title_contains below.
                    procName = "";
                }

                int score = 0;
                bool procMatch = false;
                if (processNames != null && processNames.Count > 0)
                {
                    foreach (var pn in processNames)
                    {
                        if (string.Equals(procName, pn, StringComparison.OrdinalIgnoreCase))
                        {
                            procMatch = true;
                            score += 2;
                            break;
                        }
                    }
                }

                bool titleMatch = false;
                if (titleContains != null && titleContains.Count > 0)
                {
                    foreach (var tc in titleContains)
                    {
                        if (!string.IsNullOrEmpty(tc) && title.IndexOf(tc, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            titleMatch = true;
                            score += 3;
                            break;
                        }
                    }
                }

                if (!procMatch && !titleMatch) return true;
                if (processNames != null && processNames.Count > 0 && titleContains != null && titleContains.Count > 0)
                {
                    // Prefer windows matching both, but accept title match if process differs slightly
                    if (!procMatch && !titleMatch) return true;
                }

                RECT cr;
                if (!GetClientRect(hWnd, out cr)) return true;
                int cw = cr.Right - cr.Left;
                int ch = cr.Bottom - cr.Top;
                bool minimized = IsIconic(hWnd);
                if (!minimized && (cw < 200 || ch < 150)) return true;

                POINT pt = new POINT { X = 0, Y = 0 };
                ClientToScreen(hWnd, ref pt);

                if (score > bestScore)
                {
                    bestScore = score;
                    best = new WindowTarget
                    {
                        Hwnd = hWnd,
                        Title = title,
                        ProcessName = procName,
                        ClientRect = new Rectangle(pt.X, pt.Y, cw, ch),
                        IsMinimized = minimized,
                        IsVisible = true
                    };
                }
                return true;
            }, IntPtr.Zero);

            return best;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalFree(IntPtr hMem);

        private const uint CF_UNICODETEXT = 13;
        private const uint GMEM_MOVEABLE = 0x0002;
        private const uint GMEM_ZEROINIT = 0x0040;

        /// <summary>
        /// Writes plain UTF-16 text to the Win32 clipboard, explicitly calling EmptyClipboard()
        /// so prior non-text formats (images, rich/OLE objects) are always overwritten cleanly.
        /// </summary>
        public static bool SetClipboardUnicodeText(string text, IntPtr ownerHwnd)
        {
            if (text == null) return false;
            byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
            bool opened = false;
            for (int attempt = 0; attempt < 10; attempt++)
            {
                if (OpenClipboard(ownerHwnd))
                {
                    opened = true;
                    break;
                }
                System.Threading.Thread.Sleep(15);
            }
            if (!opened) return false;

            IntPtr hGlobal = IntPtr.Zero;
            bool transferred = false;
            try
            {
                if (!EmptyClipboard()) return false;
                hGlobal = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, (UIntPtr)bytes.Length);
                if (hGlobal == IntPtr.Zero) return false;

                IntPtr target = GlobalLock(hGlobal);
                if (target == IntPtr.Zero) return false;
                try
                {
                    Marshal.Copy(bytes, 0, target, bytes.Length);
                }
                finally
                {
                    GlobalUnlock(hGlobal);
                }

                if (SetClipboardData(CF_UNICODETEXT, hGlobal) != IntPtr.Zero)
                {
                    transferred = true;
                    return true;
                }
                return false;
            }
            finally
            {
                if (!transferred && hGlobal != IntPtr.Zero)
                    GlobalFree(hGlobal);
                CloseClipboard();
            }
        }

        public static Bitmap CaptureRect(Rectangle r)
        {
            if (r.Width <= 0 || r.Height <= 0) return null;
            var bmp = new Bitmap(r.Width, r.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(r.Left, r.Top, 0, 0, r.Size, CopyPixelOperation.SourceCopy);
                }
                return bmp;
            }
            catch
            {
                bmp.Dispose();
                throw;
            }
        }
    }
}
