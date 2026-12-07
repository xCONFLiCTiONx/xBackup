using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace xBackup
{
    public static class TrayIconHelper
    {
        private const int SM_CXSMICON = 49;

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

        public static Icon CreateCrispTrayIcon(Window? ownerWindow = null)
        {
            int size = GetTargetTrayIconSize(ownerWindow);

            // Load the exact pixel-perfect SVG-rendered layer from tray_icon.ico
            var uri = new Uri("pack://application:,,,/xBackup;component/tray_icon.ico", UriKind.Absolute);
            var resourceInfo = Application.GetResourceStream(uri)
                ?? throw new InvalidOperationException("Embedded tray_icon.ico resource not found.");

            using var stream = resourceInfo.Stream;
            return new Icon(stream, size, size);
        }

        private static int GetTargetTrayIconSize(Window? ownerWindow)
        {
            try
            {
                uint dpi = 96;
                if (ownerWindow != null)
                {
                    IntPtr hwnd = new WindowInteropHelper(ownerWindow).Handle;
                    if (hwnd != IntPtr.Zero)
                    {
                        uint winDpi = GetDpiForWindow(hwnd);
                        if (winDpi >= 96) dpi = winDpi;
                    }
                }

                int metric = GetSystemMetricsForDpi(SM_CXSMICON, dpi);
                if (metric >= 16 && metric <= 48)
                    return metric;

                return Math.Clamp((int)Math.Round(16.0 * dpi / 96.0), 16, 48);
            }
            catch
            {
                return 24;
            }
        }
    }
}
