using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Fangcun
{
    /// <summary>
    /// 抽取真实文件/快捷方式自身的图标（只读，不触碰桌面壳）。
    /// 优先取真实文件图标；失败（如 OneDrive 占位/未同步/路径不可达）则按扩展名+类型回退到系统注册图标，
    /// 保证任何条目都有正确的类型图标，而不是空白。
    /// </summary>
    internal static class IconService
    {
        private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new();

        // 内存缓存上限：key 含 mtime，文件每次变动都会新增一条，旧 ImageSource 永不释放。
        // 按访问序号淘汰最旧的一半（约 256→128），避免长期运行无界增长。
        private const int MaxCacheEntries = 256;
        private static readonly ConcurrentDictionary<string, long> CacheHits = new();
        private static long _cacheTick;

        private static void TrimCacheIfNeeded()
        {
            if (Cache.Count <= MaxCacheEntries) return;
            var oldest = CacheHits.OrderBy(x => x.Value)
                .Take(Cache.Count / 2).Select(x => x.Key).ToArray();
            foreach (var key in oldest)
            {
                Cache.TryRemove(key, out _);
                CacheHits.TryRemove(key, out _);
            }
        }

        private static ImageSource? CacheIcon(string key, ImageSource? value)
        {
            Cache[key] = value;
            CacheHits[key] = Interlocked.Increment(ref _cacheTick);
            TrimCacheIfNeeded();
            return value;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
            public string szTypeName;
        }

        private const uint SHGFI_ICON = 0x100;
        private const uint SHGFI_LARGEICON = 0x0;
        private const uint SHGFI_SMALLICON = 0x1;
        private const uint SHGFI_USEFILEATTRIBUTES = 0x10;

        private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
        private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;

        [DllImport("shell32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbSizeFileInfo, uint uFlags);

        [DllImport("shell32.dll", CharSet = CharSet.Auto)]
        private static extern uint ExtractIconEx(string lpszFile, int nIconIndex, IntPtr[]? phIconLarge, IntPtr[]? phIconSmall, uint nIcons);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public static ImageSource? GetIcon(string path, int iconIndex = -1, bool small = false)
        {
            if (string.IsNullOrEmpty(path)) return null;
            // 加入文件修改时间：快捷方式换目标/图标内容更新后（同一路径）缓存自动失效，
            // 与 EnsureIconFile 的 mtime 口径一致，避免围栏内一直显示旧图标
            string stamp = "";
            try { if (File.Exists(path)) stamp = File.GetLastWriteTimeUtc(path).Ticks.ToString("x"); } catch { }
            string key = path + "|" + iconIndex + "|" + (small ? 1 : 0) + "|" + stamp;
            if (Cache.TryGetValue(key, out var cached))
            {
                CacheHits[key] = Interlocked.Increment(ref _cacheTick);
                return cached;
            }
            try
            {
                IntPtr h = GetHIcon(path, iconIndex, small);
                if (h == IntPtr.Zero) return CacheIcon(key, (ImageSource?)null);
                try
                {
                    var src = Imaging.CreateBitmapSourceFromHIcon(h, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    src.Freeze();
                    return CacheIcon(key, src);
                }
                finally { DestroyIcon(h); }
            }
            catch
            {
                return CacheIcon(key, (ImageSource?)null);
            }
        }

        /// <summary>
        /// 取出 HICON（调用方负责 DestroyIcon）。
        /// <paramref name="iconIndex"/> ≥ 0 时走 ExtractIconEx 取资源里的指定索引（.ico / DLL / exe）；
        /// 否则走 SHGetFileInfo 取该路径"在资源管理器里显示的样子"——.lnk 会带上它自己的自定义图标。
        /// </summary>
        private static IntPtr GetHIcon(string path, int iconIndex, bool small)
        {
            // 0) .lnk 指定的图标资源（.ico / DLL / exe + 索引）：SHGetFileInfo 拿不到指定索引，
            //    必须用 ExtractIconEx。pythonw.exe 这类通用目标的快捷方式全靠这一路。
            if (iconIndex >= 0 && File.Exists(path))
            {
                var large = new IntPtr[1];
                var smallIcons = new IntPtr[1];
                if (ExtractIconEx(path, iconIndex, large, smallIcons, 1) > 0)
                {
                    IntPtr h = small ? smallIcons[0] : large[0];
                    if (h == IntPtr.Zero) h = small ? large[0] : smallIcons[0];
                    if (h != IntPtr.Zero)
                    {
                        // 释放没被选中的另一路，避免句柄泄漏
                        if (h != large[0] && large[0] != IntPtr.Zero) DestroyIcon(large[0]);
                        if (h != smallIcons[0] && smallIcons[0] != IntPtr.Zero) DestroyIcon(smallIcons[0]);
                        return h;
                    }
                    if (large[0] != IntPtr.Zero) DestroyIcon(large[0]);
                    if (smallIcons[0] != IntPtr.Zero) DestroyIcon(smallIcons[0]);
                }
            }

            var fi = new SHFILEINFO();
            uint flags = SHGFI_ICON | (small ? SHGFI_SMALLICON : SHGFI_LARGEICON);
            // 1) 真实文件/目录图标
            IntPtr hr = SHGetFileInfo(path, 0, ref fi, (uint)Marshal.SizeOf<SHFILEINFO>(), flags);
            // 2) 失败则按扩展名+类型取系统注册图标（不访问磁盘，对 OneDrive 占位文件也有效）
            if (hr == IntPtr.Zero || fi.hIcon == IntPtr.Zero)
            {
                bool isDir = Directory.Exists(path) || (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.Directory) != 0);
                uint attr = isDir ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
                hr = SHGetFileInfo(path, attr, ref fi, (uint)Marshal.SizeOf<SHFILEINFO>(), flags | SHGFI_USEFILEATTRIBUTES);
            }
            return (hr != IntPtr.Zero && fi.hIcon != IntPtr.Zero) ? fi.hIcon : IntPtr.Zero;
        }

        /// <summary>
        /// 取 WinForms 菜单可用的位图（与 GetIcon 同一套取图规则）。
        /// 调用方负责不再使用后释放；快收菜单会在进程内缓存这些小位图，避免每次弹出都重新抽取。
        /// </summary>
        public static System.Drawing.Bitmap? GetBitmap(string path, int iconIndex = -1, bool small = true)
        {
            if (string.IsNullOrEmpty(path)) return null;
            IntPtr h = GetHIcon(path, iconIndex, small);
            if (h == IntPtr.Zero) return null;
            try
            {
                using var icon = System.Drawing.Icon.FromHandle(h);
                return icon.ToBitmap();
            }
            catch
            {
                return null;
            }
            finally
            {
                DestroyIcon(h);
            }
        }

        // ---------- 任务栏跳转列表用的图标文件缓存 ----------
        // JumpTask.IconResourcePath 只认"图标资源文件"(exe/dll/ico)，不能直接吃 ImageSource，
        // 也不能指向 .lnk（Shell 不会解析）。这里把图标抽成 .ico 落到缓存目录，路径稳定可复用。
        private static readonly string IconDir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Fangcun", "icons");

        /// <summary>
        /// 把 <paramref name="path"/> 的图标（可指定资源索引）导出成一个 .ico 缓存文件并返回其绝对路径。
        /// 同一路径 + 索引 + 文件修改时间只导一次；失败返回 null（调用方不要设置 IconResourcePath）。
        /// </summary>
        // 缓存清理：以 mtime 为 key 会让快捷方式每次改动留下一个旧 ico，长期累积。
        // 保守起见只删超过 60 天未访问的，且每次调用最多触发一次扫描（每小时），
        // 避免误刚删正在用的图标（正在用的修改时间一定很近）。
        private static DateTime _lastCacheSweep = DateTime.MinValue;
        private static readonly TimeSpan CacheSweepInterval = TimeSpan.FromHours(1);
        private static readonly TimeSpan CacheMaxAge = TimeSpan.FromDays(60);

        private static void SweepStaleIcons()
        {
            try
            {
                if (DateTime.Now - _lastCacheSweep < CacheSweepInterval) return;
                _lastCacheSweep = DateTime.Now;
                if (!Directory.Exists(IconDir)) return;
                var cutoff = DateTime.Now - CacheMaxAge;
                foreach (var f in Directory.EnumerateFiles(IconDir, "*.ico"))
                {
                    try { if (File.GetLastWriteTime(f) < cutoff) File.Delete(f); } catch { }
                }
            }
            catch { }
        }

        public static string? EnsureIconFile(string path, int iconIndex = -1)
        {
            if (string.IsNullOrEmpty(path)) return null;
            SweepStaleIcons();
            try
            {
                // 用修改时间参与键：快捷方式换了图标/目标后 mtime 变化，缓存自动失效
                string stamp = "na";
                try
                {
                    if (File.Exists(path)) stamp = File.GetLastWriteTimeUtc(path).Ticks.ToString("x");
                    else if (Directory.Exists(path)) stamp = "dir";
                }
                catch { }

                // icov2 前缀 = 导出格式版本；格式升级后旧缓存自动失效，不会被复用
                string file = Path.Combine(IconDir, Hash("icov2|" + path + "|" + iconIndex + "|" + stamp) + ".ico");
                if (File.Exists(file) && new FileInfo(file).Length > 0) return file;

                IntPtr h = GetHIcon(path, iconIndex, small: false);
                if (h == IntPtr.Zero) return null;
                try
                {
                    Directory.CreateDirectory(IconDir);
                    if (!Write32bppIco(file, h)) return null;
                }
                finally { DestroyIcon(h); }
                return (File.Exists(file) && new FileInfo(file).Length > 0) ? file : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 把 HICON 写成标准 32bpp BMP 帧的 .ico。
        /// 不用 Icon.Save：它会按图标自身的位深原样序列化（实测拿到的 48px 帧是 4bpp，
        /// 反解出来颜色明显失真）；走 WPF 的 HICON→BitmapSource 和围栏内显示用同一份像素，
        /// 再自己拼 ICO 容器，保证颜色/透明度和围栏里看到的一模一样，且兼容性最好。
        /// </summary>
        private static bool Write32bppIco(string file, IntPtr hIcon)
        {
            BitmapSource src = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            int w = src.PixelWidth, h = src.PixelHeight;
            if (w <= 0 || h <= 0) return false;

            var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            conv.Freeze();
            int stride = w * 4;
            var pixels = new byte[stride * h];
            conv.CopyPixels(pixels, stride, 0);

            int maskStride = ((w + 31) / 32) * 4;   // AND 掩码每行按 4 字节对齐
            int maskBytes = maskStride * h;
            int xorBytes = stride * h;

            using var fs = new FileStream(file, FileMode.Create, FileAccess.Write);
            using var bw = new BinaryWriter(fs);
            // ICONDIR
            bw.Write((ushort)0); bw.Write((ushort)1); bw.Write((ushort)1);
            // ICONDIRENTRY（宽高 256 记作 0）
            bw.Write((byte)(w >= 256 ? 0 : w));
            bw.Write((byte)(h >= 256 ? 0 : h));
            bw.Write((byte)0); bw.Write((byte)0);
            bw.Write((ushort)1); bw.Write((ushort)32);
            bw.Write((uint)(40 + xorBytes + maskBytes));
            bw.Write((uint)22);
            // BITMAPINFOHEADER
            bw.Write((uint)40);
            bw.Write(w);
            bw.Write(h * 2);            // 高度含 AND 掩码，故为 2 倍
            bw.Write((ushort)1);
            bw.Write((ushort)32);
            bw.Write((uint)0);          // BI_RGB
            bw.Write((uint)xorBytes);
            bw.Write(0); bw.Write(0); bw.Write((uint)0); bw.Write((uint)0);
            // 像素自下而上，BGRA
            for (int y = h - 1; y >= 0; y--) bw.Write(pixels, y * stride, stride);
            // AND 掩码全 0：真实透明度交给 alpha 通道
            bw.Write(new byte[maskBytes]);
            bw.Flush();
            return true;
        }

        private static string Hash(string s)
        {
            using var sha = SHA1.Create();
            var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(s));
            return Convert.ToHexString(bytes, 0, 8).ToLowerInvariant();
        }
    }
}
