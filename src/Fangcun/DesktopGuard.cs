// 桌面输入健康守卫。
//
// 事故（2026-12-13 实测）：某次模态弹窗把 Progman 置成 WS_DISABLED 且未恢复，
// 整个桌面子树立刻拒绝鼠标输入 —— 表现为「点桌面只响提示音、桌面图标全点不动」，
// 而且弹窗进程被杀掉以后仍然持续（EnableWindow(FALSE) 不会随进程退出回滚）。
// 实测指纹：FindWindow("Progman") 的 style 含 WS_DISABLED(0x08000000)，
// 而 SHELLDLL_DefView / SysListView32 本身仍是 enabled —— 只有祖先是禁用的。
//
// 这里提供两道兜底：①启动自愈；②每秒巡检（只读 style，开销可忽略）。
using System;
using System.Runtime.InteropServices;

namespace Fangcun
{
    internal static class DesktopGuard
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string? cls, string? name);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? name);

        [DllImport("user32.dll")]
        private static extern bool EnableWindow(IntPtr hwnd, bool enable);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hwnd, int index);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hwnd);

        private const int GWL_STYLE = -16;
        private const int WS_DISABLED = 0x08000000;

        // 句柄缓存：本函数每秒调一次，FindWindow 每次都要枚举顶层窗口，太浪费。
        private static IntPtr _progman, _defView, _listView;

        /// <summary>把桌面三层窗口恢复成启用状态，返回修复数量（0 = 本来正常）。</summary>
        public static int EnsureEnabled()
        {
            try
            {
                if (!IsWindow(_progman) || !IsWindow(_defView)) Resolve();
                if (_progman == IntPtr.Zero) return 0;

                int fixedCount = 0;
                fixedCount += ReEnable(_progman);
                fixedCount += ReEnable(_defView);
                fixedCount += ReEnable(_listView);
                if (fixedCount > 0)
                {
                    AppLayered.Log($"[Guard] 桌面输入被禁用（Progman 等 {fixedCount} 个窗口 WS_DISABLED），已恢复");
                    App.Log($"[桌面守卫] 恢复被禁用的桌面窗口 {fixedCount} 个（点击桌面无响应的根因）");
                }
                return fixedCount;
            }
            catch { return 0; }
        }

        private static void Resolve()
        {
            _progman = FindWindow("Progman", null);
            _defView = _progman == IntPtr.Zero ? IntPtr.Zero : FindWindowEx(_progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            _listView = _defView == IntPtr.Zero ? IntPtr.Zero : FindWindowEx(_defView, IntPtr.Zero, "SysListView32", null);
        }

        private static int ReEnable(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return 0;
            if ((GetWindowLong(hwnd, GWL_STYLE) & WS_DISABLED) == 0) return 0;
            EnableWindow(hwnd, true);
            return 1;
        }
    }
}
