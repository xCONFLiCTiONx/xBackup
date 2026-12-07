using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace xBackup
{
    /// <summary>
    /// Applies the exact xPrivacyGuard Antigravity Dark Gray DWM titlebar chrome (#151518 caption, #2C2C33 border, #F4F4F5 text).
    /// </summary>
    public static class DwmThemeHelper
    {
        private const int DwmwaUseImmersiveDarkMode = 20;
        private const int DwmwaBorderColor = 34;
        private const int DwmwaCaptionColor = 35;
        private const int DwmwaTextColor = 36;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

        private const uint MonitorDefaultToNearest = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect32
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public int cbSize;
            public Rect32 rcMonitor;
            public Rect32 rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(nint hMonitor, ref MonitorInfo lpmi);

        public static Rect GetWorkAreaDip(Window window)
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd != 0)
                {
                    var hMon = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
                    if (hMon != 0)
                    {
                        var mi = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
                        if (GetMonitorInfo(hMon, ref mi))
                        {
                            var source = PresentationSource.FromVisual(window);
                            if (source?.CompositionTarget != null)
                            {
                                var m = source.CompositionTarget.TransformFromDevice;
                                var tl = m.Transform(new Point(mi.rcWork.Left, mi.rcWork.Top));
                                var br = m.Transform(new Point(mi.rcWork.Right, mi.rcWork.Bottom));
                                return new Rect(tl, br);
                            }
                        }
                    }
                }
            }
            catch { }
            return SystemParameters.WorkArea;
        }

        public static void ClampToWorkArea(Window window, bool centerInOwnerOrWorkArea = false)
        {
            try
            {
                if (window.WindowState == WindowState.Maximized) return;

                var wa = GetWorkAreaDip(window);
                double maxW = Math.Max(320, wa.Width - 16);
                double maxH = Math.Max(240, wa.Height - 16);

                if (window.MinWidth > maxW) window.MinWidth = maxW;
                if (window.MinHeight > maxH) window.MinHeight = maxH;

                double w = double.IsNaN(window.Width) ? window.ActualWidth : window.Width;
                double h = double.IsNaN(window.Height) ? window.ActualHeight : window.Height;

                if (w > maxW)
                {
                    w = maxW;
                    window.Width = maxW;
                }
                if (h > maxH)
                {
                    h = maxH;
                    if (window.SizeToContent != SizeToContent.Height && window.SizeToContent != SizeToContent.WidthAndHeight)
                    {
                        window.Height = maxH;
                    }
                    else
                    {
                        window.MaxHeight = maxH;
                    }
                }

                if (w <= 0) w = window.ActualWidth;
                if (h <= 0) h = window.ActualHeight;

                double left = window.Left;
                double top = window.Top;

                if (centerInOwnerOrWorkArea || double.IsNaN(left) || double.IsNaN(top))
                {
                    if (window.Owner is { IsVisible: true } owner)
                    {
                        Rect ownerRect = owner.WindowState == WindowState.Maximized
                            ? GetWorkAreaDip(owner)
                            : new Rect(owner.Left, owner.Top, owner.ActualWidth > 0 ? owner.ActualWidth : owner.Width, owner.ActualHeight > 0 ? owner.ActualHeight : owner.Height);
                        left = ownerRect.Left + (ownerRect.Width - w) / 2.0;
                        top = ownerRect.Top + (ownerRect.Height - h) / 2.0;
                    }
                    else
                    {
                        left = wa.Left + (wa.Width - w) / 2.0;
                        top = wa.Top + (wa.Height - h) / 2.0;
                    }
                }

                if (left + w > wa.Right - 8) left = wa.Right - w - 8;
                if (top + h > wa.Bottom - 8) top = wa.Bottom - h - 8;
                if (left < wa.Left + 8) left = wa.Left + 8;
                if (top < wa.Top + 8) top = wa.Top + 8;

                window.Left = left;
                window.Top = top;
            }
            catch { }
        }

        public static void ApplyDarkWindowChrome(Window window)
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd == 0) return;

                int dark = 1;
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

                int captionColor = 0x00181515; // #151518
                int borderColor = 0x00332C2C;  // #2C2C33
                int textColor = 0x00F5F4F4;    // #F4F4F5
                DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionColor, sizeof(int));
                DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColor, sizeof(int));
                DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref textColor, sizeof(int));
            }
            catch { }
        }
    }
}
