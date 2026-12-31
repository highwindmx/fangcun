// 迁移版围栏"视觉+交互"承载：自绘分层桌面子窗（WS_CHILD|WS_EX_LAYERED 挂 SHELLDLL_DefView）。
// 圆角玻璃靠 WPF 离屏视觉树渲染成每像素 alpha 位图；Win+D 免疫靠"非顶层子窗"；
// 鼠标命中靠提序到 DefView 兄弟窗顶 + 手动坐标分派（HitTest），不依赖 UIA。
// 本类只负责一个 Fence；生命周期与显隐由 AppLayered 统一管理。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using C = System.Windows.Controls;
using L = Fangcun.LayeredNative;

namespace Fangcun
{
    internal sealed class FenceSurface : IDisposable
    {
        readonly Fence _fence;
        IntPtr _hwnd, _hdcScreen, _memDC, _hbmp, _hOldBmp, _bits;
        IntPtr _defView, _listView;                // 桌面宿主与图标列表（z 序巡检用）
        readonly LayeredDropTarget _drop;
        int _w, _h, _expandedH;                    // 当前宽/高、展开态高度（全是 DIP；Win32 边界处再乘 _scale）
        double _scale = 1.0;                       // 本围栏所在屏的缩放比（96 DPI = 1.0）
        const int MinW = 160, MinH = 80, MaxW = 1600, MaxH = 1600, CollapsedH = 40;

        // DIP ↔ 物理像素（Win32 全部是物理像素；配置与 WPF 是 DIP）
        int Px(double dip) => (int)Math.Round(dip * _scale);
        double Dip(int px) => _scale > 0 ? px / _scale : px;

        FenceSurfaceVisual? _visual;
        readonly List<FenceItem> _visible = new();
        int _truncated;                // 未完整显示的条目数（右下角角标显示的数字）
        bool _closed, _dragOver, _dropRegistered;
        bool _dragging, _resizing, _reordering, _pressBadge;
        L.POINT _dragCur, _dragWin;   // _dragWin 存父相对坐标
        int _winX, _winY;             // 当前父相对坐标
        int _resizeW, _resizeH;
        int _anchorIndex = -1;        // Shift 区间选择锚点
        FenceItem? _pressItem;        // 按下中的条目（区分点击选择 / 拖动重排）
        L.POINT _pressPt;
        FenceItem? _hoverItem;        // 悬停条目（ToolTip）
        double _scrollY;              // 滚动偏移（放在 Surface 侧，避免 Refresh 重建 visual 后归零）
        int _lastInsert = -2;         // 上一次插入点（避免每帧重建视觉树）
        DateTime _badgeClickAt = DateTime.MinValue;   // 角标点击时刻（抑制紧随其后的双击）
        readonly DispatcherTimer _tipTimer;

        // 【关键】窗口类只注册一次，类的 wndproc 是全局唯一的：若每个实例各自注册同名类，
        // 只有第一次的 wndproc 生效 —— 所有围栏的鼠标消息都会落到"第一个围栏"的处理函数里，
        // 用它自己的尺寸/几何去判定，表现为"菜单点不动、拖不了、缩放不动"。
        // 因此统一走静态 wndproc + HWND 路由表，消息按窗口分派给正确的 FenceSurface。
        static readonly Dictionary<IntPtr, FenceSurface> _byHwnd = new();
        static readonly L.WndProc _classProc = ClassWndProc;
        static bool _classRegistered;

        static IntPtr ClassWndProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp)
        {
            FenceSurface? s;
            lock (_byHwnd) _byHwnd.TryGetValue(hwnd, out s);
            return s != null ? s.WndProc(hwnd, msg, wp, lp) : L.DefWindowProc(hwnd, msg, wp, lp);
        }

        public Fence Fence => _fence;
        public IntPtr Hwnd => _hwnd;
        public bool IsVisible => _hwnd != IntPtr.Zero && NativeMethods.IsWindowVisible(_hwnd);

        public FenceSurface(Fence fence)
        {
            _fence = fence;
            _drop = new LayeredDropTarget(OnDropPaths, OnDragHover);
            _w = Clamp((int)Math.Round(fence.Width > 0 ? fence.Width : 320), MinW, MaxW);
            _expandedH = Clamp((int)Math.Round(fence.ExpandedHeight > 0 ? fence.ExpandedHeight : 300), MinH, MaxH);
            _h = fence.Collapsed ? CollapsedH : _expandedH;

            _tipTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(350), DispatcherPriority.Background, OnTipTick,
                System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher);
            _tipTimer.Stop();

            _fence.Items.CollectionChanged += (_, _) => Refresh();
            _fence.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(Fence.Title) or nameof(Fence.Collapsed) or nameof(Fence.Overflow))
                {
                    if (e.PropertyName == nameof(Fence.Collapsed)) ApplySize();
                    Refresh();
                }
            };
            _fence.Style.PropertyChanged += (_, _) => Refresh();
        }

        static int Clamp(int v, int lo, int hi) => Math.Max(lo, Math.Min(hi, v));

        // ---------- 可见条目 ----------
        // 省略模式：只渲染放得下的前 cap 个，剩余数量交给右下角角标（不再插"…"占位格 ——
        // 占位格本身也占一格，会少显示一个真实条目，且旧版 WPF 实现就是纯计数角标）。
        // 滚动模式：全部渲染、靠平移 + 裁剪显示，角标显示"当前视口看不到的数量"。
        void ComputeVisible()
        {
            _visible.Clear();
            _truncated = 0;
            var items = _fence.Items;
            if (_fence.Collapsed || _h <= 42) return;   // 折叠态窗口只有标题条，不渲染条目

            var st = _fence.Style;
            int cols = SurfaceMetrics.Cols(st, _w);
            int rows = SurfaceMetrics.Rows(st, _h);
            int cap = Math.Max(1, cols * rows);

            if (_fence.Overflow == OverflowMode.Ellipsis)
            {
                for (int i = 0; i < items.Count && i < cap; i++) _visible.Add(items[i]);
                _truncated = Math.Max(0, items.Count - cap);
            }
            else
            {
                foreach (var it in items) _visible.Add(it);
                // 滚动偏移已滚出视口的行 + 视口装不下的部分
                double cellH = Math.Max(1, SurfaceMetrics.CellH(st));
                int firstRow = Math.Max(0, (int)Math.Floor(_scrollY / cellH));
                int shown = cols * rows;
                _truncated = Math.Max(0, items.Count - (firstRow * cols + shown));
            }
        }

        // ---------- 建窗 ----------
        // x/y 是【物理像素】的父窗口(DefView)相对坐标；scale 是本围栏所在屏的缩放比。
        public bool Create(IntPtr defView, int x, int y, double scale)
        {
            _scale = scale > 0 ? scale : 1.0;
            IntPtr inst = L.GetModuleHandle(null);
            if (!_classRegistered)
            {
                var wc = new L.WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf<L.WNDCLASSEX>(),
                    style = L.CS_DBLCLKS,
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_classProc),
                    hInstance = inst,
                    lpszClassName = "FangcunLayeredFence",
                };
                try { _classRegistered = L.RegisterClassEx(ref wc) != 0; } catch { }
                // 类已存在（同进程二次启动/热重载）也算可用
                if (!_classRegistered) _classRegistered = true;
            }
            _hwnd = L.CreateWindowEx(
                L.WS_EX_LAYERED | L.WS_EX_NOACTIVATE | L.WS_EX_TOOLWINDOW,
                "FangcunLayeredFence", _fence.Title, L.WS_CHILD | L.WS_VISIBLE,
                x, y, Px(_w), Px(_h), defView, IntPtr.Zero, inst, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) { AppLayered.Log($"[Surface] 建窗失败 '{_fence.Title}' err={Marshal.GetLastWin32Error()}"); return false; }
            lock (_byHwnd) _byHwnd[_hwnd] = this;
            _winX = x; _winY = y;
            _defView = defView;
            _listView = L.FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
            BumpZ();
            _hdcScreen = NativeMethods.GetDC(IntPtr.Zero);
            _memDC = NativeMethods.CreateCompatibleDC(_hdcScreen);
            EnsureDib();
            int hr = L.RegisterDragDrop(_hwnd, _drop);
            _dropRegistered = hr == 0;
            if (!_dropRegistered) L.DragAcceptFiles(_hwnd, true);
            Refresh();
            NativeMethods.GetWindowRect(_hwnd, out var rc);
            AppLayered.Log($"[Surface] 建成 '{_fence.Title}' hwnd=0x{_hwnd.ToInt64():X} dpi×{_scale:0.##} " +
                           $"dip {_w}x{_h} → 物理 {Px(_w)}x{Px(_h)} @({rc.Left},{rc.Top})");
            return true;
        }

        void EnsureDib()
        {
            int pw = Px(_w), ph = Px(_h);
            if (_hbmp != IntPtr.Zero)
            {
                NativeMethods.SelectObject(_memDC, _hOldBmp);
                NativeMethods.DeleteObject(_hbmp);
                _hbmp = IntPtr.Zero;
            }
            var bi = new NativeMethods.BITMAPINFO();
            bi.bmiHeader.biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
            bi.bmiHeader.biWidth = pw;
            bi.bmiHeader.biHeight = -ph;
            bi.bmiHeader.biPlanes = 1;
            bi.bmiHeader.biBitCount = 32;
            bi.bmiHeader.biCompression = 0;
            _hbmp = NativeMethods.CreateDIBSection(_hdcScreen, ref bi, 0, out _bits, IntPtr.Zero, 0);
            _hOldBmp = NativeMethods.SelectObject(_memDC, _hbmp);
        }

        public void Refresh()
        {
            if (_closed || _hwnd == IntPtr.Zero || _bits == IntPtr.Zero) return;
            ComputeVisible();
            // 注意：交互状态必须进构造函数。早期用对象初始化器在构造后赋值，Build() 早已按默认值
            // 建完树 → 拖入高亮 / 重排插入线 / 悬停高亮 / 滚动偏移全部静默失效。
            var state = new SurfaceState(
                DragOver: _dragOver,
                InsertIndex: _reordering ? _lastInsert : -1,
                InsertInList: SurfaceMetrics.IsList(_fence.Style),
                Truncated: _truncated,
                HoverIndex: _hoverItem == null ? null : _visible.IndexOf(_hoverItem),
                ScrollY: _scrollY);
            _visual = new FenceSurfaceVisual(_fence, _w, _h, _visible, state, _scale);
            RenderPush();
        }

        void RenderPush()
        {
            if (_visual == null || _bits == IntPtr.Zero) return;
            int pw = Px(_w), ph = Px(_h);
            var rtb = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(_visual.Root);
            var buf = new byte[pw * 4 * ph];
            rtb.CopyPixels(buf, pw * 4, 0);
            Marshal.Copy(buf, 0, _bits, buf.Length);
            var blend = new NativeMethods.BLENDFUNCTION
            {
                BlendOp = NativeMethods.AC_SRC_OVER, BlendFlags = 0,
                SourceConstantAlpha = 255, AlphaFormat = NativeMethods.AC_SRC_ALPHA
            };
            var size = new NativeMethods.SIZE { cx = pw, cy = ph };
            var src = new NativeMethods.POINT { X = 0, Y = 0 };
            // pptDst 必须给 NULL：分层子窗一旦收到具体位置点，系统会把窗口挪到父窗口 (0,0)，
            // 症状就是所有围栏叠在桌面左上角，且每次重绘/拖动都被拉回去。
            NativeMethods.UpdateLayeredWindowKeepPos(_hwnd, _hdcScreen, IntPtr.Zero, ref size, _memDC, ref src, 0, ref blend, NativeMethods.ULW_ALPHA);
            DumpRender(rtb);
        }

        // 调试：设 FANGCUN_RENDER_DUMP=<目录> 时把每帧离屏位图存 PNG（围栏常被别的窗口挡住，
        // 截屏看不到真实渲染；也用来核对插入线/角标这类只存在于离屏树里的元素）。
        static string? _dumpDir;
        static bool _dumpInit;
        static int _dumpSeq;
        void DumpRender(RenderTargetBitmap rtb)
        {
            if (!_dumpInit)
            {
                _dumpInit = true;
                try
                {
                    var d = Environment.GetEnvironmentVariable("FANGCUN_RENDER_DUMP");
                    if (!string.IsNullOrWhiteSpace(d)) { Directory.CreateDirectory(d); _dumpDir = d; }
                }
                catch { }
            }
            if (_dumpDir == null) return;
            try
            {
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                int n = ++_dumpSeq;
                var safe = string.Concat(_fence.Title.Where(ch => !Path.GetInvalidFileNameChars().Contains(ch)));
                using var fs = File.Create(Path.Combine(_dumpDir, $"{n:000}-{safe}.png"));
                enc.Save(fs);
            }
            catch { }
        }

        void BumpZ()
        {
            if (_hwnd != IntPtr.Zero)
                L.SetWindowPos(_hwnd, L.HWND_TOP, 0, 0, 0, 0, L.SWP_NOMOVE | L.SWP_NOSIZE | L.SWP_NOACTIVATE);
        }

        // 折叠/展开：真正改变窗口高度（折叠=只留标题条）；ExpandedHeight 是唯一高度真相源
        void ApplySize()
        {
            if (_hwnd == IntPtr.Zero) return;
            int newH = _fence.Collapsed ? CollapsedH : _expandedH;
            if (newH == _h) return;
            _h = newH;
            L.MoveWindow(_hwnd, _winX, _winY, Px(_w), Px(_h), false);
            EnsureDib();
            if (!_fence.Collapsed) _fence.ExpandedHeight = _expandedH;
            Refresh();
        }

        // 子窗是否还活着（显示配置变化时桌面壳可能重建，旧子窗被系统随旧宿主销毁）
        public bool IsWindowAlive => _hwnd != IntPtr.Zero && NativeMethods.IsWindow(_hwnd);

        // 显示器配置变化后重排：移到新的父相对物理像素位置，并按所在屏更新缩放比（DIP↔物理像素）。
        public void RelocateTo(int x, int y, double scale)
        {
            if (_closed || _hwnd == IntPtr.Zero) return;
            EndInteraction();
            _scale = scale > 0 ? scale : 1.0;
            _winX = x; _winY = y;
            L.MoveWindow(_hwnd, _winX, _winY, Px(_w), Px(_h), false);
            EnsureDib();                 // 缩放比可能变了，按新像素尺寸重建 DIB
            Refresh();
            BumpZ();
        }

        void OnDragHover(bool on)
        {
            if (_dragOver == on) return;
            _dragOver = on;
            Refresh();
        }

        void OnDropPaths(string[] paths)
        {
            _dragOver = false;
            int added = 0;
            foreach (var p in paths)
            {
                if (!File.Exists(p) && !Directory.Exists(p)) continue;
                if (_fence.Items.Any(i => string.Equals(i.Path, p, StringComparison.OrdinalIgnoreCase))) continue;
                _fence.Items.Add(CreateItem(p));
                added++;
            }
            if (added > 0) { Refresh(); App.Save(); AppLayered.Log($"[Surface] '{_fence.Title}' 拖入 {added} 项"); }
        }

        internal static FenceItem CreateItem(string path)
        {
            var t = Fangcun.Xichuang.ShellOpen.ResolveShortcut(path);
            string name = Path.GetFileName(path) ?? path;
            if (name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            return new FenceItem
            {
                Path = path, DisplayName = name,
                TargetPath = t?.TargetPath, IconPath = t?.IconLocation, IconIndex = t?.IconIndex ?? 0
            };
        }

        // ---------- 文件夹监视（SyncMode.Watch）----------
        System.IO.FileSystemWatcher? _watcher;
        HashSet<string> ParseFilters()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(_fence.WatchFilter)) return set;
            foreach (var raw in _fence.WatchFilter.Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var s = raw.Trim().ToLowerInvariant();
                if (s.Length == 0 || s == "*" || s == "*.*") continue;
                if (s.StartsWith(".")) s = s.TrimStart('*');
                else s = "." + s.TrimStart('*').TrimStart('.');
                set.Add(s);
            }
            return set;
        }
        bool MatchesFilter(string path)
        {
            var f = ParseFilters();
            return f.Count == 0 || f.Contains(Path.GetExtension(path));
        }
        void OnUi(Action a)
        {
            var d = System.Windows.Application.Current?.Dispatcher;
            if (d == null || d.CheckAccess()) a(); else d.Invoke(a);
        }

        public void ApplySyncMode()
        {
            try { _watcher?.Dispose(); } catch { }
            _watcher = null;
            if (_closed || _fence.SyncMode != SyncMode.Watch ||
                string.IsNullOrWhiteSpace(_fence.WatchPath) || !Directory.Exists(_fence.WatchPath)) return;
            try
            {
                var w = new System.IO.FileSystemWatcher(_fence.WatchPath)
                {
                    Filter = "*.*", IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                };
                w.Created += (_, e) => OnUi(() =>
                {
                    if (!MatchesFilter(e.FullPath)) return;
                    if (_fence.Items.Any(x => x.Path.Equals(e.FullPath, StringComparison.OrdinalIgnoreCase))) return;
                    _fence.Items.Add(CreateItem(e.FullPath)); App.Save();
                });
                w.Deleted += (_, e) => OnUi(() =>
                {
                    var it = _fence.Items.FirstOrDefault(x => x.Path.Equals(e.FullPath, StringComparison.OrdinalIgnoreCase));
                    if (it != null) { _fence.Items.Remove(it); App.Save(); }
                });
                w.Renamed += (_, e) => OnUi(() =>
                {
                    var it = _fence.Items.FirstOrDefault(x => x.Path.Equals(e.OldFullPath, StringComparison.OrdinalIgnoreCase));
                    if (it != null)
                    {
                        var fresh = CreateItem(e.FullPath);
                        it.Path = fresh.Path; it.TargetPath = fresh.TargetPath;
                        it.IconPath = fresh.IconPath; it.IconIndex = fresh.IconIndex;
                        it.DisplayName = fresh.DisplayName; App.Save(); Refresh();
                    }
                });
                w.EnableRaisingEvents = true;
                _watcher = w;
                // 全量重建
                OnUi(() =>
                {
                    var files = Directory.EnumerateFileSystemEntries(_fence.WatchPath)
                        .Where(MatchesFilter).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
                    _fence.Items.Clear();
                    foreach (var p in files) _fence.Items.Add(CreateItem(p));
                    App.Save();
                });
                AppLayered.Log($"[Surface] '{_fence.Title}' 监视启动 -> {_fence.WatchPath}");
            }
            catch (Exception ex) { AppLayered.Log($"[Surface] 监视启动失败: {ex.Message}"); }
        }

        // ---------- 命中 ----------
        // 纯几何命中，不依赖 WPF VisualTreeHelper：离屏视觉树（没有 PresentationSource、不入渲染管线）
        // 上 HitTest 会返回 null —— 之前按键/缩放手柄全哑、只有"标题拖拽 + 条目区"能用的根因。
        const double BodyPad = SurfaceMetrics.BodyPad;      // 与 FenceSurfaceVisual 的 body.Padding 一致
        const double ItemGapX = SurfaceMetrics.ItemGapX;    // 条目在 canvas 内的左边距
        const double ItemTopPad = SurfaceMetrics.ItemTopPad; // 条目区与标题栏的间距
        double BarH => SurfaceMetrics.BarH(_fence.Style);

        (string tag, int index) HitTest(int x, int y)
        {
            if (_closed) return ("", -1);
            double barH = BarH;

            // 标题栏：右侧两个 24×24 按钮（⋯ 在 ▾ 左边），其余算标题
            if (y <= barH || _fence.Collapsed)
            {
                double right = _w - BodyPad;
                if (x >= right - 48 && x < right - 24) return (FenceSurfaceVisual.TagBtnMenu, -1);
                if (x >= right - 24 && x < right) return (FenceSurfaceVisual.TagBtnCollapse, -1);
                return (FenceSurfaceVisual.TagTitle, -1);
            }

            // 右下角截断计数角标：优先于缩放手柄（角标本身就是"点击展开全部"按钮）。
            // 位置与视觉树 badge 对齐：row1 内右下、margin 3、尺寸 26。
            if (!_fence.Collapsed && _truncated > 0)
            {
                double bx1 = _w - BodyPad - SurfaceMetrics.BadgeMargin;
                double bx0 = bx1 - SurfaceMetrics.BadgeSize;
                double by1 = _h - BodyPad - SurfaceMetrics.BadgeMargin;
                double by0 = by1 - SurfaceMetrics.BadgeSize;
                if (x >= bx0 && x <= bx1 && y >= by0 && y <= by1)
                    return (FenceSurfaceVisual.TagBadge, -1);
            }

            // 右下角缩放手柄（无视觉，只改光标）
            if (!_fence.Collapsed && x >= _w - 18 && y >= _h - 18)
                return (FenceSurfaceVisual.TagResize, -1);

            int idx = IndexFromPoint(x, y);
            return idx >= 0 ? (FenceSurfaceVisual.TagItem, idx) : ("", -1);
        }

        // 条目格：与 FenceSurfaceVisual 的 Canvas 定位用同一套度量
        double CellH() => SurfaceMetrics.CellH(_fence.Style);
        double CellW() => SurfaceMetrics.CellW(_fence.Style, _w);
        int Cols() => SurfaceMetrics.Cols(_fence.Style, _w);

        int IndexFromPoint(int x, int y)
        {
            double cellH = CellH(), cellW = CellW();
            int cols = Cols();
            double lx = x - (BodyPad + ItemGapX), ly = y - (BodyPad + BarH + ItemTopPad);
            if (lx < 0 || ly < 0) return -1;
            int col = (int)(lx / cellW), row = (int)(ly / cellH);
            if (col >= cols) return -1;
            int idx = row * cols + col;
            return idx >= 0 && idx < _visible.Count ? idx : -1;
        }

        // 内部重排插入点：基于条目几何，返回 0.._visible.Count
        int ComputeInsertIndex(int x, int y)
        {
            int n = _visible.Count;
            if (n == 0) return 0;
            bool list = SurfaceMetrics.IsList(_fence.Style);
            double cellH = CellH();
            double cellW = CellW();
            int cols = Cols();
            double lx = x - (BodyPad + ItemGapX), ly = y - (BodyPad + BarH + ItemTopPad);
            int col = Clamp((int)(lx / cellW), 0, cols - 1);
            int row = Math.Max(0, (int)(ly / cellH));
            int idx = Math.Min(row * cols + col, n);
            // 半区：光标在格子前半→插该格之前，后半→之后
            double inCell = list ? (ly - row * cellH) / cellH : (lx - col * cellW) / cellW;
            if (inCell > 0.5 && idx < n) idx++;
            return idx;
        }

        void SelectItem(FenceItem item)
        {
            int idx = _fence.Items.IndexOf(item);
            bool ctrl = L.IsDown(L.VK_CONTROL), shift = L.IsDown(L.VK_SHIFT);
            if (ctrl)
            {
                item.IsSelected = !item.IsSelected;
                if (item.IsSelected) _anchorIndex = idx;
            }
            else if (shift && _anchorIndex >= 0 && _anchorIndex < _fence.Items.Count)
            {
                int a = Math.Min(_anchorIndex, idx), b = Math.Max(_anchorIndex, idx);
                for (int i = a; i <= b; i++) _fence.Items[i].IsSelected = true;
            }
            else
            {
                ClearSelection();
                item.IsSelected = true;
                _anchorIndex = idx;
            }
        }

        void ClearSelection()
        {
            foreach (var it in _fence.Items) it.IsSelected = false;
            _anchorIndex = -1;
        }

        // 有选中才清、才重绘：无选中的常态路径零开销
        void ClearSelectionIfAny()
        {
            if (!_fence.Items.Any(x => x.IsSelected)) return;
            ClearSelection();
            Refresh();
        }

        // 点击落在本围栏之外（桌面/其它围栏/任意窗口）时清空选中。
        // 分层围栏是 NOACTIVATE 桌面子窗，收不到 Deactivated / 焦点丢失，只能由 App 的全局鼠标钩子转进来
        // （与 FenceWindow.ClearSelectionIfOutside 同一套机制），否则选中态会一直挂着。
        public void ClearSelectionIfOutside(int screenX, int screenY)
        {
            if (_closed || _hwnd == IntPtr.Zero) return;
            if (!_fence.Items.Any(x => x.IsSelected)) return;
            if (!NativeMethods.GetWindowRect(_hwnd, out var r)) return;
            if (screenX >= r.Left && screenX <= r.Right && screenY >= r.Top && screenY <= r.Bottom) return;
            // 钩子回调里只判定，清选中（要重绘一帧位图）排到 Input 优先级，别拖慢系统输入
            var app = System.Windows.Application.Current;
            if (app == null) { ClearSelection(); Refresh(); return; }
            app.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closed) return;
                ClearSelectionIfAny();
            }), DispatcherPriority.Input);
        }

        List<FenceItem> SelectedItems() => _fence.Items.Where(x => x.IsSelected && !x.IsEllipsis).ToList();

        // ---------- 交互态收尾 ----------
        // 任何"会弹模态窗口/菜单"的动作之前必须先调它，理由（2026-12-13 事故）：
        // 设了 SetCapture 之后进模态循环，鼠标消息仍然只往本窗口送 —— 弹窗按钮点不动、
        // 窗口还会跟着鼠标被拖走，用户看到的却是"整个桌面点不动、每次点击只有提示音"。
        // 同理，捕获被系统/其它窗口抢走时必须立刻复位状态，否则窗口永久粘在鼠标上。
        internal bool EndInteraction(bool releaseCapture = true)
        {
            bool wasBusy = _dragging || _resizing || _reordering || _pressBadge || _pressItem != null;
            if (releaseCapture && _hwnd != IntPtr.Zero)
            {
                try { if (L.GetCapture() == _hwnd) L.ReleaseCapture(); } catch { }
            }
            _dragging = _resizing = _reordering = _pressBadge = false;
            _pressItem = null;
            _lastInsert = -2;
            if (wasBusy) Refresh();
            return wasBusy;
        }

        // 看门狗（AppLayered 每秒调用）：左键已经松开却还挂着拖动/捕获，说明 WM_LBUTTONUP
        // 被吃掉或捕获失联 —— 强制复位，避免"围栏跟着鼠标跑 + 桌面点不动"的粘滞态。
        public void Watchdog()
        {
            if (_closed || _hwnd == IntPtr.Zero) return;
            EnsureAboveDesktopList();
            if (!_dragging && !_resizing && !_reordering && !_pressBadge && _pressItem == null) return;
            if ((NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0) return;
            AppLayered.Log($"[Surface] '{_fence.Title}' 交互态粘滞（左键已松），看门狗强制复位");
            EndInteraction();
        }

        // 桌面子窗的 z 序由外壳随时改写：激活桌面 / 点桌面图标时，SHELLDLL_DefView 会把
        // SysListView32（桌面图标列表）提到最前，而分层子窗仍被 DWM 合成显示 ——
        // 症状就是"围栏看得见、但整块点不动"（收不到任何鼠标消息，右键/双击全哑）。
        // 系统只在建窗那一刻保证我们在顶层，之后没人维护，故每秒巡检：一旦被图标列表压住就重新提序。
        void EnsureAboveDesktopList()
        {
            if (_closed || _hwnd == IntPtr.Zero || _defView == IntPtr.Zero || _listView == IntPtr.Zero) return;
            if (!NativeMethods.IsWindowVisible(_hwnd)) return;
            IntPtr h = L.GetWindow(_defView, L.GW_CHILD);
            for (int i = 0; i < 64 && h != IntPtr.Zero; i++)
            {
                if (h == _hwnd) return;                              // 仍在图标列表之上，无需处理
                if (h == _listView) { AppLayered.Log($"[Surface] '{_fence.Title}' 被桌面图标列表压住，重新提序"); BumpZ(); return; }
                h = L.GetWindow(h, L.GW_HWNDNEXT);
            }
        }

        void CommitReorder(int insertVisible)
        {
            if (_pressItem == null || insertVisible < 0) return;
            var dragged = SelectedItems();
            if (!dragged.Contains(_pressItem)) dragged = new List<FenceItem> { _pressItem };
            // 可见索引 → 全量插入索引（省略模式下可见列表被截断）
            int insertAt;
            if (insertVisible >= _visible.Count)
                insertAt = _fence.Items.Count;
            else
            {
                var anchor = _visible[insertVisible];
                insertAt = _fence.Items.IndexOf(anchor);
                if (insertAt < 0) insertAt = _fence.Items.Count;
            }
            int shift = dragged.Count(d => _fence.Items.IndexOf(d) < insertAt);
            int at = Math.Max(0, insertAt - shift);
            foreach (var d in dragged) _fence.Items.Remove(d);
            at = Math.Min(at, _fence.Items.Count);
            foreach (var d in dragged) _fence.Items.Insert(at++, d);
            for (int i = 0; i < _fence.Items.Count; i++) _fence.Items[i].Order = i;
            App.Save();
            AppLayered.Log($"[Surface] '{_fence.Title}' 内部重排 {dragged.Count} 项 → {insertAt}");
        }

        void OnTipTick(object? sender, EventArgs e)
        {
            _tipTimer.Stop();
            if (_hoverItem != null && !_hoverItem.IsEllipsis && !string.IsNullOrEmpty(_hoverItem.HoverTip))
                AppLayered.ShowToolTip(_hoverItem.HoverTip!);
        }

        void HideTip()
        {
            _tipTimer.Stop();
            AppLayered.HideToolTip();
        }

        // ---------- WndProc ----------
        IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp)
        {
            switch (msg)
            {
                case L.WM_ERASEBKGND: return new IntPtr(1);
                // 交互被打断（别的窗口抢走捕获 / 系统取消模式）：必须立刻复位，
                // 否则拖动态会一直挂着 —— 窗口跟着鼠标走、桌面点击被这层吃掉。
                case L.WM_CANCELMODE: EndInteraction(false); return IntPtr.Zero;
                case L.WM_CAPTURECHANGED: EndInteraction(false); return IntPtr.Zero;
                case L.WM_MOUSEMOVE:
                {
                    int px = (short)(lp.ToInt64() & 0xFFFF), py = (short)((lp.ToInt64() >> 16) & 0xFFFF);
                    // 鼠标消息是物理像素，视觉树/几何都是 DIP → 统一换算
                    int x = (int)Math.Round(Dip(px)), y = (int)Math.Round(Dip(py));
                    if (_dragging || _resizing || _reordering || _pressItem != null || _pressBadge)
                    {
                        L.GetCursorPos(out var cur);
                        int dx = cur.X - _dragCur.X, dy = cur.Y - _dragCur.Y;
                        if (_pressBadge)
                        {
                            // 角标按下后一拖就转成缩放（角标占着右下角，不牺牲缩放手感）
                            if (Math.Abs(cur.X - _pressPt.X) + Math.Abs(cur.Y - _pressPt.Y) > 3)
                            {
                                _pressBadge = false;
                                _resizeW = Px(_w); _resizeH = Px(_h);
                                _resizing = true;
                            }
                            return IntPtr.Zero;
                        }
                        if (_dragging)
                        {
                            _winX = _dragWin.X + dx;
                            _winY = _dragWin.Y + dy;
                            L.MoveWindow(hwnd, _winX, _winY, Px(_w), Px(_h), false);
                            NativeMethods.GetWindowRect(hwnd, out var r1);
                            // 配置里的 X/Y 是 DIP
                            _fence.X = Dip(r1.Left); _fence.Y = Dip(r1.Top);
                        }
                        else if (_resizing)
                        {
                            int nwPx = Clamp(_resizeW + dx, Px(MinW), Px(MaxW));
                            int nhPx = Clamp(_resizeH + dy, Px(MinH), Px(MaxH));
                            int nw = (int)Math.Round(Dip(nwPx)), nh = (int)Math.Round(Dip(nhPx));
                            bool sizeChanged = nwPx != Px(_w) || nhPx != Px(_h);
                            _w = nw; _h = nh; _expandedH = nh;
                            if (sizeChanged) EnsureDib();   // 宽或高变化都要重建 DIB，否则渲染缓冲越界
                            L.MoveWindow(hwnd, _winX, _winY, Px(_w), Px(_h), false);
                            _fence.Width = _w; _fence.ExpandedHeight = _expandedH;
                            _lastInsert = -2;
                            Refresh();
                        }
                        else if (_pressItem != null)
                        {
                            // 条目按下后移动超过阈值 → 进入内部重排
                            if (!_reordering && Math.Abs(cur.X - _pressPt.X) + Math.Abs(cur.Y - _pressPt.Y) > 5)
                                _reordering = true;
                            if (_reordering)
                            {
                                int ins = ComputeInsertIndex(x, y);
                                if (ins != _lastInsert) { _lastInsert = ins; Refresh(); }
                            }
                        }
                        return IntPtr.Zero;
                    }
                    // 悬停：启动 ToolTip 延时；高亮变化才重建
                    var hit = HitTest(x, y);
                    FenceItem? hover = hit.tag == FenceSurfaceVisual.TagItem && hit.index >= 0 && hit.index < _visible.Count
                        ? _visible[hit.index] : null;
                    if (!ReferenceEquals(hover, _hoverItem))
                    {
                        _hoverItem = hover;
                        _tipTimer.Stop();
                        if (hover == null || hover.IsEllipsis) AppLayered.HideToolTip();
                        else _tipTimer.Start();
                        Refresh();
                    }
                    UpdateCursor(x, y, hit);
                    break;
                }
                case L.WM_LBUTTONDOWN:
                {
                    int px = (short)(lp.ToInt64() & 0xFFFF), py = (short)((lp.ToInt64() >> 16) & 0xFFFF);
                    int x = (int)Math.Round(Dip(px)), y = (int)Math.Round(Dip(py));
                    var hit = HitTest(x, y);
                    HideTip();
                    bool onItem = hit.tag == FenceSurfaceVisual.TagItem && hit.index >= 0 && hit.index < _visible.Count;
                    // 点围栏内的非条目区域（标题栏/空白/按钮/角标）同样取消选中
                    if (!onItem) ClearSelectionIfAny();
                    if (hit.tag == FenceSurfaceVisual.TagBadge)
                    {
                        // 右下角截断计数：单击（或双击的第一击）撑大围栏显示全部；拖动则转为缩放
                        L.GetCursorPos(out _pressPt);
                        _dragCur = _pressPt;
                        _pressBadge = true;
                        L.SetCapture(hwnd);
                    }
                    else if (hit.tag == FenceSurfaceVisual.TagResize && !_fence.Collapsed)
                    {
                        L.GetCursorPos(out _dragCur);
                        _resizeW = Px(_w); _resizeH = Px(_h);
                        _resizing = true; L.SetCapture(hwnd);
                    }
                    else if (hit.tag == FenceSurfaceVisual.TagBtnCollapse)
                    {
                        _fence.Collapsed = !_fence.Collapsed;
                        App.Save(); Refresh();
                    }
                    else if (hit.tag == FenceSurfaceVisual.TagBtnMenu)
                    {
                        // 「⋯」按钮：左键直接弹围栏菜单（此前没有分支，点了没反应）
                        EndInteraction();
                        AppLayered.ShowContextMenu(_fence, hwnd, null, null);
                    }
                    else if (onItem)
                    {
                        _pressItem = _visible[hit.index];
                        L.GetCursorPos(out _pressPt);
                        _dragCur = _pressPt;
                        L.SetCapture(hwnd);
                    }
                    else if (y <= BarH || _fence.Collapsed)
                    {
                        L.GetCursorPos(out _dragCur);
                        _dragWin = new L.POINT { X = _winX, Y = _winY };
                        _dragging = true; L.SetCapture(hwnd);
                    }
                    return IntPtr.Zero;
                }
                case L.WM_LBUTTONDBLCLK:
                {
                    // 双击必然跟在一次 LBUTTONDOWN 之后（那时已 SetCapture、_dragging=true）。
                    // 重命名会弹模态窗：先解除捕获与拖动态，否则弹窗点不动、围栏还会跟着鼠标走。
                    EndInteraction();
                    // 刚点过右下角截断数字：第二击不再当"双击条目/标题"，否则展开后角标消失，
                    // 第二击落回条目格会直接把程序打开（实测过一次误开的坑）。
                    if ((DateTime.Now - _badgeClickAt).TotalMilliseconds < 700) return IntPtr.Zero;
                    int px = (short)(lp.ToInt64() & 0xFFFF), py = (short)((lp.ToInt64() >> 16) & 0xFFFF);
                    int x = (int)Math.Round(Dip(px)), y = (int)Math.Round(Dip(py));
                    var hit = HitTest(x, y);
                    if (hit.tag == FenceSurfaceVisual.TagItem && hit.index >= 0 && hit.index < _visible.Count)
                        AppLayered.OpenItem(_fence, _visible[hit.index]);
                    else if (hit.tag == FenceSurfaceVisual.TagTitle)
                        AppLayered.RenameFence(_fence);
                    return IntPtr.Zero;
                }
                case L.WM_LBUTTONUP:
                {
                    if (_pressBadge)
                    {
                        _pressBadge = false; L.ReleaseCapture();
                        _badgeClickAt = DateTime.Now;
                        ExpandToFit();          // 单击角标 = 撑大围栏显示全部（旧版行为）
                    }
                    else if (_dragging)
                    {
                        _dragging = false; L.ReleaseCapture();
                        RememberScreen();
                        App.Save();
                    }
                    else if (_resizing)
                    {
                        _resizing = false; L.ReleaseCapture(); App.Save();
                        AppLayered.Log($"[Surface] '{_fence.Title}' 缩放到 {_w}x{_h} (DIP)");
                    }
                    else if (_pressItem != null)
                    {
                        L.POINT cur; L.GetCursorPos(out cur);
                        bool moved = Math.Abs(cur.X - _pressPt.X) + Math.Abs(cur.Y - _pressPt.Y) > 5;
                        if (_reordering && moved)
                            CommitReorder(_lastInsert);
                        else if (!moved)
                        {
                            SelectItem(_pressItem);
                            Refresh();
                        }
                        _reordering = false;
                        _lastInsert = -2;
                        _pressItem = null;
                        L.ReleaseCapture();
                    }
                    return IntPtr.Zero;
                }
                case L.WM_RBUTTONDOWN:
                {
                    // 菜单也是模态交互：先把拖动/缩放/捕获收干净再弹
                    EndInteraction();
                    int px = (short)(lp.ToInt64() & 0xFFFF), py = (short)((lp.ToInt64() >> 16) & 0xFFFF);
                    int x = (int)Math.Round(Dip(px)), y = (int)Math.Round(Dip(py));
                    var hit = HitTest(x, y);
                    var item = hit.tag == FenceSurfaceVisual.TagItem && hit.index >= 0 && hit.index < _visible.Count
                        ? _visible[hit.index] : null;
                    if (item != null && !item.IsSelected) { ClearSelection(); item.IsSelected = true; Refresh(); }
                    else if (item == null) ClearSelectionIfAny();     // 空白/标题栏右键：选中态一并清掉
                    var selected = SelectedItems();
                    AppLayered.ShowContextMenu(_fence, hwnd, item, selected);
                    return IntPtr.Zero;
                }
                case L.WM_MOUSEWHEEL:
                {
                    // 列表/滚动模式：滚轮移动条目区（离屏视觉树用 Offset 平移）
                    if (_fence.Overflow == OverflowMode.Scroll && !_fence.Collapsed)
                    {
                        int delta = (short)((wp.ToInt64() >> 16) & 0xFFFF);
                        var st = _fence.Style;
                        int cols = SurfaceMetrics.Cols(st, _w);
                        double cellH = Math.Max(1, SurfaceMetrics.CellH(st));
                        int totalRows = (int)Math.Ceiling(_fence.Items.Count / (double)Math.Max(1, cols));
                        double contentH = totalRows * cellH;
                        var maxOff = Math.Max(0, contentH - SurfaceMetrics.BodyH(st, _h) + 4);
                        var noff = Math.Max(0, Math.Min(maxOff, _scrollY - delta));
                        if (noff != _scrollY) { _scrollY = noff; Refresh(); }
                    }
                    return IntPtr.Zero;
                }
                case L.WM_DROPFILES:
                {
                    IntPtr hDrop = wp;
                    uint n = L.DragQueryFile(hDrop, uint.MaxValue, null, 0);
                    var paths = new List<string>();
                    for (uint i = 0; i < n; i++)
                    {
                        var sb = new StringBuilder(2048);
                        if (L.DragQueryFile(hDrop, i, sb, (uint)sb.Capacity) > 0) paths.Add(sb.ToString());
                    }
                    L.DragFinish(hDrop);
                    OnDropPaths(paths.ToArray());
                    return IntPtr.Zero;
                }
            }
            return L.DefWindowProc(hwnd, msg, wp, lp);
        }

        // 单击右下角截断数字：向下撑大到能装下全部条目（受所在屏工作区高度限制），并持久化。
        // 与旧 WPF 版一致：装不下就停在最大高度，角标继续显示剩余数量。
        void ExpandToFit()
        {
            if (_fence.Collapsed) return;
            int n = _fence.Items.Count;
            if (n == 0) return;
            var st = _fence.Style;
            int cols = SurfaceMetrics.Cols(st, _w);
            int rows = (int)Math.Ceiling(n / (double)Math.Max(1, cols));
            double need = BodyPad * 2 + SurfaceMetrics.BarH(st) + ItemTopPad + rows * SurfaceMetrics.CellH(st) + 4;

            // 高度上限按【围栏所在显示器】的工作区算（多屏/副屏不能拿主屏工作区）
            double maxH = need;
            try
            {
                NativeMethods.GetWindowRect(_hwnd, out var r);
                var scr = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2));
                double waBottomDip = Dip(scr.WorkingArea.Bottom);
                maxH = Math.Max(MinH, waBottomDip - Dip(r.Top) - 8);
            }
            catch { }
            double h = Math.Min(need, maxH);
            if (h <= _h + 0.5) return;      // 已经放不下更多：保持截断态
            _h = (int)Math.Round(h);
            _expandedH = _h;
            _fence.ExpandedHeight = _h;
            L.MoveWindow(_hwnd, _winX, _winY, Px(_w), Px(_h), false);
            EnsureDib();
            Refresh();
            App.Save();
            AppLayered.Log($"[Surface] '{_fence.Title}' 角标展开 → {_w}x{_h} (DIP)");
        }

        // 拖动结束：把落点记到窗口中心所在的那块屏，并把归属屏改过去（每屏一份，互不覆盖）
        void RememberScreen()
        {
            try
            {
                NativeMethods.GetWindowRect(_hwnd, out var r);
                var center = new System.Drawing.Point((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
                var scr = System.Windows.Forms.Screen.FromPoint(center);
                App.RememberPlacement(_fence, scr);
            }
            catch { }
        }

        // 光标：只有"能拖动窗口"和"能拖角缩放"才换形状，按钮与条目一律保持箭头
        // （用户明确不要手型——点图标、点 ⋯/▾ 时手型反而像网页链接）。
        void UpdateCursor(int x, int y, (string tag, int index) hit)
        {
            IntPtr c;
            if (hit.tag == FenceSurfaceVisual.TagResize) c = L.IDC_SIZENWSE;
            else if (hit.tag is FenceSurfaceVisual.TagBtnMenu or FenceSurfaceVisual.TagBtnCollapse) c = L.IDC_ARROW;
            else if (y <= BarH || _fence.Collapsed) c = L.IDC_SIZEALL;   // 标题栏 / 折叠条：可拖动窗口
            else c = L.IDC_ARROW;                      // 条目 / 角标 / 空白
            L.SetCursor(L.LoadCursor(IntPtr.Zero, c));
        }

        public void SetVisible(bool show)
        {
            if (_hwnd == IntPtr.Zero) return;
            NativeMethods.ShowWindow(_hwnd, show ? NativeMethods.SW_SHOW : NativeMethods.SW_HIDE);
            if (!show) HideTip();
        }

        public void SendToBack()
        {
            BumpZ();
        }

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            EndInteraction();          // 销毁前必须放掉捕获，否则整机鼠标都还指着这个窗户
            _tipTimer.Stop();
            HideTip();
            try { _watcher?.Dispose(); } catch { }
            _watcher = null;
            if (_hwnd != IntPtr.Zero)
            {
                if (_dropRegistered) L.RevokeDragDrop(_hwnd); else L.DragAcceptFiles(_hwnd, false);
                lock (_byHwnd) _byHwnd.Remove(_hwnd);
                NativeMethods.DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
            if (_hbmp != IntPtr.Zero)
            {
                NativeMethods.SelectObject(_memDC, _hOldBmp);
                NativeMethods.DeleteObject(_hbmp);
            }
            if (_memDC != IntPtr.Zero) NativeMethods.DeleteDC(_memDC);
            if (_hdcScreen != IntPtr.Zero) NativeMethods.ReleaseDC(IntPtr.Zero, _hdcScreen);
        }
    }
}
