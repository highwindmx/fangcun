using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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
    /// WH_MOUSE_LL 能拿到两次左键按下，再配合 LVM_HITTEST / UI Automation 判断是否落在空白处。
    /// 钩子里只做轻量判定，菜单一律异步弹出，绝不能在钩子回调里跑消息循环。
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
        private static Drawing.Image? _trashIcon;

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
                        if (!IsPointInOpenMenu(hs.pt)) ScheduleCloseMenu();
                        ResetDoubleClick();
                    }
                    else if (msg == NativeMethods.WM_LBUTTONDOWN)
                    {
                        if (AnyModifierDown())
                        {
                            ResetDoubleClick();
                        }
                        else
                        {
                            ulong now = NativeMethods.GetTickCount64();
                            int cx = Math.Max(2, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXDOUBLECLK));
                            int cy = Math.Max(2, NativeMethods.GetSystemMetrics(NativeMethods.SM_CYDOUBLECLK));
                            bool inTime = _lastDownTick != 0 && now - _lastDownTick <= NativeMethods.GetDoubleClickTime();
                            bool inRect = Math.Abs(hs.pt.X - _lastDownPoint.X) <= cx
                                       && Math.Abs(hs.pt.Y - _lastDownPoint.Y) <= cy;

                            if (_doubleCandidate)          // 第三次按下：重新开始，避免三击误触
                            {
                                ResetDoubleClick();
                                _lastDownTick = now;
                                _lastDownPoint = hs.pt;
                            }
                            else if (inTime && inRect)
                            {
                                _doubleCandidate = true;   // 等第二次抬起再弹，避免菜单吃到这次抬起
                                _doublePoint = hs.pt;
                                _lastDownTick = 0;
                            }
                            else
                            {
                                _lastDownTick = now;
                                _lastDownPoint = hs.pt;
                            }
                        }
                    }
                    else
                    {
                        ResetDoubleClick();   // 菜单未开时的右键：清掉双击候选
                    }
                }
                else if (msg == NativeMethods.WM_LBUTTONUP && _menu == null && _doubleCandidate)
                {
                    var pt = _doublePoint;
                    ResetDoubleClick();
                    ScheduleShow(pt);
                }
            }
            return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        private static void ScheduleShow(NativeMethods.POINT pt)
        {
            var app = System.Windows.Application.Current;
            if (app == null || App.IsShuttingDown) return;
            app.Dispatcher.BeginInvoke(new Action(() =>
            {
                try { ShowMenuAt(pt); }
                catch (Exception ex) { App.Log($"收藏夹菜单异常：{ex}"); }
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

        private static void ScheduleCloseMenu()
        {
            var app = System.Windows.Application.Current;
            if (app == null) { CloseMenu(); return; }
            app.Dispatcher.BeginInvoke(new Action(CloseMenu), DispatcherPriority.Background);
        }

        private static void ShowMenuAt(NativeMethods.POINT pt)
        {
            if (!_enabled || App.IsShuttingDown) return;
            if (App.IsPointOverVisibleFence(pt.X, pt.Y)) return;   // 点在围栏上不算桌面空白

            IntPtr under = NativeMethods.WindowFromPoint(pt);
            if (under == IntPtr.Zero) return;
            IntPtr root = NativeMethods.GetAncestor(under, NativeMethods.GA_ROOT);
            if (root == IntPtr.Zero) root = under;
            string cls = ClassName(root);

            string? explorerFolder = null;
            if (cls == "Progman" || cls == "WorkerW")
            {
                if (!IsDesktopBlank(pt)) return;
            }
            else if (cls == "CabinetWClass" || cls == "ExploreWClass")
            {
                if (!IsExplorerBlank(pt)) return;
                explorerFolder = GetExplorerFolder(root);
            }
            else
            {
                return;
            }

            ShowMenu(pt, explorerFolder);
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
        private static bool IsDesktopBlank(NativeMethods.POINT screenPt)
        {
            IntPtr lv = FindDesktopListView();
            if (lv == IntPtr.Zero) return false;
            if (!NativeMethods.GetWindowRect(lv, out var r)) return false;
            if (screenPt.X < r.Left || screenPt.X >= r.Right || screenPt.Y < r.Top || screenPt.Y >= r.Bottom)
                return false;

            var pt = new NativeMethods.POINT { X = screenPt.X, Y = screenPt.Y };
            if (!NativeMethods.ScreenToClient(lv, ref pt)) return false;
            var hit = new NativeMethods.LVHITTESTINFO { pt = pt };
            NativeMethods.SendMessage(lv, NativeMethods.LVM_HITTEST, IntPtr.Zero, ref hit);
            return hit.iItem < 0;
        }

        private static IntPtr FindDesktopListView()
        {
            var progman = NativeMethods.FindWindow("Progman", null);
            var defView = IntPtr.Zero;
            if (progman != IntPtr.Zero)
                defView = NativeMethods.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView == IntPtr.Zero)
            {
                IntPtr after = IntPtr.Zero;
                while ((after = NativeMethods.FindWindowEx(IntPtr.Zero, after, "WorkerW", null)) != IntPtr.Zero)
                {
                    var dv = NativeMethods.FindWindowEx(after, IntPtr.Zero, "SHELLDLL_DefView", null);
                    if (dv != IntPtr.Zero) { defView = dv; break; }
                }
            }
            return defView == IntPtr.Zero
                ? IntPtr.Zero
                : NativeMethods.FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
        }

        // ---------- 资源管理器空白 ----------
        // Win10/11 的文件区是 DirectUIHWND，没有 LVM_HITTEST 可用。
        // 用 UI Automation 从鼠标点向上找：命中列表项/树/表头/滚动条 → 不是空白；
        // 命中 List/DataGrid → 是文件区空白。任何不确定情况一律不弹，避免在条目上误触。
        private static bool IsExplorerBlank(NativeMethods.POINT pt)
        {
            try
            {
                var el = AutomationElement.FromPoint(new System.Windows.Point(pt.X, pt.Y));
                var walker = TreeWalker.ControlViewWalker;
                for (int depth = 0; el != null && depth < 12; depth++)
                {
                    var ct = el.Current.ControlType;
                    if (ct.Equals(ControlType.ListItem) || ct.Equals(ControlType.DataItem)
                        || ct.Equals(ControlType.TreeItem) || ct.Equals(ControlType.Tree)
                        || ct.Equals(ControlType.Group)
                        || ct.Equals(ControlType.Header) || ct.Equals(ControlType.HeaderItem)
                        || ct.Equals(ControlType.ScrollBar) || ct.Equals(ControlType.Thumb)
                        || ct.Equals(ControlType.Edit) || ct.Equals(ControlType.Button)
                        || ct.Equals(ControlType.ToolBar) || ct.Equals(ControlType.MenuBar)
                        || ct.Equals(ControlType.StatusBar))
                        return false;
                    if (ct.Equals(ControlType.List) || ct.Equals(ControlType.DataGrid)) return true;
                    var parent = walker.GetParent(el);
                    if (parent == null || parent == el) break;
                    el = parent;
                }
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
        private static void ShowMenu(NativeMethods.POINT pt, string? explorerFolder)
        {
            CloseMenu();
            var menu = new WinForms.ContextMenuStrip
            {
                ShowImageMargin = false,
                ShowCheckMargin = false,
                ShowItemToolTips = true,
                AutoClose = true,
                RenderMode = WinForms.ToolStripRenderMode.System
            };
            menu.Closed += (_, _) =>
            {
                _openMenus.Remove(menu);
                if (ReferenceEquals(_menu, menu)) _menu = null;
            };

            var favorites = App.Config.FavoriteFolders
                .Where(f => !string.IsNullOrWhiteSpace(f.Path))
                .ToList();

            if (favorites.Count == 0)
            {
                menu.Items.Add(new WinForms.ToolStripMenuItem("暂无收藏") { Enabled = false });
            }
            else
            {
                foreach (var fav in favorites)
                {
                    string path = fav.Path;
                    bool exists = Directory.Exists(path);
                    string name = string.IsNullOrWhiteSpace(fav.Name) ? FriendlyName(path) : fav.Name!;
                    var trash = GetTrashIcon();
                    var item = new FavoriteMenuItem(exists ? name : name + "（不存在）", trash)
                    {
                        ToolTipText = path
                    };
                    item.Click += (_, _) =>
                    {
                        if (Directory.Exists(path)) OpenFolder(path);
                        else App.Notify($"文件夹不存在：{path}");
                    };
                    if (trash != null)
                    {
                        item.RemoveClicked += (_, _) => RemoveFavorite(path);
                    }
                    else
                    {
                        // 极端情况下拿不到系统图标：退回文字子菜单，保证仍能移除
                        var remove = new WinForms.ToolStripMenuItem("移出收藏");
                        remove.Click += (_, _) => RemoveFavorite(path);
                        item.DropDownItems.Add(remove);
                    }
                    menu.Items.Add(item);
                }
            }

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
        }

        // 每个收藏项一行：左边文件夹名，右边一个垃圾篓图标；点名称打开，点垃圾篓移出收藏。
        // 不用子菜单，避免多出一列图标边距/箭头把行撑宽。
        private sealed class FavoriteMenuItem : WinForms.ToolStripMenuItem
        {
            private const int TrashWidth = 22;
            private const int TrashSize = 16;
            private readonly Drawing.Image? _trash;
            private bool _suppressClick;

            public event EventHandler? RemoveClicked;

            public FavoriteMenuItem(string text, Drawing.Image? trash) : base(text)
            {
                _trash = trash;
            }

            private Drawing.Rectangle TrashRect()
                => new Drawing.Rectangle(
                    Width - TrashWidth + (TrashWidth - TrashSize) / 2,
                    (Height - TrashSize) / 2,
                    TrashSize, TrashSize);

            protected override void OnPaint(WinForms.PaintEventArgs e)
            {
                base.OnPaint(e);
                if (_trash == null) return;
                // 没有 Padding：菜单项宽度就是菜单宽度，图标画在右边缘内侧。
                // 先用背景色盖住右侧 22px 内可能延伸过来的文字，再画回收站图标。
                using (var brush = new Drawing.SolidBrush(Selected ? Drawing.SystemColors.Highlight : Drawing.SystemColors.Menu))
                    e.Graphics.FillRectangle(brush, Width - TrashWidth, 0, TrashWidth, Height);
                e.Graphics.DrawImage(_trash, TrashRect());
            }

            protected override void OnMouseDown(WinForms.MouseEventArgs e)
            {
                _suppressClick = false;
                base.OnMouseDown(e);
            }

            protected override void OnMouseUp(WinForms.MouseEventArgs e)
            {
                if (_trash != null && e.Button == WinForms.MouseButtons.Left && e.X >= Width - TrashWidth)
                {
                    _suppressClick = true;
                    RemoveClicked?.Invoke(this, EventArgs.Empty);
                    return;
                }
                base.OnMouseUp(e);
            }

            protected override void OnClick(EventArgs e)
            {
                if (_suppressClick)
                {
                    _suppressClick = false;
                    return;
                }
                base.OnClick(e);
            }
        }

        // 系统回收站小图标：给“移出收藏”当图标用，避免再引入图标资源文件
        private static Drawing.Image? GetTrashIcon()
        {
            if (_trashIcon != null) return _trashIcon;
            try
            {
                var info = new NativeMethods.SHSTOCKICONINFO
                {
                    cbSize = (uint)Marshal.SizeOf<NativeMethods.SHSTOCKICONINFO>(),
                    szPath = ""
                };
                int hr = NativeMethods.SHGetStockIconInfo(NativeMethods.SIID_RECYCLER,
                    NativeMethods.SHGSI_ICON | NativeMethods.SHGSI_SMALLICON, ref info);
                if (hr != 0 || info.hIcon == IntPtr.Zero) return null;
                try
                {
                    using var icon = Drawing.Icon.FromHandle(info.hIcon);
                    _trashIcon = icon.ToBitmap();
                    return _trashIcon;
                }
                finally
                {
                    NativeMethods.DestroyIcon(info.hIcon);
                }
            }
            catch { return null; }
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

        private static void RemoveFavorite(string path)
        {
            int removed = App.Config.FavoriteFolders.RemoveAll(f =>
                string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                App.Save();
                App.Log($"收藏夹移除：{path}");
                App.Notify($"已移出收藏：{FriendlyName(path)}");
            }
            CloseMenu();
        }

        private static string FriendlyName(string path)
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
