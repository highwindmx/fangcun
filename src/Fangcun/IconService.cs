using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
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
            string key = path + "|" + iconIndex + "|" + (small ? 1 : 0);
            if (Cache.TryGetValue(key, out var cached)) return cached;
            try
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
                            var src = Imaging.CreateBitmapSourceFromHIcon(h, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                            src.Freeze();
                            if (large[0] != IntPtr.Zero) DestroyIcon(large[0]);
                            if (smallIcons[0] != IntPtr.Zero) DestroyIcon(smallIcons[0]);
                            return Cache[key] = src;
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
                if (hr != IntPtr.Zero && fi.hIcon != IntPtr.Zero)
                {
                    var src = Imaging.CreateBitmapSourceFromHIcon(fi.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    src.Freeze();
                    DestroyIcon(fi.hIcon);
                    return Cache[key] = src;
                }
                return Cache[key] = null;
            }
            catch
            {
                return Cache[key] = null;
            }
        }
    }
}
