// 复刻 FavoritesMenu.IsExplorerBlank 的新判定，用于离线验证点位归属（只读）。
// 用法：UiaProbe.exe --blank x1 y1 [x2 y2 ...]
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;

internal static class ExplorerBlankCheck
{
    public static void Run(string[] args, bool oldLogic = false)
    {
        for (int i = 0; i < args.Length - 1; i += 2)
        {
            if (!int.TryParse(args[i], out int x) || !int.TryParse(args[i + 1], out int y)) continue;
            Console.WriteLine($"===== ({x},{y}) =====");
            try { Console.WriteLine($"  => blank={IsExplorerBlank(x, y, oldLogic)}"); }
            catch (Exception ex) { Console.WriteLine($"  => ERR {ex.Message}"); }
        }
    }

    private static bool IsExplorerBlank(int x, int y, bool oldLogic = false)
    {
        var el = AutomationElement.FromPoint(new System.Windows.Point(x, y));
        var walker = TreeWalker.ControlViewWalker;
        bool inFileView = false, sawBridge = false;
        var chain = new List<string>();
        for (int depth = 0; el != null && depth < 16; depth++)
        {
            var c = el.Current;
            var ct = c.ControlType;
            chain.Add($"{ct.ProgrammaticName.Replace("ControlType.", "")}#{c.ClassName}");
            if (ct.Equals(ControlType.ListItem) || ct.Equals(ControlType.DataItem)
                || ct.Equals(ControlType.TreeItem) || ct.Equals(ControlType.Tree)
                || ct.Equals(ControlType.Header) || ct.Equals(ControlType.HeaderItem)
                || ct.Equals(ControlType.ScrollBar) || ct.Equals(ControlType.Thumb)
                || ct.Equals(ControlType.Edit) || ct.Equals(ControlType.Button)
                || ct.Equals(ControlType.ToolBar) || ct.Equals(ControlType.MenuBar)
                || ct.Equals(ControlType.StatusBar))
            {
                Console.WriteLine($"  链={string.Join(">", chain)}");
                Console.WriteLine($"  命中排除控件 {ct.ProgrammaticName}");
                return false;
            }

            if (ct.Equals(ControlType.List) || ct.Equals(ControlType.DataGrid) || ct.Equals(ControlType.Table))
                inFileView = true;

            string cls = c.ClassName ?? "";
            if (cls.Contains("DirectUIHWND", StringComparison.OrdinalIgnoreCase)
                || cls.Contains("DUIViewWnd", StringComparison.OrdinalIgnoreCase)
                || cls.Contains("UIItemsView", StringComparison.OrdinalIgnoreCase)
                || cls.Contains("DUIListView", StringComparison.OrdinalIgnoreCase)
                || cls.Contains("ItemsView", StringComparison.OrdinalIgnoreCase))
                inFileView = true;
            else if (cls.Contains("DesktopChildSiteBridge", StringComparison.OrdinalIgnoreCase))
            {
                sawBridge = true;
                if (oldLogic) inFileView = true;   // 旧逻辑：bridge 直接当文件区（就是误弹根因）
            }

            var parent = walker.GetParent(el);
            if (parent == null || parent == el) break;
            el = parent;
        }

        int role = -1;
        if (!inFileView && sawBridge)
        {
            role = MsaaRole(x, y);
            inFileView = role == 33;   // ROLE_SYSTEM_LIST
            Console.WriteLine($"  bridge 兜底 role={role}");
        }
        Console.WriteLine($"  链={string.Join(">", chain)}");
        return inFileView;
    }

    private static int MsaaRole(int x, int y)
    {
        var pt = new Native.POINT { X = x, Y = y };
        IntPtr pacc = IntPtr.Zero;
        try
        {
            int hr = AccessibleObjectFromPoint(pt, out pacc, out var child);
            if (hr != 0 || pacc == IntPtr.Zero) return -1;
            var vtbl = Marshal.ReadIntPtr(pacc);
            var getRole = Marshal.GetDelegateForFunctionPointer<GetAccRoleFn>(Marshal.ReadIntPtr(vtbl, 13 * IntPtr.Size));
            int rhr = getRole(pacc, ref child, out var roleVar);
            return rhr != 0 ? -1 : (int)roleVar.llVal;
        }
        finally
        {
            if (pacc != IntPtr.Zero)
            {
                try
                {
                    var rel = Marshal.GetDelegateForFunctionPointer<ReleaseFn>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(pacc), 2 * IntPtr.Size));
                    rel(pacc);
                }
                catch { }
            }
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct VARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public long llVal;
    }

    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromPoint(Native.POINT pt, out IntPtr pacc, out VARIANT child);
    private delegate int GetAccRoleFn(IntPtr self, ref VARIANT varChild, out VARIANT pvarRole);
    private delegate int ReleaseFn(IntPtr self);
}
