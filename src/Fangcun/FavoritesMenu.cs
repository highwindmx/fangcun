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
    /// 类 Listary 的“快收”菜单：在唤起点弹出收藏的文件夹。
    /// 唤起方式可在「快收设置」选择：桌面/资源管理器空白处双击、Ctrl+双击、Shift+双击。
    ///
    /// 为什么用全局低级鼠标钩子：桌面和资源管理器都不提供“空白处双击”的托管事件；
    /// WH_MOUSE_LL 能拿到两次左键按下，再配合修饰键状态与 UI Automation 判断是否落在空白处。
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
        // 鼠标钩子 pt 在 PerMonitorV2 下给的是【逻辑像素】，GetCursorPos 给的是【物理像素】。
        // 混合 DPI 副屏（如 150% 缩放）二者相差 1.5 倍，菜单定位/命中必须用物理值。
        private static NativeMethods.POINT _doublePhysicalPoint;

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

        // 当前菜单的层级守卫（见 TopMostGuard）：菜单关闭时一并释放。
        private static TopMostGuard? _topGuard;

        // ContextMenuStrip.Show() 内部会用 SetWindowPos 把窗口按普通 z 序显示，
        // 覆盖掉 Show 之前设的 topmost —— 这就是"先被窗口挡住、再被提上来"两段式的根因。
        // 光在 Show 前后调 SetWindowPos 赢不了它：子类化菜单句柄，在每次窗口位置/层级变化
        // 请求（WM_WINDOWPOSCHANGING）里把 insertAfter 强制改成 HWND_TOPMOST，
        // 从第一帧起菜单就在最前面，WinForms 后续的重布局也改不回去。
        private sealed class TopMostGuard : WinForms.NativeWindow
        {
            private const int WM_WINDOWPOSCHANGING = 0x0047;

            [StructLayout(LayoutKind.Sequential)]
            private struct WINDOWPOS
            {
                public IntPtr hwnd;
                public IntPtr hwndInsertAfter;
                public int x, y, cx, cy;
                public uint flags;
            }

            protected override void WndProc(ref WinForms.Message m)
            {
                if (m.Msg == WM_WINDOWPOSCHANGING && m.LParam != IntPtr.Zero)
                {
                    try
                    {
                        var wp = Marshal.PtrToStructure<WINDOWPOS>(m.LParam);
                        // 无条件把 insertAfter 钉成 topmost，并清掉 NOZORDER 让它生效。
                        // WinForms Show 内部可能传 HWND_TOP 也可能带 NOZORDER，两种都要拦。
                        // 只动层级，坐标/尺寸原样透传。
                        wp.flags &= ~NativeMethods.SWP_NOZORDER;
                        wp.hwndInsertAfter = NativeMethods.HWND_TOPMOST;
                        Marshal.StructureToPtr(wp, m.LParam, false);
                    }
                    catch { }
                }
                base.WndProc(ref m);
            }
        }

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
                    var physicalPt = _doublePhysicalPoint;
                    var target = _pendingTarget;
                    var folderTask = _folderTask;
                    int seq = Volatile.Read(ref _checkSeq);
                    _doubleCandidate = false;
                    _lastDownTick = 0;
                    _pendingTarget = null;
                    _folderTask = null;
                    App.Log($"[快收] 二次抬起 seq={seq} target={(target == null ? "无" : target.Kind)} folderTask={(folderTask == null ? "无" : "有")}");
                    if (target != null) _ = ShowWhenReadyAsync(target, folderTask, pt, physicalPt, seq);
                }
            }
            return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        // 唤起方式要求的修饰键：普通双击要求不按修饰键，Ctrl/Shift 模式要求只按住对应键。
        // 按住 Alt 一律不触发，避免和系统 Alt+双击 快捷键冲突。
        private static bool ModifiersMatch(FavoritesTriggerMode mode)
        {
            bool ctrl = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0;
            bool shift = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0;
            bool alt = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0;
            if (alt) return false;
            return mode switch
            {
                FavoritesTriggerMode.CtrlDoubleClick => ctrl && !shift,
                FavoritesTriggerMode.ShiftDoubleClick => shift && !ctrl,
                _ => !ctrl && !shift,
            };
        }

        // 唤起方式切换时清掉进行中的双击状态，避免模式切换后残留候选被误触发
        internal static void ResetPendingState() => ResetDoubleClick();

        // 第一次/第二次左键按下：维护双击状态。
        // 关键改动：识别到第二次按下的瞬间就开始同步空白判定——此时系统还没处理“双击打开文件夹”，
        // 判定看到的是用户真正点中的东西，而不是已经切换到新目录后的界面。
        //
        // 【坐标源铁律（2026-12-11 定稿）】只认低级钩子给的 pt。
        // WH_MOUSE_LL 的 pt 永远是原始物理像素（与 UIA / GetWindowRect / SetWindowPos 同系），
        // 而 GetCursorPos 会随进程 DPI 感知模式被虚拟化：进程若是「系统 DPI 感知(144)」，
        // 96 DPI 副屏上的 GetCursorPos 恰好是钩子 pt 的 1.5 倍，且能算出屏外的点（实测 (-817,963)→(-1225,1445)）。
        // 历史上把 GetCursorPos 当“物理坐标”、钩子 pt 当“逻辑坐标”是反的，导致每次修都在错误坐标系上打补丁。
        // 现在 app.manifest 已声明 PerMonitorV2，两套坐标合一，但代码仍只用钩子 pt —— 单一来源，永不再混用。
        private static void HandleLeftDown(NativeMethods.POINT pt)
        {
            if (!ModifiersMatch(App.Config.FavoritesTrigger))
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
                _doublePhysicalPoint = pt;   // 唯一的物理坐标源
                var probe = ProbeUnderlying(pt);
                int seq = Interlocked.Increment(ref _checkSeq);
                App.Log($"[快收] 二次按下 seq={seq} pt=({pt.X},{pt.Y}) probe={(probe == null ? "无" : probe.Class + "/" + probe.Title)} fence={App.IsPointOverVisibleFence(pt.X, pt.Y)}{CursorSanity(pt)}");
                if (probe == null) { _pendingTarget = null; return; }

                MenuTarget? target = EvaluateMenuTarget(pt, probe);
                _pendingTarget = target;
                App.Log($"[快收] 判定结果 seq={seq} kind={target?.Kind ?? "无"}");
                // 桌面双击：必须【现在】（钩子内、消息送达桌面之前）同步摘掉 Bottom 围栏的桌面 owner。
                // 一旦消息传给桌面把它激活，owner=桌面的围栏就会被连带抬起——那时再补救已晚（前几次的教训）。
                // 只广播，由围栏自己摘；菜单关闭时再广播恢复。资源管理器双击不涉及桌面激活，不摘。
                if (target != null && target.Kind == "桌面")
                    App.NotifyFavoritesOwnerDetach();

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

        // 坐标源巡检：钩子 pt（物理）与 GetCursorPos 不一致，说明进程 DPI 感知不是 PerMonitorV2
        // （app.manifest 丢声明或被覆盖）。这条日志是“坐标系混用”复发的唯一可靠报警。
        private static string CursorSanity(NativeMethods.POINT hookPt)
        {
            try
            {
                if (!NativeMethods.GetCursorPos(out var cur)) return "";
                int dx = cur.X - hookPt.X, dy = cur.Y - hookPt.Y;
                if (Math.Abs(dx) <= 2 && Math.Abs(dy) <= 2) return "";
                return $" !!!坐标源不一致 hook=({hookPt.X},{hookPt.Y}) cursor=({cur.X},{cur.Y}) —— 检查 DPI 感知(应 PerMonitorV2)";
            }
            catch { return ""; }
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
            // 钩子 pt 已是物理像素（与菜单 GetWindowRect 同坐标系），直接用，不再二次取源。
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

            // 无论左右键：关闭菜单的那一次点击都不参与双击判定。
            // 下一次双击从用户的第一击重新计时，无论他停多久、点在哪里都不会被这一击错位配对。
            ResetDoubleClick();
        }

        // 二次抬起后再弹菜单。目标已在二次按下时同步判定完毕，这里只等较慢的 Shell 目录读取。
        // 用 Background 优先级：让这次抬起消息先被目标窗口处理完，菜单才显示，
        // 避免菜单刚弹出就被“双击后抢焦点”的窗口瞬间关掉（用户看到的“闪一下”）。
        private static async Task ShowWhenReadyAsync(MenuTarget target, Task<string?>? folderTask,
            NativeMethods.POINT pt, NativeMethods.POINT physicalPt, int seq)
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
                        //
                        // 【副屏桌面不能做这个校验】桌面 root 在二次按下→抬起这 120ms 里会
                        // 因“桌面被激活”发生 Progman→WorkerW（0x10178→0xE083A）的层级切换，
                        // HWND 必然不同；日志已确认两次“root 变了”全是副屏桌面双击、判定本来正确。
                        // 该校验的本意只是防止资源管理器双击后跳到别的窗口，只对资源管理器保留。
                        if (target.Kind == "资源管理器")
                        {
                            IntPtr nowRoot = RootUnderPoint(physicalPt);
                            if (nowRoot != IntPtr.Zero && target.Root != IntPtr.Zero && nowRoot != target.Root)
                            {
                                App.Log($"[快收] 弹菜单取消：root 变了 {target.Root.ToInt64():X}->{nowRoot.ToInt64():X}");
                                return;
                            }
                        }

                        App.Log($"[快收] 弹菜单 seq={seq} kind={target.Kind}");
                        ShowMenu(physicalPt, folder);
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
                if (el != null)
                {
                    // 快路径：UIA 有时能直接给出 ListItem（图标），命中即判非空白。
                    var walker = TreeWalker.ControlViewWalker;
                    AutomationElement? cur = el;
                    for (int depth = 0; cur != null && depth < 10; depth++)
                    {
                        var ct = cur.Current.ControlType;
                        if (ct.Equals(ControlType.ListItem) || ct.Equals(ControlType.DataItem)
                            || ct.Equals(ControlType.TreeItem) || ct.Equals(ControlType.HeaderItem))
                            return false;
                        cur = walker.GetParent(cur);
                    }
                }
            }
            catch { }

            // 【最终判定走 MSAA】UIA 对桌面图标不可靠：
            //   1) FromPoint 有时只返回 List 容器，图标与空白返回完全相同；
            //   2) BoundingRectangle 会偶发异常值——实测同一进程两次调用，桌面 List 矩形
            //      一次 (-1920,0,3840,1200)（正确物理值），一次 (-2880,0,5760,1800)（又把物理乘了 1.5）；
            //      图标矩形在 336 与 -960 之间跳。按用户排查建议第 4 条，这类极端值一律不可用。
            // 因此不再用矩形做点包含，改由系统命中测试直接给角色。
            return IsMsaaDesktopBlank(screenPt);
        }

        // MSAA 空白判定：AccessibleObjectFromPoint 由系统直接命中测试，不依赖任何矩形换算。
        // 采用【白名单】：只有明确是桌面容器（LIST 列表 / CLIENT 客户区）才算空白；
        // 图标(LISTITEM 34)、图标文字、按钮等一律判非空白 —— 宁可漏弹快收，也不误吞双击。
        private static bool IsMsaaDesktopBlank(NativeMethods.POINT pt)
        {
            int role = MsaaRoleAt(pt);
            if (role < 0) return false;   // 取不到就不弹，避免误吞双击
            bool blank = role == NativeMethods.ROLE_SYSTEM_LIST
                      || role == NativeMethods.ROLE_SYSTEM_CLIENT;
            App.Log($"[快收] MSAA role={role} blank={blank} at=({pt.X},{pt.Y})");
            return blank;
        }

        // 系统命中测试给出的 MSAA 角色（AccessibleObjectFromPoint，只读、不跨进程传结构体）。
        // 取不到返回 -1。桌面与资源管理器空白判定共用。
        private static int MsaaRoleAt(NativeMethods.POINT pt)
        {
            IntPtr pacc = IntPtr.Zero;
            try
            {
                int hr = NativeMethods.AccessibleObjectFromPoint(pt, out pacc, out var child);
                if (hr != 0 || pacc == IntPtr.Zero)
                {
                    App.Log($"[快收] MSAA 取对象失败 hr=0x{hr:X} at=({pt.X},{pt.Y})");
                    return -1;
                }
                var vtbl = Marshal.ReadIntPtr(pacc);
                var getRole = Marshal.GetDelegateForFunctionPointer<NativeMethods.GetAccRoleFn>(
                    Marshal.ReadIntPtr(vtbl, 13 * IntPtr.Size));
                int rhr = getRole(pacc, ref child, out var roleVar);
                if (rhr != 0)
                {
                    App.Log($"[快收] MSAA 取角色失败 hr=0x{rhr:X}");
                    return -1;
                }
                return (int)roleVar.llVal;
            }
            catch (Exception ex)
            {
                App.Log($"[快收] MSAA 判定异常：{ex.Message}");
                return -1;
            }
            finally
            {
                if (pacc != IntPtr.Zero)
                {
                    try
                    {
                        var rel = Marshal.GetDelegateForFunctionPointer<NativeMethods.ReleaseComFn>(
                            Marshal.ReadIntPtr(Marshal.ReadIntPtr(pacc), 2 * IntPtr.Size));
                        rel(pacc);
                    }
                    catch { }
                }
            }
        }

        // ---------- 资源管理器空白 ----------
        // Win10/11 的文件区是 DirectUIHWND，没有 LVM_HITTEST 可用。
        // 用 UI Automation 从鼠标点向上找：
        //   - 命中列表项/树/表头/滚动条/输入控件等 → 不是空白；
        //   - 只要祖先链进入文件列表（List/DataGrid/DirectUIHWND/UIItemsView）且没有命中项 → 是空白。
        // 原实现只认 List/DataGrid，并且遇到 Group 就提前判成“非空白”，
        // 导致列表右侧/分组视图里的真正空白处反而弹不出来。Group 现在不再拦截。
        //
        // 【Win11 顶部 chrome 误判根因（2026-12-11 实测）】
        // 曾经为兼容“Win11 24H2 文件区换成 WinUI 容器”把类名含 DesktopChildSiteBridge 的祖先也算文件区，
        // 结果地址栏/命令栏/标签栏被一起放行：它们正是宿主在 Microsoft.UI.Content.DesktopChildSiteBridge 里，
        // 而 UIA 对这块只暴露一个【裸 Pane】（内部 ToolBar/Edit 一个都不出现），
        // 于是“没命中任何排除控件 + inFileView=true” → 地址栏、菜单栏双击也弹快收。
        // probe 实测：命令栏(-700,380..460) → Pane#DesktopChildSiteBridge；文件区(-900,800) → List#UIItemsView。
        // 修正：bridge 本身【不再】算文件区，只认真正的视图容器（List/DataGrid/Table 或 UIItemsView 等自身类名）；
        // bridge 内若确实拿不到明细，用 MSAA 命中角色兜底（文件区空白=LIST(33)，chrome=CLIENT(10)）。
        private static bool IsExplorerBlank(NativeMethods.POINT pt)
        {
            try
            {
                var el = AutomationElement.FromPoint(new System.Windows.Point(pt.X, pt.Y));
                var walker = TreeWalker.ControlViewWalker;
                bool inFileView = false;
                bool sawWinUiBridge = false;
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
                        // 只认视图容器【自身】的类名。DirectUIHWND/DUIViewWnd 是 Win10 老结构，
                        // UIItemsView/DUIListView 是 Win11 文件区；bridge 单独标记，不当作文件区。
                        if (cls.Contains("DirectUIHWND", StringComparison.OrdinalIgnoreCase)
                            || cls.Contains("DUIViewWnd", StringComparison.OrdinalIgnoreCase)
                            || cls.Contains("UIItemsView", StringComparison.OrdinalIgnoreCase)
                            || cls.Contains("DUIListView", StringComparison.OrdinalIgnoreCase)
                            || cls.Contains("ItemsView", StringComparison.OrdinalIgnoreCase))
                            inFileView = true;
                        else if (cls.Contains("DesktopChildSiteBridge", StringComparison.OrdinalIgnoreCase))
                            sawWinUiBridge = true;
                    }
                    catch { }

                    var parent = walker.GetParent(el);
                    if (parent == null || parent == el) break;
                    el = parent;
                }

                // WinUI 岛屿兜底：bridge 内偶尔拿不到明细（只有裸 Pane）。
                // 此时让 MSAA 命中角色做最终裁判——真正文件区空白给 LIST(33)，命令栏/地址栏给 CLIENT(10)。
                if (!inFileView && sawWinUiBridge)
                {
                    int role = MsaaRoleAt(pt);
                    inFileView = role == NativeMethods.ROLE_SYSTEM_LIST;
                    App.Log($"[快收] 资源管理器 bridge 兜底 role={role} inFileView={inFileView} at=({pt.X},{pt.Y}) 链={string.Join(">", chainLog)}");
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
                // 【不能自动关】WPF 消息泵下 WinForms 的 ModalMenuFilter 不工作：菜单弹出约 1 秒后
                // 过滤器误判"焦点丢失"把菜单关掉（用户纯等待就看到菜单自己消失）。
                // 生命周期改由本类自己的全局鼠标钩子（点菜单外关闭）+ 全局键盘钩子（ESC）管理。
                AutoClose = false,
                ImageScalingSize = new Drawing.Size(16, 16),
                RenderMode = WinForms.ToolStripRenderMode.System
            };
            menu.Closed += (_, _) =>
            {
                _openMenus.Remove(menu);
                if (ReferenceEquals(_menu, menu)) _menu = null;
                // 菜单关闭：广播恢复围栏桌面 owner（快收期间临时摘除，见 HandleLeftDown）。
                App.NotifyFavoritesOwnerRestore();
                // 菜单窗口关闭：释放层级守卫的子类化，避免句柄复用后消息串味。
                _topGuard?.ReleaseHandle();
                _topGuard = null;
            };

            // 分割线项 Path 为空但要在菜单里渲染成横线，因此不过滤它；只过滤掉既无路径又非分割线的空项。
            var favorites = App.Config.FavoriteFolders
                .Where(f => f.IsSeparator || !string.IsNullOrWhiteSpace(f.Path))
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
                    if (fav.IsSeparator)
                    {
                        menu.Items.Add(new WinForms.ToolStripSeparator());
                        continue;
                    }

                    string path = fav.Path;
                    // 文件夹看目录，快捷方式看 .lnk 自身或解析出的目标是否还在。
                    bool exists = Directory.Exists(path) || File.Exists(path)
                        || (!string.IsNullOrEmpty(fav.TargetPath)
                            && (File.Exists(fav.TargetPath) || Directory.Exists(fav.TargetPath)));
                    string name = string.IsNullOrWhiteSpace(fav.Name) ? FriendlyName(path) : fav.Name!;
                    var item = new WinForms.ToolStripMenuItem(exists ? name : name + "（不存在）")
                    {
                        Image = GetFavoriteMenuImage(fav),
                        ToolTipText = path
                    };
                    item.Click += (_, _) =>
                    {
                        // 复用围栏那套：文件夹照开，.lnk 解析目标直达（带参数/工作目录/UAC），失效回退 Shell。
                        if (exists) Fangcun.Xichuang.ShellOpen.Open(path);
                        else App.Notify($"路径不存在：{path}");
                        // AutoClose=false 后菜单不再自动关，点选后显式关（含恢复 owner）。
                        CloseMenu();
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
            // 关键：先建句柄 + 挂层级守卫，再 Show。守卫拦截 Show() 内部所有 SetWindowPos，
            // 把 insertAfter 强制成 HWND_TOPMOST —— 菜单从第一帧起就在最前面，
            // 不再有"先以普通层级出现、再被事后提上来"的两段式观感。
            // 单纯 Show 前后调 SetWindowPos 挡不住 WinForms 内部的层级改写（已验证无效）。
            _topGuard?.ReleaseHandle();
            _topGuard = new TopMostGuard();
            _topGuard.AssignHandle(menu.Handle);
            EnsureMenuTopMost(menu.Handle);
            menu.Show(new Drawing.Point(pt.X, pt.Y));

            // 【跨屏定位修正】WinForms ContextMenuStrip.Show(Point) 在混合 DPI 多屏下
            // 会把传入点再做一次 DPI 换算（副屏物理坐标是负数，换算后菜单偏右上）。
            // pt 已换成 GetCursorPos 的屏幕物理像素（钩子 pt 在 150% 副屏只有它的 2/3）。
            // 显示后用 Win32 SetWindowPos 按物理像素钉回双击点，绕开 WinForms 换算；
            // 不读取也不硬编码任何分辨率/缩放。夹取范围取“该点所在屏”的工作区。
            PlaceMenuAtPhysicalPoint(menu, pt);
        }

        // 把已显示的菜单左上角钉到鼠标双击的物理像素点，并限制在该点所在屏工作区内。
        // 工作区来源 = Win32 MonitorFromPoint/GetMonitorInfo（物理像素），**不用** WinForms Screen：
        // Screen 的矩形随进程 DPI 感知模式变化（曾实测副屏被 ×1.5 报成 2880x1548），
        // 与 SetWindowPos 的物理像素不同系，正是“菜单跑到左下方”的元凶之一。
        //
        // 关键：ContextMenuStrip 在 Show() 返回后，还会在自己的布局/可见性消息里
        // 二次定位（图标异步加载导致尺寸变化尤甚），把立即钉的位置覆盖回 DPI 换算值。
        // 所以这里即时钉一次，再按 Input / Background / 延迟 250ms 补钉三次收尾；
        // 每次都读回实际矩形记录，日志能一眼看出“目标 vs 实际”是否被覆盖。
        private static void PlaceMenuAtPhysicalPoint(WinForms.ContextMenuStrip menu, NativeMethods.POINT pt)
        {
            try
            {
                IntPtr h = menu.Handle;
                if (h == IntPtr.Zero) return;
                // 先钉进 topmost 带：钩子里异步弹出的无主菜单，Show() 后可能被非最小化窗口压住。
                EnsureMenuTopMost(h);
                if (!NativeMethods.GetWindowRect(h, out var r)) return;
                int w = r.Right - r.Left, ht = r.Bottom - r.Top;
                if (w <= 0 || ht <= 0) return;

                // 该点所在屏的工作区（物理像素）。取不到则退化为整块虚拟屏，仍不夹到屏外。
                bool hasArea = NativeMethods.TryGetWorkArea(pt, out var wa);
                if (!hasArea)
                {
                    wa = new NativeMethods.RECT
                    {
                        Left = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN),
                        Top = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN),
                        Right = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN) + NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN),
                        Bottom = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN) + NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN)
                    };
                }

                int x = pt.X, y = pt.Y;
                // 靠近右边/下边时翻到点的另一侧，行为与系统右键菜单一致；再夹进工作区防溢出。
                if (x + w > wa.Right) x = pt.X - w;
                if (y + ht > wa.Bottom) y = pt.Y - ht;
                x = Math.Max(wa.Left, Math.Min(x, wa.Right - w));
                y = Math.Max(wa.Top, Math.Min(y, wa.Bottom - ht));

                App.Log($"[快收] 菜单定位 点=({pt.X},{pt.Y}) 目标=({x},{y}) 工作区=({wa.Left},{wa.Top},{wa.Right},{wa.Bottom}) 尺寸={w}x{ht} 菜单DPI={NativeMethods.GetDpiForWindow(h)}");
                PinMenu(h, x, y, "即时");

                var app = System.Windows.Application.Current;
                if (app != null)
                {
                    app.Dispatcher.BeginInvoke(new Action(() => PinMenuIfVisible(menu, x, y, "输入级")),
                        DispatcherPriority.Input);
                    app.Dispatcher.BeginInvoke(new Action(() => PinMenuIfVisible(menu, x, y, "后台级")),
                        DispatcherPriority.Background);
                    // 图标异步加载完成后 WinForms 还会重定位一次，250ms 后补最后一钉。
                    _ = PinMenuAfterDelayAsync(menu, x, y, 250);
                }
            }
            catch (Exception ex) { App.Log($"[快收] 菜单定位修正失败：{ex.Message}"); }
        }

        private static void PinMenuIfVisible(WinForms.ContextMenuStrip menu, int x, int y, string stage)
        {
            try
            {
                if (menu.IsDisposed || !menu.Visible) return;
                PinMenu(menu.Handle, x, y, stage);   // PinMenu 内部每次都会重申 topmost
            }
            catch { }
        }

        private static async Task PinMenuAfterDelayAsync(WinForms.ContextMenuStrip menu, int x, int y, int ms)
        {
            try
            {
                await Task.Delay(ms).ConfigureAwait(true);
                var app = System.Windows.Application.Current;
                if (app == null) return;
                await app.Dispatcher.InvokeAsync(() => PinMenuIfVisible(menu, x, y, "延迟级"));
            }
            catch { }
        }

        // 钉一次并读回实际矩形（读回值才是真正显示位置，之前误把目标值当实际值记进日志）。
        private static void PinMenu(IntPtr h, int x, int y, string stage)
        {
            try
            {
                if (h == IntPtr.Zero || !NativeMethods.GetWindowRect(h, out var before)) return;
                if (before.Left != x || before.Top != y)
                {
                    // 用 HWND_TOPMOST 而非 NOZORDER：每次补钉位置时一并重申 topmost，
                    // 防 WinForms 图标异步加载/重布局把菜单层级改回普通带。
                    NativeMethods.SetWindowPos(h, NativeMethods.HWND_TOPMOST, x, y, 0, 0,
                        NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
                }
                else
                {
                    EnsureMenuTopMost(h);
                }
                NativeMethods.GetWindowRect(h, out var after);
                App.Log($"[快收] 菜单定位[{stage}] 目标=({x},{y}) 钉前=({before.Left},{before.Top}) 实际=({after.Left},{after.Top}) 置顶=1");
            }
            catch (Exception ex) { App.Log($"[快收] 菜单定位[{stage}]失败：{ex.Message}"); }
        }

        // 把菜单钉进 topmost 带（不移动/不改大小/不激活）。
        // 快收菜单在全局钩子里异步弹出、无 owner，Show() 后抢不到前台；
        // 不显式置顶就会被当前非最小化窗口盖住。菜单是瞬时窗口，关闭即销毁，无需还原层级。
        private static void EnsureMenuTopMost(IntPtr h)
        {
            try
            {
                if (h == IntPtr.Zero) return;
                NativeMethods.SetWindowPos(h, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }
            catch { }
        }

        // 快收菜单图标：自定义图标 → 快捷方式目标图标（无小箭头）→ 路径默认图标；缓存为 16px 位图
        private static Drawing.Bitmap? GetFavoriteMenuImage(FavoriteFolder fav)
        {
            string key = fav.Path + "|" + (fav.IconPath ?? "") + "|" + fav.IconIndex + "|" + (fav.TargetPath ?? "");
            lock (_iconCache)
            {
                if (_iconCache.TryGetValue(key, out var cached)) return cached;
            }

            Drawing.Bitmap? bmp = null;
            if (!string.IsNullOrEmpty(fav.IconPath))
                bmp = IconService.GetBitmap(fav.IconPath!, Math.Max(0, fav.IconIndex), small: true);
            // 快捷方式优先取解析出的目标图标（无小箭头），跟围栏 / 设置窗一致。
            string iconSource = !string.IsNullOrEmpty(fav.TargetPath)
                    && (File.Exists(fav.TargetPath) || Directory.Exists(fav.TargetPath))
                ? fav.TargetPath!
                : fav.Path;
            bmp ??= IconService.GetBitmap(iconSource, -1, small: true);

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
                // 经 explorer.exe 转发，避免目标程序成为本进程的子进程
                string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                string arg = path.EndsWith("\\") ? path + "\\" : path;
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(explorer, $"\"{arg}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                App.Notify($"打开失败：{ex.Message}");
            }
        }

        // 全局键盘钩子 ESC 走这里：仅菜单确实打开时才关，避免清掉正常的双击候选状态。
        internal static void CloseMenuFromEscape()
        {
            if (_menu != null || _openMenus.Count > 0) CloseMenu();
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
        }
    }
}
