using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Threading;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace Fangcun
{
    /// <summary>
    /// 类 Listary 的“双击空白处弹出收藏夹”：
    /// 桌面（Progman/WorkerW 下的 SysListView32）和资源管理器（CabinetWClass）空白处双击，
    /// 在鼠标位置弹出收藏夹菜单；资源管理器里还可把当前文件夹加入收藏。
    ///
    /// 为什么用全局低级鼠标钩子：桌面和资源管理器都不提供“空白处双击”的托管事件；
    /// WH_MOUSE_LL 能拿到两次左键按下，再配合 UI Automation 判断是否落在空白处。
    /// 钩子里只做轻量判定：第二次按下瞬间把 UIA 判定丢到后台线程，抬起后再异步弹菜单，
    /// 绝不在钩子回调里跑消息循环或跨进程 COM。
    /// 收藏项管理（增删/排序/改名/图标）统一由托盘「快收设置」维护，菜单只负责打开文件夹。
    /// </summary>
    internal static class FavoritesMenu
    {
        private static NativeMethods.HookProc? _hookProc;
        private static IntPtr _hook = IntPtr.Zero;
        private static bool _enabled;

        // 双击判定：第二次左键按下与第一次在系统双击时间内、且位移不超过系统双击矩形
        private static ulong _lastDownTick;
        private static NativeMethods.POINT _lastDownPoint;
        private static bool _doubleCandidate;
        private static NativeMethods.POINT _doublePoint;

        private static WinForms.ContextMenuStrip? _menu;
        private static readonly List<WinForms.ToolStripDropDown> _openMenus = new();

        // 第二次左键按下时，必须在【钩子线程（STA）同步】做完 UIA 空白判定。
        // 旧实现丢到 Task.Run：后台真正执行 FromPoint 时，双击已经生效（文件被选中/目录被切换），
        // 看到的是“事后”的界面 —— 这正是“文件夹空白双击先闪一下、再次双击才有效”和
        // “列表视图右侧空白双击无效”的根因。只有较慢的 Shell 目录读取留在后台，最多等 300ms。
        private static MenuTarget? _pendingTarget;
        private static Task<string?>? _folderTask;
        private static int _checkSeq;

        // 菜单图标缓存：按来源路径+索引缓存 16px 位图，菜单反复弹出不必重复抽取图标
        private static readonly Dictionary<string, Drawing.Bitmap?> _iconCache = new();

        public static void Initialize() => SetEnabled(App.Config.FavoritesDoubleClickEnabled);

        public static void Shutdown() => SetEnabled(false);

        public static void SetEnabled(bool enabled)
        {
            if (enabled == _enabled) return;
            if (enabled)
            {
                _hookProc = HookProc;
                _hook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _hookProc,
                    NativeMethods.GetModuleHandle(null), 0);
                if (_hook == IntPtr.Zero)
                {
                    _hookProc = null;
                    App.Log($"收藏夹双击钩子安装失败：Win32Error={Marshal.GetLastWin32Error()}");
                    return;
                }
                _enabled = true;
                App.Log("收藏夹双击钩子已启用");
            }
            else
            {
                if (_hook != IntPtr.Zero)
                {
                    NativeMethods.UnhookWindowsHookEx(_hook);
                    _hook = IntPtr.Zero;
                }
                _hookProc = null;
                _enabled = false;
                ResetDoubleClick();
                CloseMenu();
                App.Log("收藏夹双击钩子已停用");
            }
        }

        private static void ResetDoubleClick()
        {
            _lastDownTick = 0;
            _doubleCandidate = false;
            _pendingTarget = null;
            _folderTask = null;
            Interlocked.Increment(ref _checkSeq);
        }

        private static bool AnyModifierDown()
            => (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0
            || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0
            || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0;

        private static IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                if (msg == NativeMethods.WM_LBUTTONDOWN || msg == NativeMethods.WM_RBUTTONDOWN)
                {
                    var hs = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);

                    // 菜单已打开：点菜单/子菜单外任意处关闭；点菜单内交给菜单自己处理。
                    // 之所以要自己做：WPF 的消息泵不会调用 WinForms 的 ModalMenuFilter，
                    // ContextMenuStrip 自带的“点外部关闭”在这种混合环境里不生效。
                    if (_menu != null)
                    {
                        HandleClickWhileMenuOpen(hs.pt);
                    }
                    else if (msg == NativeMethods.WM_LBUTTONDOWN)
                    {
                        HandleLeftDown(hs.pt);
                    }
                    else
                    {
                        ResetDoubleClick();   // 菜单未开时的右键：清掉双击候选
                    }
                }
                else if (msg == NativeMethods.WM_LBUTTONUP && _menu == null && _doubleCandidate)
                {
                    // 第二次抬起：直接使用第二次按下时同步判定好的目标，不再重新命中。
                    var pt = _doublePoint;
                    var target = _pendingTarget;
                    var folderTask = _folderTask;
                    int seq = Volatile.Read(ref _checkSeq);
                    _doubleCandidate = false;
                    _lastDownTick = 0;
                    _pendingTarget = null;
                    _folderTask = null;
                    App.Log($"[快收] 二次抬起 seq={seq} target={(target == null ? "无" : target.Kind)} folderTask={(folderTask == null ? "无" : "有")}");
                    if (target != null) _ = ShowWhenReadyAsync(target, folderTask, pt, seq);
                }
            }
            return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        // 第一次/第二次左键按下：维护双击状态。
        // 关键改动：识别到第二次按下的瞬间就开始后台空白判定——此时系统还没处理“双击打开文件夹”，
        // 判定看到的是用户真正点中的东西，而不是已经切换到新目录后的界面。
        private static void HandleLeftDown(NativeMethods.POINT pt)
        {
            if (AnyModifierDown())
            {
                ResetDoubleClick();
                return;
            }

            ulong now = NativeMethods.GetTickCount64();
            int cx = Math.Max(2, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXDOUBLECLK));
            int cy = Math.Max(2, NativeMethods.GetSystemMetrics(NativeMethods.SM_CYDOUBLECLK));
            bool inTime = _lastDownTick != 0 && now - _lastDownTick <= NativeMethods.GetDoubleClickTime();
            bool inRect = Math.Abs(pt.X - _lastDownPoint.X) <= cx
                       && Math.Abs(pt.Y - _lastDownPoint.Y) <= cy;

            if (_doubleCandidate)          // 第三次按下：重新开始，避免三击误触
            {
                ResetDoubleClick();
                _lastDownTick = now;
                _lastDownPoint = pt;
                return;
            }

            if (inTime && inRect)
            {
                _doubleCandidate = true;   // 等第二次抬起再弹，避免菜单吃到这次抬起
                _doublePoint = pt;
                _lastDownTick = 0;

                // 二次按下这一刻同步判定：此时系统还没处理“双击打开/选中”，
                // FromPoint 看到的是用户真正点中的东西。放到后台线程就会看到“事后”界面。
                var probe = ProbeUnderlying(pt);
                int seq = Interlocked.Increment(ref _checkSeq);
                App.Log($"[快收] 二次按下 seq={seq} at=({pt.X},{pt.Y}) probe={(probe == null ? "无" : probe.Class + "/" + probe.Title)} fence={App.IsPointOverVisibleFence(pt.X, pt.Y)}");
                if (probe == null) { _pendingTarget = null; return; }

                MenuTarget? target = EvaluateMenuTarget(pt, probe);
                _pendingTarget = target;
                App.Log($"[快收] 判定结果 seq={seq} kind={target?.Kind ?? "无"}");

                // Shell 目录读取较慢且只影响“加入收藏”项，留在后台；最多等 300ms。
                if (target != null && (probe.Class == "CabinetWClass" || probe.Class == "ExploreWClass"))
                {
                    var root = probe.Root;
                    _folderTask = Task.Run(() => GetExplorerFolder(root));
                }
                return;
            }

            _lastDownTick = now;
            _lastDownPoint = pt;
        }

        // 菜单打开期间的点击：
        // 1) 点在菜单上 → 交给菜单自己处理，并清掉双击候选；
        // 2) 点在菜单外 → 同步脱离菜单态并关闭菜单，但【不】把这一击记成下一次双击的第一击。
        // 早期实现用 ResetDoubleClick() 吃掉下一次双击的第一击；改成“播种第一击”后，
        // 若用户紧接着双击（关菜单那一击与第二击在双击时间内、位置相近），第一击会被误判成第二次点击，
        // 第二击又被当成三击重置 —— 表现正是“关闭后还要再单击一下才能重新双击唤起”。
        // 关键点：避免吞掉点击靠的是【同步清空 _menu】，绝不是把关闭点击计入双击状态。
        private static void HandleClickWhileMenuOpen(NativeMethods.POINT pt)
        {
            var menu = _menu;
            if (IsPointInOpenMenu(pt))
            {
                ResetDoubleClick();
                return;
            }

            // 立即脱离“菜单打开”状态：关闭是异步的，若继续保留 _menu，
            // 100~200ms 内的第二击仍会被这里当成“菜单打开期间的点击”吞掉。
            _menu = null;
            _openMenus.Clear();
            ScheduleCloseMenu(menu);
            RestoreFenceZOrderSoon();

            // 无论左右键：关闭菜单的那一次点击都不参与双击判定。
            // 下一次双击从用户的第一击重新计时，无论他停多久、点在哪里都不会被这一击错位配对。
            ResetDoubleClick();
        }

        // 二次抬起后再弹菜单。目标已在二次按下时同步判定完毕，这里只等较慢的 Shell 目录读取。
        // 用 Background 优先级：让这次抬起消息先被目标窗口处理完，菜单才显示，
        // 避免菜单刚弹出就被“双击后抢焦点”的窗口瞬间关掉（用户看到的“闪一下”）。
        private static async Task ShowWhenReadyAsync(MenuTarget target, Task<string?>? folderTask,
            NativeMethods.POINT pt, int seq)
        {
            try
            {
                string? folder = null;
                if (folderTask != null)
                {
                    var completed = await Task.WhenAny(folderTask, Task.Delay(300)).ConfigureAwait(false);
                    if (completed == folderTask)
                    {
                        try { folder = await folderTask.ConfigureAwait(false); } catch { }
                    }
                }
                if (seq != Volatile.Read(ref _checkSeq)) { App.Log($"[快收] 弹菜单取消 seq={seq} 已被重置"); return; }
                if (!_enabled || App.IsShuttingDown) return;

                var app = System.Windows.Application.Current;
                if (app == null) return;
                _ = app.Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (!_enabled || App.IsShuttingDown) return;
                        if (seq != Volatile.Read(ref _checkSeq)) return;

                        // 只校验“窗口还是同一个”：同一资源管理器窗口即使因双击切换了目录，
                        // 标题会变但这是用户要的快收场景，不能因标题变化把菜单吞掉。
                        IntPtr nowRoot = RootUnderPoint(pt);
                        if (nowRoot != IntPtr.Zero && target.Root != IntPtr.Zero && nowRoot != target.Root)
                        {
                            App.Log($"[快收] 弹菜单取消：root 变了 {target.Root.ToInt64():X}->{nowRoot.ToInt64():X}");
                            return;
                        }

                        App.Log($"[快收] 弹菜单 seq={seq} kind={target.Kind}");
                        ShowMenu(pt, folder);
                        // 桌面双击会把桌面激活，挂在桌面下的围栏可能被系统提到普通窗口之上；
                        // 快收弹完立即把「置底」围栏重新沉回去（置顶/窗口模式保持用户选择）。
                        App.RestoreBottomFenceZOrder();
                        RestoreFenceZOrderSoon();
                    }
                    catch (Exception ex)
                    {
                        App.Log($"收藏夹菜单异常：{ex}");
                    }
                }), DispatcherPriority.Background);
            }
            catch (Exception ex)
            {
                App.Log($"收藏夹空白判定异常：{ex.Message}");
            }
        }

        private static void RestoreFenceZOrderSoon()
        {
            var app = System.Windows.Application.Current;
            if (app == null || App.IsShuttingDown) return;
            app.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!App.IsShuttingDown) App.RestoreBottomFenceZOrder();
            }), DispatcherPriority.Background);
        }

        private static bool IsPointInOpenMenu(NativeMethods.POINT pt)
        {
            foreach (var dd in _openMenus)
            {
                try
                {
                    if (dd == null || dd.IsDisposed || !dd.Visible) continue;
                    IntPtr h = dd.Handle;
                    if (h == IntPtr.Zero) continue;
                    if (NativeMethods.GetWindowRect(h, out var r)
                        && pt.X >= r.Left && pt.X < r.Right && pt.Y >= r.Top && pt.Y < r.Bottom)
                        return true;
                }
                catch { }
            }
            return false;
        }

        private static void ScheduleCloseMenu(WinForms.ContextMenuStrip? menu)
        {
            if (menu == null) return;
            var app = System.Windows.Application.Current;
            if (app == null) { TryClose(menu); return; }
            // Input 优先级：尽快关，避免关闭动作排在其它后台工作之后，导致用户感觉“过一会儿才恢复”
            app.Dispatcher.BeginInvoke(new Action(() => TryClose(menu)), DispatcherPriority.Input);
        }

        private static void TryClose(WinForms.ContextMenuStrip menu)
        {
            try { if (!menu.IsDisposed) menu.Close(); } catch { }
        }

        // 钩子内的轻量预筛：只在桌面/资源管理器窗口上才值得做 UIA 判定。
        // root/class 在第二次按下时捕获，后台任务不再重新取点，避免文件夹已打开后点到新界面。
        private static RootProbe? ProbeUnderlying(NativeMethods.POINT pt)
        {
            try
            {
                IntPtr under = NativeMethods.WindowFromPoint(pt);
                if (under == IntPtr.Zero) return null;
                IntPtr root = NativeMethods.GetAncestor(under, NativeMethods.GA_ROOT);
                if (root == IntPtr.Zero) root = under;
                string cls = ClassName(root);

                // 围栏是 AllowsTransparency 分层窗，整个窗口矩形都参与命中测试：
                // 视觉上的“桌面空白”只要落在围栏矩形内，WindowFromPoint 就返回围栏窗口，
                // 于是桌面双击永远被判成“点在围栏上”而不弹快收。
                // 这里用 UIA 精判：确实压在条目/按钮/文字上才拦截；否则穿透到桌面。
                if (cls.StartsWith("HwndWrapper[Fangcun", StringComparison.Ordinal))
                {
                    if (FenceContentAt(pt)) return null;
                    IntPtr desktop = NativeMethods.FindWindow("Progman", null);
                    if (desktop == IntPtr.Zero) return null;
                    App.Log($"[快收] 围栏透明区穿透为桌面 at=({pt.X},{pt.Y}) fence=0x{root.ToInt64():X}");
                    return new RootProbe
                    {
                        Root = desktop,
                        Class = "Progman",
                        Title = WindowTitle(desktop),
                        PassthroughFence = true
                    };
                }

                if (cls != "Progman" && cls != "WorkerW"
                    && cls != "CabinetWClass" && cls != "ExploreWClass")
                    return null;
                return new RootProbe
                {
                    Root = root,
                    Class = cls,
                    Title = WindowTitle(root)   // 用于确认弹菜单前窗口没有因“打开文件夹”而切换
                };
            }
            catch { return null; }
        }

        private sealed class RootProbe
        {
            public IntPtr Root { get; set; }
            public string Class { get; set; } = "";
            public string Title { get; set; } = "";
            public bool PassthroughFence { get; set; }   // 由围栏透明区穿透而来
        }

        // 点是否真的压在围栏的可交互内容上（条目/标题/按钮）。
        // 围栏透明背景不算 —— 视觉上它就是桌面空白。
        private static bool FenceContentAt(NativeMethods.POINT pt)
        {
            try
            {
                var el = AutomationElement.FromPoint(new System.Windows.Point(pt.X, pt.Y));
                for (int i = 0; i < 12 && el != null; i++)
                {
                    var ct = el.Current.ControlType;
                    if (ct.Equals(ControlType.DataItem) || ct.Equals(ControlType.ListItem)
                        || ct.Equals(ControlType.Button) || ct.Equals(ControlType.Text)
                        || ct.Equals(ControlType.Hyperlink) || ct.Equals(ControlType.Edit))
                        return true;
                    el = TreeWalker.ControlViewWalker.GetParent(el);
                }
            }
            catch { return true; }   // 判不了就保守拦截，不误弹
            return false;
        }

        private sealed class MenuTarget
        {
            public IntPtr Root { get; set; }
            public string Title { get; set; } = "";
            public string Kind { get; set; } = "桌面";   // 仅用于日志
        }

        private static IntPtr RootUnderPoint(NativeMethods.POINT pt)
        {
            IntPtr under = NativeMethods.WindowFromPoint(pt);
            if (under == IntPtr.Zero) return IntPtr.Zero;
            IntPtr root = NativeMethods.GetAncestor(under, NativeMethods.GA_ROOT);
            return root == IntPtr.Zero ? under : root;
        }

        // 在后台线程判定：鼠标点是否是桌面/资源管理器的“空白处”。
        // 返回 null 表示不该弹；返回目标表示可以弹，并带上资源管理器当前目录（用于“添加当前文件夹”）。
        private static MenuTarget? EvaluateMenuTarget(NativeMethods.POINT pt, RootProbe probe)
        {
            try
            {
                if (!_enabled || App.IsShuttingDown) return null;
                // 穿透围栏透明区而来的桌面点不再二次拦截；普通桌面点仍按矩形排除。
                if (!probe.PassthroughFence && App.IsPointOverVisibleFence(pt.X, pt.Y)) return null;

                if (probe.Class == "Progman" || probe.Class == "WorkerW")
                {
                    bool blank = IsDesktopBlank(pt);
                    App.Log($"[快收] 桌面判定 blank={blank}");
                    return blank
                        ? new MenuTarget { Root = probe.Root, Title = probe.Title, Kind = "桌面" }
                        : null;
                }

                if (probe.Class == "CabinetWClass" || probe.Class == "ExploreWClass")
                {
                    bool blank = IsExplorerBlank(pt);
                    App.Log($"[快收] 资源管理器判定 blank={blank}");
                    return blank
                        ? new MenuTarget { Root = probe.Root, Title = probe.Title, Kind = "资源管理器" }
                        : null;
                }
            }
            catch (Exception ex)
            {
                App.Log($"收藏夹空白判定异常：{ex.Message}");
            }
            return null;
        }

        private static string ClassName(IntPtr hwnd)
        {
            try
            {
                var sb = new System.Text.StringBuilder(256);
                NativeMethods.GetClassName(hwnd, sb, sb.Capacity);
                return sb.ToString();
            }
            catch { return ""; }
        }

        // ---------- 桌面空白 ----------
        // 【禁用跨进程 LVM_HITTEST】桌面 SysListView32 属于 explorer.exe，
        // 曾实测 SendMessage(lv, LVM_HITTEST, ref hit) 导致 explorer 在 comctl32.dll 0xc0000005 崩溃
        // （桌面一黑重启）。任何跨进程传本地结构体指针的消息都不能用。
        // 改用 UI Automation 只读遍历：命中图标(ListItem/DataItem) → 非空白；
        // 命中列表容器(SysListView32/List) → 空白；不确定 → 不弹（宁可不弹也不误触）。
        private static bool IsDesktopBlank(NativeMethods.POINT screenPt)
        {
            try
            {
                var el = AutomationElement.FromPoint(new System.Windows.Point(screenPt.X, screenPt.Y));
                if (el == null) return false;
                // 进入本函数前 EvaluateMenuTarget 已确认 root 是 Progman/WorkerW（桌面），
                // 因此只要没点中任何"项"就算空白——FromPoint 可能返回桌面根元素而非 ListView，
                // 不能强求命中 SysListView32 才认空白，否则快收在桌面永不弹。
                var walker = TreeWalker.ControlViewWalker;
                AutomationElement? cur = el;
                for (int depth = 0; cur != null && depth < 10; depth++)
                {
                    var ct = cur.Current.ControlType;
                    if (ct.Equals(ControlType.ListItem) || ct.Equals(ControlType.DataItem)
                        || ct.Equals(ControlType.TreeItem) || ct.Equals(ControlType.HeaderItem))
                        return false;   // 点在图标/项上，让系统自己处理双击
                    cur = walker.GetParent(cur);
                }
                return true;   // 桌面根区域内且未命中任何项 = 空白
            }
            catch { }
            return false;
        }

        // ---------- 资源管理器空白 ----------
        // Win10/11 的文件区是 DirectUIHWND，没有 LVM_HITTEST 可用。
        // 用 UI Automation 从鼠标点向上找：
        //   - 命中列表项/树/表头/滚动条/输入控件等 → 不是空白；
        //   - 只要祖先链进入文件列表（List/DataGrid/DirectUIHWND/UIItemsView）且没有命中项 → 是空白。
        // 原实现只认 List/DataGrid，并且遇到 Group 就提前判成“非空白”，
        // 导致列表右侧/分组视图里的真正空白处反而弹不出来。Group 现在不再拦截。
        private static bool IsExplorerBlank(NativeMethods.POINT pt)
        {
            try
            {
                var el = AutomationElement.FromPoint(new System.Windows.Point(pt.X, pt.Y));
                var walker = TreeWalker.ControlViewWalker;
                bool inFileView = false;
                var chainLog = new List<string>();
                for (int depth = 0; el != null && depth < 16; depth++)
                {
                    var ct = el.Current.ControlType;
                    chainLog.Add($"{ct.ProgrammaticName.Replace("ControlType.", "")}#{el.Current.ClassName}");
                    if (ct.Equals(ControlType.ListItem) || ct.Equals(ControlType.DataItem)
                        || ct.Equals(ControlType.TreeItem) || ct.Equals(ControlType.Tree)
                        || ct.Equals(ControlType.Header) || ct.Equals(ControlType.HeaderItem)
                        || ct.Equals(ControlType.ScrollBar) || ct.Equals(ControlType.Thumb)
                        || ct.Equals(ControlType.Edit) || ct.Equals(ControlType.Button)
                        || ct.Equals(ControlType.ToolBar) || ct.Equals(ControlType.MenuBar)
                        || ct.Equals(ControlType.StatusBar))
                    {
                        App.Log($"[快收] 资源管理器不空白 at=({pt.X},{pt.Y}) 命中={ct.ProgrammaticName} 链={string.Join(">", chainLog)}");
                        return false;
                    }

                    if (ct.Equals(ControlType.List) || ct.Equals(ControlType.DataGrid)
                        || ct.Equals(ControlType.Table))
                        inFileView = true;

                    try
                    {
                        string cls = el.Current.ClassName ?? "";
                        if (cls.Contains("DirectUIHWND", StringComparison.OrdinalIgnoreCase)
                            || cls.Contains("DUIViewWnd", StringComparison.OrdinalIgnoreCase)
                            || cls.Contains("UIItemsView", StringComparison.OrdinalIgnoreCase))
                            inFileView = true;
                    }
                    catch { }

                    var parent = walker.GetParent(el);
                    if (parent == null || parent == el) break;
                    el = parent;
                }
                if (!inFileView)
                    App.Log($"[快收] 资源管理器不在文件区 at=({pt.X},{pt.Y}) 链={string.Join(">", chainLog)}");
                return inFileView;   // 在文件区里且全程没命中任何条目/控件 = 空白
            }
            catch { }
            return false;
        }

        // 通过 UI Automation 读取活动标签页地址栏里的真实目录。
        // 多标签时 Shell.Application 会返回多个同 HWND 的浏览器对象，顺序不保证是活动页；
        // 地址栏属于“当前可见标签页”，优先用它，最不容易取错。
        private static string? GetExplorerFolderFromAddressBar(IntPtr root)
        {
            try
            {
                var rootEl = AutomationElement.FromHandle(root);
                if (rootEl == null) return null;
                var edits = rootEl.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
                foreach (AutomationElement edit in edits)
                {
                    try
                    {
                        if (edit.Current.IsOffscreen || !edit.Current.IsEnabled) continue;
                        string name = edit.Current.Name ?? "";
                        string aid = edit.Current.AutomationId ?? "";
                        if (aid.Contains("Search", StringComparison.OrdinalIgnoreCase)
                            || name.Contains("搜索", StringComparison.OrdinalIgnoreCase)
                            || name.Contains("Search", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!edit.TryGetCurrentPattern(ValuePattern.Pattern, out object pattern)) continue;
                        string value = ((ValuePattern)pattern).Current.Value;
                        if (string.IsNullOrWhiteSpace(value)) continue;
                        value = value.Trim().Trim('"');
                        if (Directory.Exists(value)) return value;
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        // 多标签页下不能按“第一个 HWND 相同的 ShellWindows 项”取目录：
        // 后台标签页与活动标签页共用一个 HWND，枚举顺序不保证。按以下顺序判定：
        //   1) 地址栏（活动标签页）能读到真实目录；
        //   2) Visible=true 的项（IE/Explorer 多标签的惯例）；
        //   3) 标题与窗口标题（去掉 “- 文件资源管理器”）匹配的项；
        //   4) 只有一个候选时才用；多个候选无法判定时返回 null，宁可不提供“加入收藏”，也不加错目录。
        private static string? GetExplorerFolder(IntPtr root)
        {
            object? shell = null;
            object? wins = null;
            try
            {
                var type = Type.GetTypeFromProgID("Shell.Application");
                if (type == null) return GetExplorerFolderFromAddressBar(root);
                shell = Activator.CreateInstance(type);
                if (shell == null) return GetExplorerFolderFromAddressBar(root);
                wins = ((dynamic)shell).Windows();
                dynamic windows = wins;
                int count = windows.Count;
                var candidates = new List<ExplorerCandidate>();

                for (int i = 0; i < count; i++)
                {
                    object? win = null;
                    try
                    {
                        win = windows.Item(i);
                        if (win == null) continue;
                        dynamic dw = win;
                        long hwnd;
                        try { hwnd = Convert.ToInt64(dw.HWND); } catch { continue; }
                        if (hwnd != root.ToInt64()) continue;

                        bool visible = false;
                        try { visible = Convert.ToBoolean(dw.Visible); } catch { }
                        string? title = null;
                        try { title = (string?)dw.Document.Title; } catch { }
                        candidates.Add(new ExplorerCandidate
                        {
                            Path = ReadBrowserPath(dw),
                            Visible = visible,
                            Title = title
                        });
                    }
                    finally
                    {
                        if (win != null) ReleaseCom(win);
                    }
                }

                if (candidates.Count == 0) return GetExplorerFolderFromAddressBar(root);

                string activeTitle = StripExplorerSuffix(WindowTitle(root));

                // 只有一个候选：标题对得上就直接用；对不上说明可能只拿到了首个标签页，
                // 改用活动标签页地址栏纠正；地址栏也读不到就不提供“加入收藏”。
                if (candidates.Count == 1)
                {
                    var only = candidates[0];
                    if (only.Path == null) return null;
                    if (string.IsNullOrEmpty(activeTitle) || TitleMatches(only, activeTitle))
                        return only.Path;
                    return GetExplorerFolderFromAddressBar(root);
                }

                // 多个同 HWND 候选：优先 Visible=true（活动标签页惯例）
                var visibleCandidate = candidates.FirstOrDefault(c => c.Visible && c.Path != null);
                if (visibleCandidate != null) return visibleCandidate.Path;

                // 再用“窗口标题 = 标签页标题/文件夹名”兜底
                var byTitle = candidates.FirstOrDefault(c => c.Path != null && TitleMatches(c, activeTitle));
                if (byTitle != null) return byTitle.Path;

                // 仍无法判断：读活动标签页地址栏；读不到就返回 null，避免把后台标签页加进收藏
                string? addressBar = GetExplorerFolderFromAddressBar(root);
                if (addressBar != null) return addressBar;
                App.Log($"多标签页无法确定当前目录（候选 {candidates.Count} 个，标题='{activeTitle}'），已跳过“加入收藏”");
            }
            catch (Exception ex)
            {
                App.Log($"读取资源管理器当前目录失败：{ex.Message}");
            }
            finally
            {
                if (wins != null) ReleaseCom(wins);
                if (shell != null) ReleaseCom(shell);
            }
            return null;
        }

        private static bool TitleMatches(ExplorerCandidate c, string activeTitle)
        {
            if (string.IsNullOrEmpty(activeTitle)) return true;
            var p = c.Path;
            return (!string.IsNullOrEmpty(c.Title) && string.Equals(c.Title, activeTitle, StringComparison.OrdinalIgnoreCase))
                || (p != null && string.Equals(FriendlyName(p), activeTitle, StringComparison.OrdinalIgnoreCase));
        }

        private sealed class ExplorerCandidate
        {
            public string? Path { get; set; }
            public bool Visible { get; set; }
            public string? Title { get; set; }
        }

        private static string? ReadBrowserPath(dynamic dw)
        {
            string? path = null;
            try
            {
                string url = (string)dw.LocationURL;
                if (!string.IsNullOrEmpty(url) && url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                    path = new Uri(url).LocalPath;
            }
            catch { }
            if (path == null || !Directory.Exists(path))
            {
                try
                {
                    string p2 = (string)dw.Document.Folder.Self.Path;
                    if (!string.IsNullOrEmpty(p2)) path = p2;
                }
                catch { }
            }
            return path != null && Directory.Exists(path) ? path : null;
        }

        private static string WindowTitle(IntPtr hwnd)
        {
            try
            {
                var sb = new System.Text.StringBuilder(512);
                NativeMethods.GetWindowText(hwnd, sb, sb.Capacity);
                return sb.ToString();
            }
            catch { return ""; }
        }

        private static string StripExplorerSuffix(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return "";
            string[] suffixes = { " - File Explorer", " - 文件资源管理器", " - Windows Explorer" };
            foreach (var suffix in suffixes)
            {
                if (title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    return title[..^suffix.Length].Trim();
            }
            return title.Trim();
        }

        private static void ReleaseCom(object o)
        {
            try { if (Marshal.IsComObject(o)) Marshal.FinalReleaseComObject(o); } catch { }
        }

        // ---------- 菜单 ----------
        // 快收菜单只负责“打开收藏的文件夹”；添加/删除/排序/改名/换图标统一到托盘「快收设置」里，
        // 因此这里不再画内联回收站，改为显示每个收藏项自己的图标（自定义图标或文件夹默认图标）。
        private static void ShowMenu(NativeMethods.POINT pt, string? explorerFolder)
        {
            CloseMenu();
            var menu = new WinForms.ContextMenuStrip
            {
                ShowImageMargin = true,
                ShowCheckMargin = false,
                ShowItemToolTips = true,
                AutoClose = true,
                ImageScalingSize = new Drawing.Size(16, 16),
                RenderMode = WinForms.ToolStripRenderMode.System
            };
            menu.Closed += (_, _) =>
            {
                _openMenus.Remove(menu);
                if (ReferenceEquals(_menu, menu)) _menu = null;
                RestoreFenceZOrderSoon();
            };

            var favorites = App.Config.FavoriteFolders
                .Where(f => !string.IsNullOrWhiteSpace(f.Path))
                .ToList();

            if (favorites.Count == 0)
            {
                menu.Items.Add(new WinForms.ToolStripMenuItem("暂无收藏（托盘「快收设置」中添加）")
                {
                    Enabled = false
                });
            }
            else
            {
                foreach (var fav in favorites)
                {
                    string path = fav.Path;
                    bool exists = Directory.Exists(path);
                    string name = string.IsNullOrWhiteSpace(fav.Name) ? FriendlyName(path) : fav.Name!;
                    var item = new WinForms.ToolStripMenuItem(exists ? name : name + "（不存在）")
                    {
                        Image = GetFavoriteMenuImage(fav),
                        ToolTipText = path
                    };
                    item.Click += (_, _) =>
                    {
                        if (Directory.Exists(path)) OpenFolder(path);
                        else App.Notify($"文件夹不存在：{path}");
                    };
                    menu.Items.Add(item);
                }
            }

            // 资源管理器里打开时，保留“把当前文件夹加入收藏”的快捷入口（设置窗里只能浏览选择）
            if (!string.IsNullOrEmpty(explorerFolder))
            {
                menu.Items.Add(new WinForms.ToolStripSeparator());
                bool exists = favorites.Any(f => string.Equals(f.Path, explorerFolder, StringComparison.OrdinalIgnoreCase));
                var add = new WinForms.ToolStripMenuItem(exists ? "当前文件夹已在收藏中" : "添加当前文件夹到收藏")
                {
                    Enabled = !exists,
                    ToolTipText = explorerFolder
                };
                add.Click += (_, _) => AddFavorite(explorerFolder!);
                menu.Items.Add(add);
            }

            _openMenus.Clear();
            _openMenus.Add(menu);
            _menu = menu;
            menu.Show(new Drawing.Point(pt.X, pt.Y));
            App.RestoreBottomFenceZOrder();
        }

        // 快收菜单图标：优先自定义图标，其次文件夹默认图标；按来源缓存为 16px 位图
        private static Drawing.Bitmap? GetFavoriteMenuImage(FavoriteFolder fav)
        {
            string key = fav.Path + "|" + (fav.IconPath ?? "") + "|" + fav.IconIndex;
            lock (_iconCache)
            {
                if (_iconCache.TryGetValue(key, out var cached)) return cached;
            }

            Drawing.Bitmap? bmp = null;
            if (!string.IsNullOrEmpty(fav.IconPath))
                bmp = IconService.GetBitmap(fav.IconPath!, Math.Max(0, fav.IconIndex), small: true);
            bmp ??= IconService.GetBitmap(fav.Path, -1, small: true);

            lock (_iconCache) _iconCache[key] = bmp;
            return bmp;
        }

        private static void AddFavorite(string path)
        {
            if (!Directory.Exists(path)) return;
            if (App.Config.FavoriteFolders.Any(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)))
                return;
            App.Config.FavoriteFolders.Insert(0, new FavoriteFolder { Path = path, Name = FriendlyName(path) });
            App.Save();
            App.Log($"收藏夹加入：{path}");
            App.Notify($"已加入收藏：{FriendlyName(path)}");
            CloseMenu();
        }

        internal static string FriendlyName(string path)
        {
            try
            {
                string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string name = Path.GetFileName(trimmed);
                return string.IsNullOrEmpty(name) ? path : name;
            }
            catch { return path; }
        }

        private static void OpenFolder(string path)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                App.Notify($"打开失败：{ex.Message}");
            }
        }

        private static void CloseMenu()
        {
            _pendingTarget = null;
            _folderTask = null;
            Interlocked.Increment(ref _checkSeq);
            var menus = _openMenus.ToArray();
            _openMenus.Clear();
            _menu = null;
            foreach (var dd in menus)
            {
                try { dd.Close(); } catch { }
            }
            if (menus.Length > 0) RestoreFenceZOrderSoon();
        }
    }
}
