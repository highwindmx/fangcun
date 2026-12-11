// 最小截图工具：Win32 BitBlt → 24bpp BMP。零外部依赖。
// 用法：ScreenShot.exe x y w h out.bmp
using System.Runtime.InteropServices;

if (args.Length > 0 && args[0] == "--dpi-aware")
{
    bool ok = Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
    args = args[1..];
    Console.WriteLine($"[DPI] PMv2 => {ok}");
}

if (args.Length < 5)
{
    Console.WriteLine("用法: ScreenShot.exe x y w h out.bmp");
    return;
}

int x = int.Parse(args[0]), y = int.Parse(args[1]), w = int.Parse(args[2]), h = int.Parse(args[3]);
string outPath = args[4];

IntPtr screenDc = Native.GetDC(IntPtr.Zero);
IntPtr memDc = Native.CreateCompatibleDC(screenDc);
IntPtr hBmp = Native.CreateCompatibleBitmap(screenDc, w, h);
IntPtr oldObj = Native.SelectObject(memDc, hBmp);

const int SRCCOPY = 0x00CC0020;
const int CAPTUREBLT = 0x40000000;
Native.BitBlt(memDc, 0, 0, w, h, screenDc, x, y, SRCCOPY | CAPTUREBLT);

int stride = ((w * 3 + 3) / 4) * 4;
int imgSize = stride * h;
byte[] bits = new byte[imgSize];

var bmi = new BITMAPINFO
{
    bmiHeader = new BITMAPINFOHEADER
    {
        biSize = 40,
        biWidth = w,
        biHeight = -h,      // 负值 = 自上而下
        biPlanes = 1,
        biBitCount = 24,
        biCompression = 0,
        biSizeImage = (uint)imgSize,
    }
};
Native.GetDIBits(memDc, hBmp, 0, (uint)h, bits, ref bmi, 0);

Native.SelectObject(memDc, oldObj);
Native.DeleteObject(hBmp);
Native.DeleteDC(memDc);
Native.ReleaseDC(IntPtr.Zero, screenDc);

// 写 BMP
int fileSize = 14 + 40 + imgSize;
using (var fs = File.Create(outPath))
using (var bw = new BinaryWriter(fs))
{
    bw.Write((byte)'B'); bw.Write((byte)'M');
    bw.Write(fileSize);
    bw.Write(0);
    bw.Write(14 + 40);
    bw.Write(40);
    bw.Write(w);
    bw.Write(-h);
    bw.Write((short)1);
    bw.Write((short)24);
    bw.Write(0);
    bw.Write(imgSize);
    bw.Write(2835); bw.Write(2835);
    bw.Write(0); bw.Write(0);
    bw.Write(bits, 0, imgSize);
}
Console.WriteLine($"saved {outPath} {w}x{h}");

[StructLayout(LayoutKind.Sequential)]
struct BITMAPINFOHEADER
{
    public int biSize;
    public int biWidth;
    public int biHeight;
    public short biPlanes;
    public short biBitCount;
    public int biCompression;
    public uint biSizeImage;
    public int biXPelsPerMeter;
    public int biYPelsPerMeter;
    public int biClrUsed;
    public int biClrImportant;
}

[StructLayout(LayoutKind.Sequential)]
struct BITMAPINFO
{
    public BITMAPINFOHEADER bmiHeader;
    public uint bmiColors;
}

static partial class Native
{
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] public static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines, byte[] bits, ref BITMAPINFO bmi, uint usage);
}
