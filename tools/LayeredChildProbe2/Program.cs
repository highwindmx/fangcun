// 第二代原型：验证「离屏 WPF 视觉树 → 自绘分层桌面子窗」能否承载真实围栏。
// 在第一代（纯 GDI+ 位图，已验证圆角玻璃 + Win+D）基础上，换成 WPF 视觉树渲染，
// 并实测三件事：(1) UIA FromPoint 能否命中离屏条目 (2) 鼠标交互 (3) 重绘性能。
// 现有 src/Fangcun 一行不动。

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using Size = System.Windows.Size;

internal static class Program
{
    // ---- Win32 常量 ----
    const uint WS_CHILD = 0x40000000;
    const uint WS_VISIBLE = 0x10000000;
    const uint WS_EX_LAYERED = 0x00080000;
    const uint WS_EX_NOACTIVATE = 0x08000000;
    const uint WS_EX_TOOLWINDOW = 0x00000080;
    const uint ULW_ALPHA = 0x00000002;
    const byte AC_SRC_OVER = 0;
    const byte AC_SRC_ALPHA = 1;

    const uint WM_LBUTTONDOWN = 0x0201;
    const uint WM_LBUTTONUP = 0x0202;
    const uint WM_RBUTTONDOWN = 0x0204;
    const uint WM_MOUSEMOVE = 0x0200;
    const uint WM_NCHITTEST = 0x0084;
    const uint WM_KEYDOWN = 0x0100;
    const uint WM_ERASEBKGND = 0x0014;
    const int VK_ESCAPE = 0x1B;
    const int HTTRANSPARENT = -1;
    const int HTCLIENT = 1;

    // ---- 结构体 ----
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int CX, CY; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct BLENDFUNCTION
    { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] struct MSG
    {
        public IntPtr hwnd; public uint message; public IntPtr wParam, lParam;
        public uint time; public POINT pt;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEX
    {
        public uint cbSize; public uint style; public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName; public string lpszClassName; public IntPtr hIconSm;
    }
    [StructLayout(LayoutKind.Sequential)] struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)] struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; }

    // ---- P/Invoke ----
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string? cls, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? name);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
    delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateWindowEx(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT pt);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
    [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] static extern bool MoveWindow(IntPtr hwnd, int x, int y, int w, int h, bool repaint);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] static extern bool MapWindowPoints(IntPtr from, IntPtr to, ref POINT pt, uint count);
    [DllImport("user32.dll")] static extern IntPtr SetCapture(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFO bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dcDst, IntPtr pptDst, ref SIZE psize, IntPtr dcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION blend, uint flags);
    [DllImport("user32.dll")] static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint removeMsg);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string? name);

    const int SWP_NOSIZE = 0x0001, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_NOMOVE = 0x0002;
    static readonly IntPtr HWND_TOP = IntPtr.Zero; // 兄弟窗 z 序顶（仍是子窗，不改 Win+D 免疫）
    const uint PM_REMOVE = 0x0001;

    // ---- 状态 ----
    static readonly System.Text.StringBuilder Log = new();
    static void L(string s)
    {
        Log.AppendLine($"[{DateTime.Now:HH:mm:ss.fff}] {s}");
        Console.WriteLine(s);
        try { System.IO.File.WriteAllText(LogPath, Log.ToString()); } catch { }
    }
    static string LogPath => System.IO.Path.Combine(AppContext.BaseDirectory, "probe2.log");

    static IntPtr _hwnd, _defView, _hdcScreen, _memDC, _hbmp;
    static IntPtr _bits;
    static int _w, _h;
    static int _winParentX, _winParentY; // 窗口当前父相对坐标（子窗 MoveWindow 用父坐标，不能用屏幕坐标）
    static Grid? _visual;
    static readonly List<(string name, Rect rect)> _items = new();
    static bool _dragging; static POINT _dragStartCursor, _dragStartWin;
    static bool _resizing; static int _resizeW, _resizeH;
    static int _clickCount, _uiTestCount;

    delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
    static readonly WndProcDelegate _wndProc = WndProc;

    static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp)
    {
        switch (msg)
        {
            case WM_NCHITTEST:
                // 原型简化：整块矩形都吃鼠标（HTCLIENT）。圆角透明角落的穿透留给迁移阶段用
                // FenceContentAt 精确判定处理——先把拖动/缩放/点击机制验证通。
                return new IntPtr(HTCLIENT);

            case WM_LBUTTONDOWN:
            {
                int x = (short)(lp.ToInt64() & 0xFFFF);
                int y = (short)((lp.ToInt64() >> 16) & 0xFFFF);
                string? hit = HitItem(x, y);
                _clickCount++;
                if (hit != null)
                {
                    L($"[交互] 左键点中条目 '{hit}' (local={x},{y})");
                    UiaTestAtCursor($"点条目[{hit}]");
                }
                else if (IsTitle(x, y))
                {
                    L($"[交互] 左键标题栏 → 开始拖动 (local={x},{y})");
                    GetCursorPos(out _dragStartCursor);
                    // 用父相对坐标作起点（MoveWindow 对子窗期望父坐标；双屏 DPI 下屏幕坐标≠父坐标）
                    _dragStartWin = new POINT { X = _winParentX, Y = _winParentY };
                    _dragging = true;
                    SetCapture(hwnd);
                }
                else if (x > _w - 14 && y > _h - 14)
                {
                    L($"[交互] 左键右下角 → 开始缩放");
                    _resizing = true; _resizeW = _w; _resizeH = _h;
                    GetCursorPos(out _dragStartCursor);
                    SetCapture(hwnd);
                }
                else
                {
                    L($"[交互] 左键玻璃背景 (local={x},{y}) → 应可穿透给快收");
                    UiaTestAtCursor("玻璃背景");
                }
                return IntPtr.Zero;
            }

            case WM_MOUSEMOVE:
            {
                if (!_dragging && !_resizing) break;
                GetCursorPos(out var cur);
                int dx = cur.X - _dragStartCursor.X, dy = cur.Y - _dragStartCursor.Y;
                if (_dragging)
                {
                    _winParentX = _dragStartWin.X + dx;
                    _winParentY = _dragStartWin.Y + dy;
                    MoveWindow(hwnd, _winParentX, _winParentY, _w, _h, false);
                }
                else if (_resizing)
                {
                    int nw = Math.Max(160, _resizeW + dx), nh = Math.Max(80, _resizeH + dy);
                    if (nw != _w || nh != _h)
                    {
                        _w = nw; _h = nh;
                        // 改尺寸后必须重建视觉树（圆角边界随尺寸变）+ 重建 DIB（_bits 缓冲区大小变了，
                        // 否则 RenderAndPush 的 Marshal.Copy 越界 → 崩溃），再用父相对坐标 MoveWindow。
                        int itemCount = _items.Count;
                        _visual = BuildVisual(_w, _h, itemCount);
                        EnsureDib(_w, _h);
                        RenderAndPush();
                        MoveWindow(hwnd, _winParentX, _winParentY, _w, _h, false);
                    }
                }
                return IntPtr.Zero;
            }

            case WM_LBUTTONUP:
                if (_dragging || _resizing)
                {
                    L($"[交互] 抬起 → 结束{(_dragging ? "拖动" : "缩放")}");
                    _dragging = _resizing = false;
                    ReleaseCapture();
                }
                return IntPtr.Zero;

            case WM_RBUTTONDOWN:
            {
                int x = (short)(lp.ToInt64() & 0xFFFF);
                int y = (short)((lp.ToInt64() >> 16) & 0xFFFF);
                L($"[交互] 右键 (local={x},{y}) hit={HitItem(x, y) ?? "无"} → 可弹菜单");
                return IntPtr.Zero;
            }

            case WM_KEYDOWN:
                if (wp.ToInt32() == VK_ESCAPE) { L("Esc 退出"); Environment.Exit(0); }
                break;

            case WM_ERASEBKGND:
                return new IntPtr(1); // 不擦背景，避免闪烁
        }
        return DefWindowProc(hwnd, msg, wp, lp);
    }

    static string? HitItem(int x, int y)
    {
        foreach (var (name, r) in _items)
            if (x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom) return name;
        return null;
    }
    static bool IsTitle(int x, int y) => y >= 6 && y <= 34 && x >= 6 && x <= _w - 6;

    // 诊断：采样窗口内几个点的真实命中窗口（WindowFromPoint + 类名）
    static void ProbeHitTest()
    {
        GetWindowRect(_hwnd, out var rc);
        L($"[命中诊断] 窗口屏幕矩形=({rc.Left},{rc.Top})-({rc.Right},{rc.Bottom})");
        (string tag, int lx, int ly)[] pts =
        {
            ("标题栏中心", _w / 2, 18),
            ("右下角", _w - 7, _h - 7),
            ("条目1", 60, 8 + 28 + 12),
        };
        foreach (var (tag, lx, ly) in pts)
        {
            int ax = rc.Left + lx, ay = rc.Top + ly;
            IntPtr h = WindowFromPoint(new POINT { X = ax, Y = ay });
            var cls = new System.Text.StringBuilder(256);
            GetClassName(h, cls, 256);
            bool ours = h == _hwnd;
            IntPtr root = GetAncestor(h, 2); // GA_ROOT
            var rootCls = new System.Text.StringBuilder(256);
            GetClassName(root, rootCls, 256);
            L($"[命中诊断] {tag} 屏幕=({ax},{ay}) → hwnd=0x{h.ToInt64():X} cls={cls} 是本窗={ours} root={rootCls}");
        }
    }

    // UIA 实测：离屏 WPF 条目能否被 FromPoint 命中
    static void UiaTestAtCursor(string stage)
    {
        _uiTestCount++;
        try
        {
            GetCursorPos(out var p);
            var el = AutomationElement.FromPoint(new System.Windows.Point(p.X, p.Y));
            var chain = new List<string>();
            for (int i = 0; i < 12 && el != null; i++)
            {
                chain.Add(el.Current.ControlType.ProgrammaticName + ":" + el.Current.Name);
                el = TreeWalker.ControlViewWalker.GetParent(el);
            }
            L($"[UIA#{_uiTestCount}:{stage}] FromPoint({p.X},{p.Y}) 链=" + string.Join(" > ", chain));
        }
        catch (Exception ex) { L($"[UIA#{_uiTestCount}:{stage}] 失败={ex.Message}"); }
    }

    static IntPtr LParamXY(int x, int y) => new IntPtr((y << 16) | (x & 0xFFFF));

    // 自测：直接向窗口句柄投递鼠标消息（绕开前台窗口遮挡），验证拖动/缩放逻辑本身。
    // 注意拖动/缩放的位移用 GetCursorPos 读真实光标，所以投递前先 SetCursorPos 到目标位置。
    static void SelfTestInteract()
    {
        L("[自测] === 拖动/缩放逻辑自测（直投消息，不受前台窗口影响）===");
        var saved = new POINT(); GetCursorPos(out saved);
        try
        {
            // --- 标题栏拖动：期望窗口父相对坐标 +40,+30 ---
            GetWindowRect(_hwnd, out var rc0);
            int bx = _winParentX, by = _winParentY;
            SendMessage(_hwnd, WM_LBUTTONDOWN, IntPtr.Zero, LParamXY(_w / 2, 18));
            SetCursorPos(saved.X + 40, saved.Y + 30);
            System.Threading.Thread.Sleep(30);
            SendMessage(_hwnd, WM_MOUSEMOVE, IntPtr.Zero, LParamXY(_w / 2 + 40, 48));
            SendMessage(_hwnd, WM_LBUTTONUP, IntPtr.Zero, LParamXY(_w / 2 + 40, 48));
            GetWindowRect(_hwnd, out var rc1);
            L($"[自测] 拖动 父坐标 ({bx},{by})→({_winParentX},{_winParentY}) 屏幕 ({rc0.Left},{rc0.Top})→({rc1.Left},{rc1.Top}) 期望位移(+40,+30)");

            // 复位光标
            SetCursorPos(saved.X, saved.Y);
            System.Threading.Thread.Sleep(30);

            // --- 右下角缩放：期望尺寸 +30,+20 ---
            int bw = _w, bh = _h;
            SendMessage(_hwnd, WM_LBUTTONDOWN, IntPtr.Zero, LParamXY(_w - 7, _h - 7));
            SetCursorPos(saved.X + 30, saved.Y + 20);
            System.Threading.Thread.Sleep(30);
            SendMessage(_hwnd, WM_MOUSEMOVE, IntPtr.Zero, LParamXY(_w - 7 + 30, _h - 7 + 20));
            SendMessage(_hwnd, WM_LBUTTONUP, IntPtr.Zero, LParamXY(_w - 7 + 30, _h - 7 + 20));
            L($"[自测] 缩放 {bw}x{bh} → {_w}x{_h} 期望 {bw + 30}x{bh + 20}");
            L($"[自测] 结束 dragging={_dragging} resizing={_resizing}");
        }
        finally { SetCursorPos(saved.X, saved.Y); }
    }

    static IntPtr FindDefView()
    {
        IntPtr progman = FindWindow("Progman", null);
        if (progman != IntPtr.Zero)
        {
            IntPtr direct = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (direct != IntPtr.Zero) { L($"FindDefView: Progman 直接子窗 0x{direct.ToInt64():X}"); return direct; }
            SendMessageTimeout(progman, 0x052C, IntPtr.Zero, IntPtr.Zero, 0, 1000, out _);
        }
        for (int attempt = 0; attempt < 4; attempt++)
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows((hwnd, _) =>
            {
                var cls = new System.Text.StringBuilder(256);
                GetClassName(hwnd, cls, 256);
                if (cls.ToString() == "WorkerW")
                {
                    IntPtr def = FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
                    if (def != IntPtr.Zero) { found = def; return false; }
                }
                return true;
            }, IntPtr.Zero);
            if (found != IntPtr.Zero) { L($"FindDefView: WorkerW 子窗 0x{found.ToInt64():X}"); return found; }
            System.Threading.Thread.Sleep(80);
        }
        return IntPtr.Zero;
    }

    // 构建离屏 WPF 视觉树：圆角玻璃 + 标题栏 + N 个条目
    static Grid BuildVisual(int w, int h, int count)
    {
        _items.Clear();
        var root = new Grid { Width = w, Height = h };
        var bg = new Border
        {
            CornerRadius = new CornerRadius(18),
            Background = new SolidColorBrush(Color.FromArgb(0x99, 16, 20, 28)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xE0, 120, 170, 230)),
            BorderThickness = new Thickness(1.5),
        };
        root.Children.Add(bg);
        var sp = new StackPanel { Margin = new Thickness(16, 8, 16, 8) };
        var title = new TextBlock
        {
            Text = "第二代原型 · 可拖动/缩放/点击",
            Foreground = Brushes.White, FontSize = 14,
            FontWeight = FontWeights.SemiBold, Height = 28,
            VerticalAlignment = VerticalAlignment.Center,
        };
        sp.Children.Add(title);
        // 标题栏矩形（与主项目 WM_NCHITTEST title 区对齐）
        for (int i = 0; i < count; i++)
        {
            var tb = new TextBlock
            {
                Text = $"条目 {i + 1}  ·  点我/右键试试",
                Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 220, 230, 245)),
                FontSize = 12, Height = 24, Margin = new Thickness(0, 1, 0, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Name = "Item" + (i + 1),
            };
            AutomationProperties.SetName(tb, "条目" + (i + 1));
            sp.Children.Add(tb);
            // 记录条目矩形（StackPanel 从 y=8+28 起，每项 26px）
            int iy = 8 + 28 + i * 26;
            _items.Add(($"条目{i + 1}", new Rect(16, iy, w - 32, iy + 24)));
        }
        root.Children.Add(sp);
        root.Measure(new Size(w, h));
        root.Arrange(new Rect(0, 0, w, h));
        root.UpdateLayout();
        return root;
    }

    static void EnsureDib(int w, int h)
    {
        if (_hbmp != IntPtr.Zero) { SelectObject(_memDC, IntPtr.Zero); DeleteObject(_hbmp); }
        var bi = new BITMAPINFO();
        bi.bmiHeader.biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>();
        bi.bmiHeader.biWidth = w; bi.bmiHeader.biHeight = -h; // top-down，匹配 WPF 像素顺序
        bi.bmiHeader.biPlanes = 1; bi.bmiHeader.biBitCount = 32; bi.bmiHeader.biCompression = 0;
        _hbmp = CreateDIBSection(_hdcScreen, ref bi, 0, out _bits, IntPtr.Zero, 0);
        SelectObject(_memDC, _hbmp);
    }

    static void RenderAndPush()
    {
        var rtb = new RenderTargetBitmap(_w, _h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(_visual);
        int stride = _w * 4;
        byte[] buf = new byte[stride * _h];
        rtb.CopyPixels(buf, stride, 0);
        Marshal.Copy(buf, 0, _bits, buf.Length);
        var blend = new BLENDFUNCTION { BlendOp = AC_SRC_OVER, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = AC_SRC_ALPHA };
        var size = new SIZE { CX = _w, CY = _h };
        var src = new POINT { X = 0, Y = 0 };
        bool ok = UpdateLayeredWindow(_hwnd, _hdcScreen, IntPtr.Zero, ref size, _memDC, ref src, 0, ref blend, ULW_ALPHA);
        L($"[渲染] {_w}x{_h} 条目={_items.Count} UpdateLayeredWindow={ok}");
    }

    [STAThread]
    static int Main(string[] args)
    {
        L("=== 第二代原型：离屏 WPF 视觉树 + 自绘分层桌面子窗 ===");
        _defView = FindDefView();
        if (_defView == IntPtr.Zero) { L("失败：找不到 SHELLDLL_DefView"); return 1; }

        int count = 3;
        for (int i = 0; i < args.Length; i++)
            if (args[i] == "--items" && i + 1 < args.Length) int.TryParse(args[i + 1], out count);
        int holdSec = 20;
        for (int i = 0; i < args.Length; i++)
            if (int.TryParse(args[i], out int s) && s > 0) holdSec = s;

        _w = 360; _h = 60 + count * 26;
        _visual = BuildVisual(_w, _h, count);

        IntPtr inst = GetModuleHandle(null);
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = inst, lpszClassName = "LayeredChildProbe2Class"
        };
        ushort atom = RegisterClassEx(ref wc);
        L($"RegisterClassEx atom={atom} err={Marshal.GetLastWin32Error()}");

        // 定位：主屏工作区中心 → 减去 DefView 矩形原点得到父相对坐标。
        // 注意：DefView 在双屏负坐标下原点可能是副屏左上角（第一代实测 -1920,0），
        // 用 GetWindowRect 的原点直接减即可落到主屏可见区；MapWindowPoints 会二次换算反而偏到屏外。
        var screen = System.Windows.Forms.Screen.PrimaryScreen ?? System.Windows.Forms.Screen.AllScreens[0];
        var wa = screen.WorkingArea;
        int absX = wa.Left + wa.Width / 2 - _w / 2;
        int absY = wa.Top + wa.Height / 2 - _h / 2;
        GetWindowRect(_defView, out var dr);
        int px = absX - dr.Left, py = absY - dr.Top;
        L($"定位 绝对=({absX},{absY}) DefView原点=({dr.Left},{dr.Top}) 父相对=({px},{py})");

        _hwnd = CreateWindowEx(
            WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
            "LayeredChildProbe2Class", "probe2", WS_CHILD | WS_VISIBLE,
            px, py, _w, _h, _defView, IntPtr.Zero, inst, IntPtr.Zero);
        L($"CreateWindowEx hwnd=0x{_hwnd.ToInt64():X} err={Marshal.GetLastWin32Error()} parent={GetParent(_hwnd).ToInt64():X}");
        if (_hwnd == IntPtr.Zero) { L("失败：窗口未创建"); return 1; }
        // 自适应落位：DPI 虚拟化下 DefView 原点换算不准，建窗后读实际屏幕矩形，
        // 用「目标绝对坐标 - 实际矩形」的差值再 MoveWindow 一次（子窗坐标就是父相对，差值同坐标系直接可用）。
        GetWindowRect(_hwnd, out var rcPre);
        L($"初次落位 屏幕=({rcPre.Left},{rcPre.Top}) 目标绝对=({absX},{absY})");
        if (rcPre.Left != absX || rcPre.Top != absY)
        {
            int finalPx = px + (absX - rcPre.Left), finalPy = py + (absY - rcPre.Top);
            MoveWindow(_hwnd, finalPx, finalPy, _w, _h, false);
            GetWindowRect(_hwnd, out rcPre);
            _winParentX = finalPx; _winParentY = finalPy;
            L($"修正后 屏幕=({rcPre.Left},{rcPre.Top}) 父相对=({_winParentX},{_winParentY})");
        }
        else { _winParentX = px; _winParentY = py; }
        L($"屏幕矩形=({rcPre.Left},{rcPre.Top})-({rcPre.Right},{rcPre.Bottom}) visible={IsWindowVisible(_hwnd)} exstyle=0x{GetWindowLong(_hwnd, -20):X8}");

        // 关键：分层子窗视觉上合成在 SysListView32 之上，但兄弟 z 序默认排在其后，
        // 导致鼠标 hit-test 全被覆盖全屏的桌面 ListView 吃掉（看得见、点不到）。
        // 提到 DefView 兄弟窗顶部：仍是子窗（Win+D 免疫靠"非顶层"），但鼠标先命中我们。
        SetWindowPos(_hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        L($"[提序] SetWindowPos HWND_TOP");

        _hdcScreen = GetDC(IntPtr.Zero);
        _memDC = CreateCompatibleDC(_hdcScreen);
        EnsureDib(_w, _h);
        RenderAndPush();

        // 重绘性能：连续渲染 10 次计时
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 10; i++) RenderAndPush();
        sw.Stop();
        L($"[性能] 重绘 10 次 = {sw.ElapsedMilliseconds}ms（20 条目时可加 --items 20 复测）");

        // 启动时 UIA 实测：直接测条目中心（把光标移过去再测）
        GetWindowRect(_hwnd, out var rc);
        int itemCx = rc.Left + 60, itemCy = rc.Top + 8 + 28 + 12;
        var saved = new POINT(); GetCursorPos(out saved);
        SetCursorPos(itemCx, itemCy);
        UiaTestAtCursor("启动-条目1中心");
        SetCursorPos(saved.X, saved.Y);

        ProbeHitTest();

        L($"就绪：拖标题栏/拖右下角缩放/点条目/右键；Esc 退出；{holdSec}s 后自动退出。");
        if (Array.IndexOf(args, "--selftest") >= 0) SelfTestInteract();

        var until = DateTime.Now.AddSeconds(holdSec);
        while (DateTime.Now < until)
        {
            if (PeekMessage(out var msg, IntPtr.Zero, 0, 0, PM_REMOVE))
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            else System.Threading.Thread.Sleep(16);
        }
        L($"退出。点击次数={_clickCount} UIA测试={_uiTestCount}");
        return 0;
    }

    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
}
