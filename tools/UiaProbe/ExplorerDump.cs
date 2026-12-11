// 诊断：导出资源管理器窗口的 Win32 子窗树 + UIA 控制视图树，用于定位"地址栏/命令栏算不算文件区"。
using System.Text;
using System.Windows.Automation;

internal static class ExplorerDump
{
    public static void Run()
    {
        var root = AutomationElement.RootElement;
        var wins = root.FindAll(TreeScope.Children,
            new PropertyCondition(AutomationElement.ClassNameProperty, "CabinetWClass"));
        Console.WriteLine($"CabinetWClass windows = {wins.Count}");
        for (int i = 0; i < wins.Count; i++)
        {
            var w = wins[i];
            try
            {
                var r = w.Current.BoundingRectangle;
                if (w.Current.IsOffscreen || r.Width < 100) continue;
                Console.WriteLine();
                Console.WriteLine($"===== window[{i}] name='{w.Current.Name}' rect=({(int)r.X},{(int)r.Y},{(int)r.Width},{(int)r.Height}) hwnd=0x{w.Current.NativeWindowHandle:X} =====");
                DumpUia(w, 0, 6);
            }
            catch (Exception ex) { Console.WriteLine($"  ERR {ex.Message}"); }
        }
    }

    private static void DumpUia(AutomationElement el, int depth, int maxDepth)
    {
        var pad = new string(' ', depth * 2);
        try
        {
            var c = el.Current;
            var r = c.BoundingRectangle;
            Console.WriteLine($"{pad}[{depth}] {c.ControlType.ProgrammaticName.Replace("ControlType.", ""),-14} cls='{c.ClassName}' aid='{c.AutomationId}' name='{Trunc(c.Name)}' rect=({(int)r.X},{(int)r.Y},{(int)r.Width},{(int)r.Height})");
        }
        catch (Exception ex) { Console.WriteLine($"{pad}[{depth}] ERR {ex.Message}"); return; }

        if (depth >= maxDepth) return;
        AutomationElement? child = null;
        try { child = TreeWalker.ControlViewWalker.GetFirstChild(el); } catch { }
        int n = 0;
        while (child != null && n < 30)
        {
            DumpUia(child, depth + 1, maxDepth);
            try { child = TreeWalker.ControlViewWalker.GetNextSibling(child); } catch { break; }
            n++;
        }
    }

    private static string Trunc(string? s)
    {
        s ??= "";
        return s.Length > 50 ? s[..50] + "…" : s;
    }
}
