// 诊断：读取目标进程的 DPI 感知模式（PerMonitorV2 / 系统感知 / 不感知）。
// 用法：UiaProbe.exe --proc-dpi <pid 或进程名不含 .exe>
using System.Diagnostics;
using System.Runtime.InteropServices;

internal static class ProcDpi
{
    public static void Run(string arg)
    {
        Process? p = null;
        if (int.TryParse(arg, out int pid)) p = Process.GetProcessById(pid);
        else p = Process.GetProcessesByName(arg).FirstOrDefault();
        if (p == null) { Console.WriteLine($"进程未找到：{arg}"); return; }

        IntPtr h = OpenProcess(0x1000 /*PROCESS_QUERY_LIMITED_INFORMATION*/, false, p.Id);
        if (h == IntPtr.Zero) { Console.WriteLine("OpenProcess 失败"); return; }
        try
        {
            int hr = GetProcessDpiAwareness(h, out int awareness);
            string name = awareness switch
            {
                0 => "UNAWARE（不感知，最糟）",
                1 => "SYSTEM_AWARE（系统感知 → 副屏坐标被虚拟化）",
                2 => "PER_MONITOR_AWARE（V1）",
                _ => $"未知({awareness})"
            };
            Console.WriteLine($"pid={p.Id} name={p.ProcessName} hr=0x{hr:X} awareness={name}");
            Console.WriteLine(awareness == 1
                ? "结论：副屏会被 ×(主屏DPI/副屏DPI) 虚拟化，钩子 pt 与 GetCursorPos 不同系。"
                : "结论：坐标空间统一为物理像素。");
        }
        finally { CloseHandle(h); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);
    // shcore.GetProcessDpiAwareness 只有 UNAWARE / SYSTEM_AWARE / PER_MONITOR_AWARE 三档，
    // PerMonitorV2 会报成 PER_MONITOR_AWARE(2)，配合 exe manifest 里的字符串一起看即可。
    [DllImport("shcore.dll")]
    private static extern int GetProcessDpiAwareness(IntPtr h, out int awareness);
}
