using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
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

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public static Icon CreateCrispTrayIcon(Window? ownerWindow = null)
        {
            int size = GetTargetTrayIconSize(ownerWindow);

            using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.Clear(Color.Transparent);

                float scale = size / 32.0f;
                g.ScaleTransform(scale, scale);

                var arcRect = new RectangleF(4.2f, 4.2f, 23.6f, 23.6f);

                using var gradBrush = new LinearGradientBrush(
                    new PointF(4f, 4f),
                    new PointF(28f, 28f),
                    Color.FromArgb(255, 255, 184, 77),  // #FFB84D bright amber
                    Color.FromArgb(255, 243, 128, 32)); // #F38020 brand orange

                using var pen = new Pen(gradBrush, 4.2f)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Flat
                };

                // Upper & lower clockwise sync arcs
                g.DrawArc(pen, arcRect, 195f, 128f);
                g.DrawArc(pen, arcRect, 15f, 128f);

                // Upper-right arrowhead
                var arrowTop = new[]
                {
                    new PointF(29.8f, 12.6f),
                    new PointF(21.4f, 11.4f),
                    new PointF(27.0f, 4.8f)
                };
                using var brightBrush = new SolidBrush(Color.FromArgb(255, 255, 184, 77));
                g.FillPolygon(brightBrush, arrowTop);

                // Lower-left arrowhead
                var arrowBottom = new[]
                {
                    new PointF(2.2f, 19.4f),
                    new PointF(10.6f, 20.6f),
                    new PointF(5.0f, 27.2f)
                };
                using var orangeBrush = new SolidBrush(Color.FromArgb(255, 243, 128, 32));
                g.FillPolygon(orangeBrush, arrowBottom);

                // Crisp center core dot
                g.FillEllipse(brightBrush, 12.8f, 12.8f, 6.4f, 6.4f);
            }

            IntPtr hIcon = bmp.GetHicon();
            try
            {
                using var tempIcon = Icon.FromHandle(hIcon);
                return (Icon)tempIcon.Clone();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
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
                if (metric >= 16 && metric <= 64)
                    return metric;

                return Math.Clamp((int)Math.Round(16.0 * dpi / 96.0), 16, 64);
            }
            catch
            {
                return 32;
            }
        }
    }
}
