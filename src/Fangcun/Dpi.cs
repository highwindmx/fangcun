// 每屏 DPI 换算（进程 manifest 声明 PerMonitorV2）。
//
// 单位约定（全项目统一，避免历史上 X/RelX 双源互相矛盾）：
//   · 配置与 WPF（Fence.X/Y/Width/ExpandedHeight）= DIP（96 DPI 逻辑像素）
//   · Win32 API（GetWindowRect / SetWindowPos / 鼠标消息 / Monitor 信息）= 物理像素
//   · 两者换算：物理 = round(DIP × 该屏 scale)；该屏 DIP 原点 = 物理原点 / 该屏 scale
//
// 注意：Screen.WorkingArea 在 PerMonitorV2 进程里返回物理像素（App.OnStartup 已置 WinForms 高 DPI 模式）。
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Fangcun
{
    internal static class Dpi
    {
        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmon, int dpiType, out uint dpiX, out uint dpiY);

        private const int MDT_EFFECTIVE_DPI = 0;

        /// <summary>某物理像素点所在显示器的缩放比（96 DPI = 1.0）。失败返回 1.0。</summary>
        public static double ScaleAt(int physX, int physY)
        {
            try
            {
                var pt = new NativeMethods.POINT { X = physX, Y = physY };
                IntPtr mon = NativeMethods.MonitorFromPoint(pt, NativeMethods.MONITOR_DEFAULTTONEAREST);
                if (mon != IntPtr.Zero && GetDpiForMonitor(mon, MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 && dx > 0)
                    return dx / 96.0;
            }
            catch { }
            return 1.0;
        }

        public static double ScaleOf(Screen s)
        {
            var wa = s.WorkingArea;
            return ScaleAt(wa.Left + Math.Max(1, wa.Width / 2), wa.Top + Math.Max(1, wa.Height / 2));
        }

        /// <summary>显示器工作区由物理像素换算成 DIP 矩形。</summary>
        public static RectangleF WorkAreaDip(Screen s, double scale)
        {
            var wa = s.WorkingArea;
            if (scale <= 0) scale = 1.0;
            return new RectangleF(
                (float)(wa.Left / scale), (float)(wa.Top / scale),
                (float)(wa.Width / scale), (float)(wa.Height / scale));
        }

        public static int ToPhysical(double dip, double scale) => (int)Math.Round(dip * scale);
    }
}
