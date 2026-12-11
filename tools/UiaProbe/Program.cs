// 只读探测：给定屏幕坐标，打印 Win32 命中窗口与 UIA ControlView 祖先链。
// 用法：UiaProbe.exe x1 y1 [x2 y2 ...]
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;

if (args.Length >= 1 && args[0] == "--dpi-aware")
{
    bool ok = Native.SetProcessDpiAwarenessContext(new IntPtr(-4));   // PER_MONITOR_AWARE_V2
    args = args[1..];
    Console.WriteLine($"[DPI] SetProcessDpiAwarenessContext(PMv2) => {ok}");
}

if (args.Length >= 2 && args[0] == "--proc-dpi")
{
    ProcDpi.Run(args[1]);
    return;
}

if (args.Length >= 1 && args[0] == "--blank-old")
{
    ExplorerBlankCheck.Run(args[1..], oldLogic: true);
    return;
}

if (args.Length >= 1 && args[0] == "--blank")
{
    ExplorerBlankCheck.Run(args[1..]);
    return;
}

if (args.Length >= 1 && args[0] == "--explorer")
{
    ExplorerDump.Run();
    return;
}

if (args.Length >= 1 && args[0] == "--monitors")
{
    Native.DumpMonitors();
    return;
}

if (args.Length >= 1 && args[0] == "--desktop-items")
{
    // 列出桌面图标（SysListView32 的 ListItem）名称与矩形，用于对照 FromPoint 命中结果。
    var root = AutomationElement.RootElement;
    var list = root.FindFirst(TreeScope.Descendants,
        new PropertyCondition(AutomationElement.ClassNameProperty, "SysListView32"));
    if (list == null) { Console.WriteLine("NO SysListView32"); return; }
    var items = list.FindAll(TreeScope.Children, System.Windows.Automation.Condition.TrueCondition);
    Console.WriteLine($"items={items.Count} listRect={Fmt(list.Current.BoundingRectangle)}");
    for (int i = 0; i < items.Count; i++)
    {
        var it = items[i];
        try
        {
            var r = it.Current.BoundingRectangle;
            Console.WriteLine($"  [{i}] name='{Trunc(it.Current.Name)}' ct={it.Current.ControlType.ProgrammaticName} rect=({(int)r.X},{(int)r.Y},{(int)r.Width},{(int)r.Height})");
        }
        catch (Exception ex) { Console.WriteLine($"  [{i}] ERR {ex.Message}"); }
    }
    return;
}

if (args.Length < 2 || args.Length % 2 != 0)
{
    Console.WriteLine("用法: UiaProbe.exe x1 y1 [x2 y2 ...]  |  --desktop-items");
    return;
}

for (int i = 0; i < args.Length; i += 2)
{
    if (!int.TryParse(args[i], out int x) || !int.TryParse(args[i + 1], out int y))
        continue;

    Console.WriteLine($"===== POINT ({x},{y}) =====");
    try
    {
        IntPtr under = Native.WindowFromPoint(new Native.POINT { X = x, Y = y });
        IntPtr root = Native.GetAncestor(under, 2);
        Console.WriteLine($"WIN32 under=0x{under.ToInt64():X} root=0x{root.ToInt64():X}");
        Console.WriteLine($"WIN32 underCls='{Native.Cls(under)}' rootCls='{Native.Cls(root)}' rootTitle='{Native.Title(root)}'");
        IntPtr chain = under;
        for (int k = 0; k < 8 && chain != IntPtr.Zero; k++)
        {
            Console.WriteLine($"  chain[{k}] 0x{chain.ToInt64():X} cls='{Native.Cls(chain)}' title='{Native.Title(chain)}'");
            chain = Native.GetParent(chain);
        }
    }
    catch (Exception ex) { Console.WriteLine("WIN32 ERR " + ex.Message); }

    try
    {
        var el = AutomationElement.FromPoint(new System.Windows.Point(x, y)) ?? AutomationElement.RootElement;
        for (int k = 0; k < 14 && el != null; k++)
        {
            try
            {
                var cur = el.Current;
                Console.WriteLine($"  UIA[{k}] ct={cur.ControlType.ProgrammaticName,-28} cls='{cur.ClassName}' name='{Trunc(cur.Name)}' rect={Fmt(cur.BoundingRectangle)} off={cur.IsOffscreen}");
            }
            catch (Exception ex) { Console.WriteLine($"  UIA[{k}] ERR {ex.Message}"); break; }
            var next = TreeWalker.ControlViewWalker.GetParent(el);
            if (next == null || next == el) break;
            el = next;
        }
    }
    catch (Exception ex) { Console.WriteLine("UIA ERR " + ex.Message); }

    // 关键验证：FromPoint 拿到的元素若是桌面 List，直接枚举子项看能否拿到图标。
    try
    {
        var hit = AutomationElement.FromPoint(new System.Windows.Point(x, y));
        if (hit != null && (hit.Current.ControlType.Equals(ControlType.List)
            || hit.Current.ClassName == "SysListView32"))
        {
            var kids = hit.FindAll(TreeScope.Children, System.Windows.Automation.Condition.TrueCondition);
            Console.WriteLine($"  LIST-CHILDREN count={kids.Count}");
            for (int k = 0; k < kids.Count; k++)
            {
                try
                {
                    var r = kids[k].Current.BoundingRectangle;
                    bool inside = x >= r.X && x <= r.X + r.Width && y >= r.Y && y <= r.Y + r.Height;
                    Console.WriteLine($"    [{k}] name='{Trunc(kids[k].Current.Name)}' ct={kids[k].Current.ControlType.ProgrammaticName} rect=({(int)r.X},{(int)r.Y},{(int)r.Width},{(int)r.Height}) HIT={inside}");
                }
                catch (Exception ex) { Console.WriteLine($"    [{k}] ERR {ex.Message}"); }
            }
        }
    }
    catch (Exception ex) { Console.WriteLine("  LIST-CHILDREN ERR " + ex.Message); }

    // MSAA 直判：AccessibleObjectFromPoint 由系统做命中测试，不依赖 UIA 矩形。
    try
    {
        var pt = new Native.POINT { X = x, Y = y };
        int hr = Msaa.AccessibleObjectFromPoint(pt, out IntPtr pacc, out Msaa.VARIANT child);
        if (hr != 0 || pacc == IntPtr.Zero) { Console.WriteLine($"  MSAA hr=0x{hr:X} pacc=0"); }
        else
        {
            try
            {
                var vtbl = Marshal.ReadIntPtr(pacc);
                var getRole = Marshal.GetDelegateForFunctionPointer<Msaa.GetAccRoleFn>(
                    Marshal.ReadIntPtr(vtbl, 13 * IntPtr.Size));
                var getName = Marshal.GetDelegateForFunctionPointer<Msaa.GetAccNameFn>(
                    Marshal.ReadIntPtr(vtbl, 10 * IntPtr.Size));
                int rhr = getRole(pacc, ref child, out var roleVar);
                int nhr = getName(pacc, ref child, out IntPtr bstr);
                string name = "";
                if (nhr == 0 && bstr != IntPtr.Zero) { name = Marshal.PtrToStringBSTR(bstr); Marshal.FreeBSTR(bstr); }
                Console.WriteLine($"  MSAA hr={rhr} role={(rhr == 0 ? roleVar.llVal.ToString() : "?")} name='{Trunc(name)}' childVT={child.vt}");
            }
            finally
            {
                var rel = Marshal.GetDelegateForFunctionPointer<Msaa.ReleaseFn>(
                    Marshal.ReadIntPtr(Marshal.ReadIntPtr(pacc), 2 * IntPtr.Size));
                rel(pacc);
            }
        }
    }
    catch (Exception ex) { Console.WriteLine("  MSAA ERR " + ex.Message); }
}

static string Trunc(string? s) { s ??= ""; return s.Length > 60 ? s[..60] + "…" : s; }
static string Fmt(Rect r) => $"({r.X},{r.Y},{r.Width},{r.Height})";

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X; public int Y; }
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint f);
    [DllImport("user32.dll")] public static extern IntPtr GetParent(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    public static string Cls(IntPtr h) { var sb = new StringBuilder(256); GetClassName(h, sb, sb.Capacity); return sb.ToString(); }
    public static string Title(IntPtr h) { var sb = new StringBuilder(512); GetWindowText(h, sb, sb.Capacity); return sb.ToString(); }

    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int idx);
    [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr hmon, int type, out uint dx, out uint dy);

    public delegate bool MonitorEnumProc(IntPtr hmon, IntPtr hdc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")]
    public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")] public static extern bool GetMonitorInfo(IntPtr hmon, ref MONITORINFO mi);

    public static void DumpMonitors()
    {
        // SM_XVIRTUALSCREEN=76, SM_YVIRTUALSCREEN=77, SM_CXVIRTUALSCREEN=78, SM_CYVIRTUALSCREEN=79
        Console.WriteLine($"SM_CXSCREEN={GetSystemMetrics(0)} SM_CYSCREEN={GetSystemMetrics(1)}");
        Console.WriteLine($"virtual: x={GetSystemMetrics(76)} y={GetSystemMetrics(77)} w={GetSystemMetrics(78)} h={GetSystemMetrics(79)}");
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hmon, _, _, _) =>
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hmon, ref mi))
            {
                uint dx = 0, dy = 0;
                int hr = GetDpiForMonitor(hmon, 0, out dx, out dy);
                bool primary = (mi.dwFlags & 1) != 0;
                Console.WriteLine($"monitor{(primary ? "(primary)" : "")} rect=({mi.rcMonitor.Left},{mi.rcMonitor.Top},{mi.rcMonitor.Right},{mi.rcMonitor.Bottom}) "
                    + $"size={mi.rcMonitor.Right - mi.rcMonitor.Left}x{mi.rcMonitor.Bottom - mi.rcMonitor.Top} dpi={(hr == 0 ? dx.ToString() : "?")}");
            }
            return true;
        }, IntPtr.Zero);
    }
}

internal static class Msaa
{
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    public struct VARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public long llVal;
    }

    [DllImport("oleacc.dll")]
    public static extern int AccessibleObjectFromPoint(Native.POINT pt, out IntPtr pacc, out VARIANT pvarChild);

    public delegate int GetAccRoleFn(IntPtr self, ref VARIANT varChild, out VARIANT pvarRole);
    public delegate int GetAccNameFn(IntPtr self, ref VARIANT varChild, out IntPtr bstrName);
    public delegate int ReleaseFn(IntPtr self);
}
