// 只读探测：给定屏幕坐标，打印 Win32 命中窗口与 UIA ControlView 祖先链。
// 用法：UiaProbe.exe x1 y1 [x2 y2 ...]
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;

if (args.Length < 2 || args.Length % 2 != 0)
{
    Console.WriteLine("用法: UiaProbe.exe x1 y1 [x2 y2 ...]");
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
}
