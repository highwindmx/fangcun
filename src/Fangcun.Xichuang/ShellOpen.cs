using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Fangcun.Xichuang
{
    /// <summary>快捷方式解析结果：真实目标 + 参数 + 工作目录 + 启动方式。</summary>
    public sealed class ShortcutTarget
    {
        public string TargetPath { get; init; } = "";
        public string Arguments { get; init; } = "";
        public string WorkingDirectory { get; init; } = "";
        public int ShowCmd { get; init; }
        /// <summary>.lnk 自定义图标路径（IconLocation）。很多快捷方式指向 pythonw.exe 这类通用 exe，
        /// 真实图标不在目标里，而在 .lnk 自身指定的 .ico —— 丢掉它就会导致图标消失。</summary>
        public string IconLocation { get; init; } = "";
        public int IconIndex { get; init; }
    }

    /// <summary>
    /// 打开文件/文件夹/快捷方式。统一经 explorer.exe 转发给 Shell 启动：
    /// 目标程序由桌面 Explorer 拉起（父进程是 explorer 而不是本进程），避免任务管理器
    /// 把目标程序整棵进程树的内存算到"方寸"名下；.lnk 的参数/工作目录/显示方式/提权（UAC）
    /// 也由 Shell 原样解析。调用方（围栏双击、栖窗归集/重开）仍通过 ResolveTarget 拿真实文件身份。
    /// </summary>
    public static class ShellOpen
    {
        private static readonly string ExplorerPath =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

        /// <summary>打开路径：交给 explorer.exe 转发给 Shell（文件关联、快捷方式、文件夹都适用）。</summary>
        public static void Open(string path)
        {
            // 带非默认显示方式（最小化/隐藏/最大化）的快捷方式不能经 explorer.exe 转发：
            // explorer 命令行打开 .lnk 时只用默认显示方式，会丢掉 .lnk 里保存的 ShowCmd
            // （实测「运行方式=最小化」的快捷方式经 explorer 转发后变成正常窗口；
            // 目标若是控制台子系统进程——如 uv venv 的 pythonw.exe 实为 CUI 启动器——就会弹出黑窗）。
            // 这类快捷方式改走隐藏的 cmd `start`：start 调 ShellExecuteEx 会沿用 .lnk 里的 ShowCmd，
            // cmd 拉起目标后立即退出，目标程序父进程已消失，内存不会算到方寸名下。
            if (IsShortcut(path))
            {
                var t = ResolveShortcut(path);
                if (t != null && t.ShowCmd != 1 /* SW_SHOWNORMAL */)
                {
                    OpenShortcutViaHiddenStart(path);
                    return;
                }
            }
            // explorer.exe 按普通命令行参数解析：路径带空格要加引号；
            // 末尾反斜杠（如 D:\）会转义收尾引号，需要先翻倍。
            string arg = path.EndsWith("\\") ? path + "\\" : path;
            Process.Start(new ProcessStartInfo(ExplorerPath, $"\"{arg}\"") { UseShellExecute = true });
        }

        private static readonly string CmdPath =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");

        /// <summary>
        /// 经隐藏的 cmd.exe 执行 `start "" "&lt;lnk&gt;"`：cmd 自身用 CREATE_NO_WINDOW 不建控制台，
        /// start 按快捷方式里保存的 ShowCmd 启动目标；cmd 随即退出，目标脱离方寸进程树。
        /// </summary>
        private static void OpenShortcutViaHiddenStart(string lnkPath)
        {
            var psi = new ProcessStartInfo(CmdPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("start");
            psi.ArgumentList.Add("");        // start 的第一个引号参数是窗口标题，空串占位
            psi.ArgumentList.Add(lnkPath);
            Process.Start(psi)?.Dispose();
        }

        /// <summary>是否 Windows 快捷方式（.lnk）。</summary>
        public static bool IsShortcut(string? path)
            => !string.IsNullOrWhiteSpace(path) && path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);

        /// <summary>把路径解析成真实目标（非快捷方式原样返回）。解析不出返回 null，由调用方决定回退。</summary>
        public static string? ResolveTarget(string? path)
            => ResolveShortcut(path)?.TargetPath;

        /// <summary>解析快捷方式的完整信息（目标/参数/图标）；非快捷方式返回 null。</summary>
        public static ShortcutTarget? ResolveShortcut(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            if (!IsShortcut(path)) return null;
            return ShortcutResolver.Resolve(path);
        }
    }

    /// <summary>
    /// 读 .lnk：IShellLink(IPersistFile) 拿 TargetPath/Arguments/WorkingDirectory/ShowCmd，
    /// IShellLinkDataList 拿 SLDF_RUNAS_USER（"以管理员身份运行"）。
    /// 该标志存在时返回 null —— 直达会静默丢掉提权，交给 Shell 按 .lnk 启动才会正常弹 UAC。
    /// </summary>
    internal static class ShortcutResolver
    {
        private const uint SLDF_RUNAS_USER = 0x00002000;

        public static ShortcutTarget? Resolve(string lnkPath)
        {
            if (string.IsNullOrWhiteSpace(lnkPath)) return null;
            if (!lnkPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return null;
            if (!File.Exists(lnkPath)) return null;

            object? com = null;
            try
            {
                com = new ShellLink();
                var link = (IShellLinkW)com;
                ((IPersistFile)link).Load(lnkPath, 0 /* STGM_READ */);

                var sb = new StringBuilder(1024);
                link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
                string target = Environment.ExpandEnvironmentVariables(sb.ToString());
                if (string.IsNullOrWhiteSpace(target)) return null;
                if (!File.Exists(target) && !Directory.Exists(target)) return null;   // 目标不在了 → 交给 Shell

                if (HasRunAsAdmin(link)) return null;

                sb.Clear(); link.GetArguments(sb, sb.Capacity); string args = sb.ToString();
                sb.Clear(); link.GetWorkingDirectory(sb, sb.Capacity); string wd = sb.ToString();
                if (string.IsNullOrWhiteSpace(wd) || !Directory.Exists(wd))
                    wd = Path.GetDirectoryName(target) ?? "";
                link.GetShowCmd(out int showCmd);

                // 自定义图标：.lnk 的 IconLocation 可以是绝对路径、相对路径或环境变量。
                // 只保留磁盘上真实存在的，取不到就交给调用方回退目标图标。
                sb.Clear(); link.GetIconLocation(sb, sb.Capacity, out int iconIdx);
                string icon = Environment.ExpandEnvironmentVariables(sb.ToString()).Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(icon))
                {
                    if (!Path.IsPathRooted(icon))
                        icon = Path.Combine(Path.GetDirectoryName(lnkPath) ?? "", icon);
                    if (!File.Exists(icon)) icon = "";
                }

                return new ShortcutTarget
                {
                    TargetPath = target,
                    Arguments = args,
                    WorkingDirectory = wd,
                    ShowCmd = showCmd,
                    IconLocation = icon,
                    IconIndex = iconIdx
                };
            }
            catch { return null; }
            finally
            {
                if (com != null) { try { Marshal.ReleaseComObject(com); } catch { } }
            }
        }

        private static bool HasRunAsAdmin(IShellLinkW link)
        {
            try
            {
                if (link is IShellLinkDataList dl)
                {
                    dl.GetFlags(out uint flags);
                    return (flags & SLDF_RUNAS_USER) != 0;
                }
            }
            catch { }
            return false;
        }

        [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLink { }

        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
            void GetHotkey(out short pwHotkey);
            void SetHotkey(short wHotkey);
            void GetShowCmd(out int piShowCmd);
            void SetShowCmd(int iShowCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
            void Resolve(IntPtr hwnd, uint fFlags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }

        // 只用到 GetFlags：判断快捷方式是否带「以管理员身份运行」
        [ComImport, Guid("45e2b4ae-b1c3-11d0-b92f-00a0c90312e1"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkDataList
        {
            void AddDataBlock(IntPtr pDataBlock);
            void CopyDataBlock(uint dwSig, out IntPtr ppDataBlock);
            void RemoveDataBlock(uint dwSig);
            void GetFlags(out uint pdwFlags);
            void SetFlags(uint dwFlags);
        }

        [ComImport, Guid("0000010b-0000-0000-C000-000000000046"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPersistFile
        {
            void GetClassID(out Guid pClassID);
            [PreserveSig] int IsDirty();
            void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
            void Save([MarshalAs(UnmanagedType.LPWStr)] string? pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
            void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
            void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
        }
    }
}
