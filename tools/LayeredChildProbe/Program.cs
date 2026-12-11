// 最小原型：验证「桌面 SHELLDLL_DefView 的 WS_CHILD 子窗 + WS_EX_LAYERED + UpdateLayeredWindow」
// 能否 (1) 显示圆角半透明玻璃（不被黑底吞）(2) Win+D 后保留（天然免疫，子窗不属于顶层）。
// 完全绕开 WPF：不用 Window/AllowsTransparency/HwndSource，纯 Win32 建窗 + GDI+ 画位图自推。
// 只验证机制，不做任何产品集成；现有 src/Fangcun 一行不动。

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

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

    // ---- 结构体 ----
    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int CX, CY; public SIZE(int cx, int cy) { CX = cx; CY = cy; } }
    [StructLayout(LayoutKind.Sequential)]
    struct BLENDFUNCTION
    {
        public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;   // 标准 WNDCLASSEX 必有此字段，漏掉会导致 cbSize 错位 → err=87
        public string lpszClassName;
        public IntPtr hIconSm;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam, lParam;
        public uint time;
        public POINT pt;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; }

    // ---- P/Invoke ----
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string? cls, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? name);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
    delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateWindowEx(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")] static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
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

    const int GWL_EXSTYLE = -20;
    const uint PM_REMOVE = 0x0001;
    const uint WM_KEYDOWN = 0x0100;
    const uint VK_ESCAPE = 0x1B;

    static readonly System.Text.StringBuilder Log = new();
    static void L(string s)
    {
        Log.AppendLine($"[{DateTime.Now:HH:mm:ss.fff}] {s}");
        Console.WriteLine(s);
        try { System.IO.File.WriteAllText(LogPath, Log.ToString()); } catch { }
    }
    static string LogPath => System.IO.Path.Combine(AppContext.BaseDirectory, "probe.log");

    // 找桌面 SHELLDLL_DefView（与主项目 FindDefView 同逻辑）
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

    // 画一张 32bpp ARGB 位图：圆角半透明玻璃 + 文字，返回 DIB 的 HBITMAP 与像素指针
    static IntPtr BuildGlassBitmap(IntPtr screenDC, int w, int h, out IntPtr bits)
    {
        // GDI+ 源位图（预乘 alpha 后拷进 DIB）
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int r = 22;
            using var path = new GraphicsPath();
            path.AddArc(0, 0, r, r, 180, 90);
            path.AddArc(w - r, 0, r, r, 270, 90);
            path.AddArc(w - r, h - r, r, r, 0, 90);
            path.AddArc(0, h - r, r, r, 90, 90);
            path.CloseFigure();
            using var brush = new SolidBrush(Color.FromArgb(0x99, 16, 20, 28)); // ~60% 深色玻璃
            g.FillPath(brush, path);
            using var pen = new Pen(Color.FromArgb(0xE0, 120, 170, 230), 1.5f);
            g.DrawPath(pen, path);
            using var font = new Font("Microsoft YaHei", 14f);
            g.DrawString("圆角玻璃子窗测试", font, Brushes.White, new RectangleF(16, 18, w - 32, 40));
            using var font2 = new Font("Microsoft YaHei", 10f);
            g.DrawString("Win+D 后应仍在 · Esc 退出", font2, Brushes.White, new RectangleF(16, 52, w - 32, 40));
        }

        // DIB section（top-down BGRA）
        var bi = new BITMAPINFO();
        bi.bmiHeader.biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>();
        bi.bmiHeader.biWidth = w;
        bi.bmiHeader.biHeight = -h;
        bi.bmiHeader.biPlanes = 1;
        bi.bmiHeader.biBitCount = 32;
        bi.bmiHeader.biCompression = 0;
        IntPtr hbmp = CreateDIBSection(screenDC, ref bi, 0, out bits, IntPtr.Zero, 0);

        // GDI+ 像素 -> 预乘 alpha -> DIB
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = w * 4;
            byte[] row = new byte[stride];
            for (int y = 0; y < h; y++)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, stride);
                for (int x = 0; x < stride; x += 4)
                {
                    byte b = row[x], g2 = row[x + 1], rr = row[x + 2], a = row[x + 3];
                    if (a == 0) { row[x] = row[x + 1] = row[x + 2] = 0; continue; }
                    row[x] = (byte)(b * a / 255);
                    row[x + 1] = (byte)(g2 * a / 255);
                    row[x + 2] = (byte)(rr * a / 255);
                }
                Marshal.Copy(row, 0, IntPtr.Add(bits, y * stride), stride);
            }
        }
        finally { bmp.UnlockBits(data); }
        return hbmp;
    }

    delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
    // 静态持有委托，防止 GC 回收后函数指针失效
    static readonly WndProcDelegate _wndProcDelegate = WndProc;
    static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp) => DefWindowProc(hwnd, msg, wp, lp);

    [STAThread]
    static int Main(string[] args)
    {
        L("=== 桌面子窗分层玻璃原型 ===");
        IntPtr defView = FindDefView();
        if (defView == IntPtr.Zero) { L("失败：找不到 SHELLDLL_DefView"); return 1; }

        IntPtr inst = GetModuleHandle(null);
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            style = 0,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = inst,
            hCursor = IntPtr.Zero,
            hbrBackground = IntPtr.Zero,
            lpszClassName = "LayeredChildProbeClass"
        };
        L($"注册参数 cbSize={wc.cbSize} inst=0x{inst.ToInt64():X} wndProc=0x{wc.lpfnWndProc.ToInt64():X} cls='{wc.lpszClassName}'");
        ushort atom = RegisterClassEx(ref wc);
        int regErr = Marshal.GetLastWin32Error();
        L($"RegisterClassEx atom={atom} err={regErr} (1410=类已存在, 87=参数错)");

        const int w = 360, h = 150;
        // 子窗坐标相对父窗客户区。DefView 在双屏负坐标环境下原点可能是副屏左上角，
        // 用主屏工作区中心换算，确保玻璃出现在主屏看得见的地方。
        var screen = System.Windows.Forms.Screen.PrimaryScreen ?? System.Windows.Forms.Screen.AllScreens[0];
        var wa = screen.WorkingArea;
        int absX = wa.Left + wa.Width / 2 - w / 2;
        int absY = wa.Top + wa.Height / 2 - h / 2;
        // DefView 客户区原点取父窗矩形左上角，把主屏绝对坐标换算成父相对坐标。
        int px = absX, py = absY;
        GetWindowRect(defView, out var dr);
        px -= dr.Left; py -= dr.Top;
        L($"定位 主屏中心绝对=({absX},{absY}) DefView原点=({dr.Left},{dr.Top}) 父相对=({px},{py})");
        IntPtr hwnd = CreateWindowEx(
            WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
            "LayeredChildProbeClass", "probe",
            WS_CHILD | WS_VISIBLE,
            px, py, w, h,
            defView, IntPtr.Zero, inst, IntPtr.Zero);
        L($"CreateWindowEx hwnd=0x{hwnd.ToInt64():X} err={Marshal.GetLastWin32Error()} parentValid={IsWindow(defView)}");

        IntPtr actualParent = GetParent(hwnd);
        L($"GetParent=0x{actualParent.ToInt64():X} (期望 0x{defView.ToInt64():X}) 匹配={actualParent == defView}");
        int exstyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        L($"GetWindowLong(GWL_EXSTYLE)=0x{exstyle:X8} WS_EX_LAYERED={(exstyle & 0x80000) != 0}");
        L($"IsWindowVisible={IsWindowVisible(hwnd)}");

        IntPtr screenDC = GetDC(IntPtr.Zero);
        IntPtr hbmp = BuildGlassBitmap(screenDC, w, h, out IntPtr bits);
        IntPtr memDC = CreateCompatibleDC(screenDC);
        IntPtr oldObj = SelectObject(memDC, hbmp);

        var blend = new BLENDFUNCTION { BlendOp = AC_SRC_OVER, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = AC_SRC_ALPHA };
        // pptDst=NULL：保持窗口当前位置（由 CreateWindowEx 的子窗坐标决定），避免坐标二次换算错位。
        var psize = new SIZE(w, h);
        var ptSrc = new POINT(0, 0);
        bool ok = UpdateLayeredWindow(hwnd, screenDC, IntPtr.Zero, ref psize, memDC, ref ptSrc, 0, ref blend, ULW_ALPHA);
        L($"UpdateLayeredWindow={ok} (err={Marshal.GetLastWin32Error()})");

        if (GetWindowRect(hwnd, out var rc))
            L($"GetWindowRect=({rc.Left},{rc.Top})-({rc.Right},{rc.Bottom})");

        L("就绪：看主屏是否出现圆角半透明玻璃；按 Win+D 后应仍在；Esc 退出。");

        // 消息循环：Esc 退出，或命令行指定的秒数后自动退出（便于自动化诊断不残留进程）
        int holdSec = args.Length > 0 && int.TryParse(args[0], out int s) ? s : 0;
        var until = holdSec > 0 ? DateTime.Now.AddSeconds(holdSec) : DateTime.MaxValue;
        while (DateTime.Now < until)
        {
            if (PeekMessage(out var msg, IntPtr.Zero, 0, 0, PM_REMOVE))
            {
                if (msg.message == WM_KEYDOWN && msg.wParam.ToInt32() == VK_ESCAPE) break;
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            else System.Threading.Thread.Sleep(16);
        }

        // 清理
        SelectObject(memDC, oldObj);
        DeleteObject(hbmp);
        DeleteDC(memDC);
        ReleaseDC(IntPtr.Zero, screenDC);
        L("退出。");
        return 0;
    }
}
