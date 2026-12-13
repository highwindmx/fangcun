using System;
using System.Windows.Threading;
using WF = System.Windows.Forms;

namespace Fangcun
{
    /// <summary>
    /// 围栏右键菜单 / 「⋯」菜单的生命周期管理：点任何非菜单处（含桌面、其他围栏、任务栏）或按 ESC 即消失。
    ///
    /// 为什么不能靠 ContextMenuStrip 自带的关闭：
    ///  1) WinForms 的“点菜单外关闭”走的是 <c>Application.AddMessageFilter</c> 装的 ModalMenuFilter，
    ///     它只被 WinForms 自己的消息循环调用；本程序是 WPF 消息泵，过滤器从不执行 → 点桌面菜单不消失。
    ///     （快收菜单早就在 FavoritesMenu 里为此自建了关闭逻辑。）
    ///  2) 围栏是桌面 (Progman) 的 NOACTIVATE 子窗，点桌面根本不产生“激活切换”，
    ///     连 WM_ACTIVATE / WM_CAPTURECHANGED 这条兜底路径也断掉，ContextMenuStrip 完全感知不到。
    ///
    /// 所以这里不新增钩子，而是复用 App 已有的全局鼠标/键盘钩子（全进程单例）：
    ///   鼠标任一键按下 → 点在菜单（含已展开子菜单）之外就关闭；ESC → 关闭。
    /// </summary>
    internal static class MenuDismisser
    {
        static WF.ContextMenuStrip? _menu;

        /// <summary>当前是否有围栏菜单打开（菜单关闭是异步的，状态一律以本字段为准，见 Close）。</summary>
        public static bool IsOpen => _menu != null;

        /// <summary>显示菜单并接管其生命周期（同一时刻只保留一个围栏菜单）。</summary>
        public static void ShowAt(WF.ContextMenuStrip menu, System.Drawing.Point pt)
        {
            Close("被新菜单顶替");
            _menu = menu;
            menu.Closed += (_, _) =>
            {
                if (ReferenceEquals(_menu, menu)) _menu = null;
            };
            menu.Show(pt);
        }

        /// <summary>鼠标在 (x,y) 按下：不在菜单范围内则关闭。</summary>
        public static void CloseIfClickOutside(int x, int y)
        {
            var menu = _menu;
            if (menu == null) return;
            if (ContainsPoint(menu, x, y)) return;
            Close($"菜单外点击 ({x},{y})");
        }

        /// <summary>ESC：有菜单就关闭。</summary>
        public static void CloseIfOpen()
        {
            if (_menu != null) Close("ESC");
        }

        static void Close(string reason)
        {
            var menu = _menu;
            // 先同步脱离“打开”状态：菜单真正关闭是异步的（BeginInvoke），
            // 若继续保留引用，紧随其后的同一次按下 / 双击仍会被当成“点在菜单上”。
            _menu = null;
            if (menu == null || menu.IsDisposed) return;
            AppLayered.Log($"[菜单] 关闭（{reason}）");

            var app = System.Windows.Application.Current;
            if (app == null)
            {
                try { menu.Close(); } catch { }
                return;
            }
            // Input 优先级：尽快关，别排在后台任务后面，否则用户会觉得“点了没反应，过一会儿才没”。
            app.Dispatcher.BeginInvoke(new Action(() =>
            {
                try { if (!menu.IsDisposed) menu.Close(); } catch { }
            }), DispatcherPriority.Input);
        }

        /// <summary>菜单本身 + 所有已展开的子菜单都算“菜单内”（每个子菜单是独立 HWND，必须逐个比矩形）。</summary>
        static bool ContainsPoint(WF.ToolStrip strip, int x, int y)
        {
            if (HitTest(strip as WF.ToolStripDropDown, x, y)) return true;
            foreach (WF.ToolStripItem item in strip.Items)
                if (item is WF.ToolStripDropDownItem di && ContainsPoint(di.DropDown, x, y)) return true;
            return false;
        }

        static bool HitTest(WF.ToolStripDropDown? dd, int x, int y)
        {
            if (dd == null) return false;
            try
            {
                // 未展开的下拉不要碰 Handle（会硬建一个隐藏窗口）；先看可见性。
                if (dd.IsDisposed || !dd.Visible) return false;
                IntPtr h = dd.Handle;
                if (h == IntPtr.Zero) return false;
                if (!NativeMethods.GetWindowRect(h, out var r)) return false;
                return x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom;
            }
            catch { return false; }
        }
    }
}
