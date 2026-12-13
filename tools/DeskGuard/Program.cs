// 桌面（Progman / SHELLDLL_DefView / SysListView32）输入可用性诊断与修复。
//
// 背景（2026-12-13 实测）：任何进程对 Progman 调 EnableWindow(FALSE) 而未恢复，
// 整个桌面子树就不再接受鼠标输入 —— 现象是"点桌面只响提示音、桌面图标全点不动"。
// 本项目历史上由一次 WinForms Form.ShowDialog()（未指定 owner）触发过一次。
//
// 用法：
//   DeskGuard           只读诊断，打印桌面各层窗口的 enabled 状态
//   DeskGuard --fix     把 Progman / DefView / SysListView32 重新启用
using System;
using System.Runtime.InteropServices;
using System.Text;

internal static class Program
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindow(string? cls, string? name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr h, StringBuilder sb, int max);

    [DllImport("user32.dll")] static extern bool EnableWindow(IntPtr h, bool enable);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);

    const int GWL_STYLE = -16;
    const int WS_DISABLED = 0x08000000;

    static int _problems;

    static void Report(string label, IntPtr h, bool fix)
    {
        if (h == IntPtr.Zero) { Console.WriteLine($"  {label,-14} <未找到>"); return; }
        bool enabled = IsWindowEnabled(h);
        int style = GetWindowLong(h, GWL_STYLE);
        bool disabledBit = (style & WS_DISABLED) != 0;
        Console.WriteLine($"  {label,-14} hwnd=0x{h.ToInt64():X} visible={IsWindowVisible(h)} enabled={enabled} WS_DISABLED={disabledBit}");
        if (enabled && !disabledBit) return;
        _problems++;
        if (fix)
        {
            EnableWindow(h, true);
            Console.WriteLine($"    -> 已重新启用，enabled={IsWindowEnabled(h)}");
        }
    }

    static int Main(string[] args)
    {
        bool fix = args.Length > 0 && args[0].Equals("--fix", StringComparison.OrdinalIgnoreCase);

        IntPtr progman = FindWindow("Progman", null);
        IntPtr defView = progman == IntPtr.Zero ? IntPtr.Zero : FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        IntPtr listView = defView == IntPtr.Zero ? IntPtr.Zero : FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);

        Console.WriteLine(fix ? "== 桌面输入状态（修复模式）==" : "== 桌面输入状态（只读）==");
        Report("Progman", progman, fix);
        Report("SHELLDLL_DefView", defView, fix);
        Report("SysListView32", listView, fix);

        if (_problems == 0) Console.WriteLine("结论：桌面各层均为启用状态，正常。");
        else if (fix) Console.WriteLine($"结论：修复了 {_problems} 处被禁用的桌面窗口。");
        else Console.WriteLine($"结论：发现 {_problems} 处桌面窗口被禁用 —— 这就是“点击桌面只响提示音、图标点不动”的原因。加 --fix 可即时恢复。");

        return _problems == 0 ? 0 : 1;
    }
}
