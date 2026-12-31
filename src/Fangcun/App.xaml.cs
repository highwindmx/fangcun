using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Shell;
using Microsoft.Win32;

namespace Fangcun
{
    public partial class App : System.Windows.Application
    {
        public static AppConfig Config { get; private set; } = new();

        private static NotifyIcon? _tray;
        private static TaskbarDrawerWindow? _drawer;
        // 每秒一次的守卫：桌面输入自愈 + 分层围栏交互粘滞复位（详见 DesktopGuard / FenceSurface.Watchdog）
        private static System.Windows.Threading.DispatcherTimer? _guardTimer;
        // 退出中标记：抽屉窗口点 X 只最小化，只有真的退出才允许 Close
        public static bool IsShuttingDown { get; private set; }
        private static Mutex? _mutex;
        private static bool _ownsMutex;

        // 所有存活围栏窗口实例（用于托盘"隐藏/显示所有围栏"）
        private static readonly List<FenceWindow> _windows = new();
        public static void RegisterWindow(FenceWindow w) { lock (_windows) if (!_windows.Contains(w)) _windows.Add(w); }
        public static void UnregisterWindow(FenceWindow w) { lock (_windows) _windows.Remove(w); }
        private static FenceWindow[] SnapshotWindows() { lock (_windows) return _windows.ToArray(); }

        // 快收唤出会激活桌面：owner=桌面的「置底」围栏会被 Windows 连带抬到普通窗口之上（浮起）。
        // 根治办法（2026-12-11）：判定桌面双击的那一刻【同步】摘掉 Bottom 围栏的桌面 owner，
        // 桌面激活时围栏已不"属于桌面"→ 不浮起；菜单关闭后恢复 owner 重新获得 Win+D 免疫。
        // 摘/恢复都由【围栏自己】执行（快收只广播），置顶/窗口模式放过。
        // 摘 owner 必须在全局鼠标钩子内、消息送达桌面之前调用，故用同步事件。
        public static event Action? FavoritesOwnerDetach;
        public static event Action? FavoritesOwnerRestore;
        public static void NotifyFavoritesOwnerDetach()
        {
            try { FavoritesOwnerDetach?.Invoke(); } catch { }
        }
        public static void NotifyFavoritesOwnerRestore()
        {
            try { FavoritesOwnerRestore?.Invoke(); } catch { }
        }

        // 全局低级鼠标钩子：全进程只装一个，遍历所有围栏判定"点击是否在围栏外"。
        // 原实现每个 FenceWindow 各自装一个 WH_MOUSE_LL，7 个围栏 = 7 条钩子串在链上，
        // 每次鼠标按下都要穿过 7 次托管回调，既费 CPU 又拖慢整个系统的输入响应。
        private static NativeMethods.HookProc? _mouseProc;
        private static IntPtr _mouseHook = IntPtr.Zero;

        private static void InstallGlobalMouseHook()
        {
            if (_mouseHook != IntPtr.Zero) return;
            _mouseProc = MouseHookProc;
            _mouseHook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_MOUSE_LL, _mouseProc,
                NativeMethods.GetModuleHandle(null), 0);
        }

        private static void UninstallGlobalMouseHook()
        {
            if (_mouseHook == IntPtr.Zero) return;
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
            _mouseProc = null;
        }

        // 全局低级键盘钩子（与鼠标钩子同一进程单例）：
        //  1) Win+D：系统把 owner=桌面的置底围栏连带抬到普通窗口之上（浮起）。检测到后
        //     延迟一点等系统处理完，再让围栏【同栈原子重挂 owner】回到桌面 z 带。
        //     这里只广播，重挂由围栏自己执行；不做 SendToBack（事后压 z 序会闪且牵连菜单）。
        //  2) ESC：快收菜单 AutoClose=false 后不响应 ESC，由这里统一关菜单。
        private static NativeMethods.HookProc? _keyboardProc;
        private static IntPtr _keyboardHook = IntPtr.Zero;
        private static bool _winKeyDown;
        private static int _winDSeq;

        private static void InstallGlobalKeyboardHook()
        {
            if (_keyboardHook != IntPtr.Zero) return;
            _keyboardProc = KeyboardHookProc;
            _keyboardHook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_KEYBOARD_LL, _keyboardProc,
                NativeMethods.GetModuleHandle(null), 0);
            if (_keyboardHook == IntPtr.Zero)
                Log($"全局键盘钩子安装失败：Win32Error={Marshal.GetLastWin32Error()}");
            else
                Log("全局键盘钩子已启用（Win+D 重挂 owner / ESC 关快收菜单）");
        }

        private static void UninstallGlobalKeyboardHook()
        {
            if (_keyboardHook == IntPtr.Zero) return;
            NativeMethods.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
            _keyboardProc = null;
        }

        private static IntPtr KeyboardHookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && _keyboardHook != IntPtr.Zero)
            {
                int msg = wParam.ToInt32();
                if (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN
                    || msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP)
                {
                    try
                    {
                        var kb = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                        bool down = msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN;
                        int vk = (int)kb.vkCode;
                        if (vk == NativeMethods.VK_LWIN || vk == NativeMethods.VK_RWIN)
                        {
                            _winKeyDown = down;
                        }
                        else if (down && vk == NativeMethods.VK_D && _winKeyDown)
                        {
                            // 钩子在 Win+D 到达 shell 之前抢到；此时重挂会被 shell 随后的处理覆盖。
                            // 延迟到 shell 处理完（防抖取最后一次），再让围栏重挂 owner。
                            int seq = Interlocked.Increment(ref _winDSeq);
                            _ = System.Threading.Tasks.Task.Run(async () =>
                            {
                                await System.Threading.Tasks.Task.Delay(WinDReseatDelayMs);
                                if (seq != Volatile.Read(ref _winDSeq)) return;
                                var app = System.Windows.Application.Current;
                                if (app == null) return;
                                await app.Dispatcher.BeginInvoke(new Action(() =>
                                {
                                    if (seq != Volatile.Read(ref _winDSeq)) return;
                                    Log("[WinD] Win+D 后重挂 Bottom 围栏 owner");
                                    foreach (var w in SnapshotWindows())
                                    {
                                        try { w.ReseatOwnerAfterWinD(); } catch { }
                                    }
                                }), System.Windows.Threading.DispatcherPriority.Background);
                            });
                        }
                        else if (down && vk == NativeMethods.VK_ESCAPE)
                        {
                            // 快收菜单 + 围栏菜单都在这里收口（两者都不会自己响应 ESC）
                            FavoritesMenu.CloseMenuFromEscape();
                            MenuDismisser.CloseIfOpen();
                        }
                    }
                    catch { }
                }
            }
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        // Win+D 后围栏重挂 owner 的延迟（毫秒）：等 shell 完成显示/恢复动画再动 z 带。
        internal const int WinDReseatDelayMs = 420;

        private static IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && _mouseHook != IntPtr.Zero)
            {
                int msg = wParam.ToInt32();
                if (msg == NativeMethods.WM_LBUTTONDOWN || msg == NativeMethods.WM_RBUTTONDOWN
                    || msg == NativeMethods.WM_MBUTTONDOWN)
                {
                    // 围栏菜单（WinForms ContextMenuStrip）：WPF 泵下没有“点外部关闭”，
                    // 这里统一收口——任何非菜单处的按下（桌面、其他围栏、任务栏、托盘）都让菜单消失。
                    NativeMethods.GetCursorPos(out var physicalPt);
                    MenuDismisser.CloseIfClickOutside(physicalPt.X, physicalPt.Y);

                    if (msg == NativeMethods.WM_LBUTTONDOWN || msg == NativeMethods.WM_RBUTTONDOWN)
                    {
                        // 坐标源铁律：app.manifest 已声明 PerMonitorV2，全进程统一物理像素；
                        // GetCursorPos 与 GetWindowRect / 钩子 pt 同系，可直接比较（勿按旧说法把钩子 pt 当逻辑坐标）。
                        foreach (var w in SnapshotWindows())
                            w.ClearSelectionIfOutside(physicalPt.X, physicalPt.Y);
                        // 分层围栏（置底模式）同一个判定入口：点围栏外就清选中
                        if (Config.UseLayeredBottomFence)
                            AppLayered.ClearSelectionOutside(physicalPt.X, physicalPt.Y);
                    }
                }
            }
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        // 托盘"隐藏/显示所有围栏"：状态一律从窗口【实际可见性】派生，不另存布尔。
        // 之前用单一 _allHidden 标志，而左键任务栏(ToggleDrawerFencesVisibility)、新建围栏都会
        // 改变实际显隐却不更新它，导致文案与真实状态矛盾（写着"显示所有围栏"却已有围栏可见）。
        private static void UpdateToggleAllItem(ToolStripMenuItem item)
        {
            var wins = SnapshotWindows();
            int n = wins.Length + (Config.UseLayeredBottomFence ? AppLayered.SurfaceCount : 0);
            item.Enabled = n > 0;
            bool anyVisible = wins.Any(w => w.IsDesktopVisible)
                              || (Config.UseLayeredBottomFence && AppLayered.AnyVisible);
            bool allHidden = n > 0 && !anyVisible;
            item.Text = allHidden ? $"显示所有围栏（{n}）" : $"隐藏所有围栏（{n}）";
            item.Checked = allHidden;
        }

        private static void ToggleAllFences()
        {
            var wins = SnapshotWindows();
            bool layered = Config.UseLayeredBottomFence;
            int surfaces = layered ? AppLayered.SurfaceCount : 0;
            // 分层模式下围栏是一堆自绘桌面子窗，App._windows 里根本没有实例：
            // 早期写的是 wins.Length == 0 直接 return，于是"隐藏所有围栏"完全无效。
            if (wins.Length == 0 && surfaces == 0) return;
            // 与左键任务栏同语义：只要有任一可见就全部隐藏；全隐藏时全部显示
            bool anyVisible = wins.Any(w => w.IsDesktopVisible)
                              || (layered && AppLayered.AnyVisible);
            bool show = !anyVisible;
            foreach (var w in wins)
            {
                try { w.SetDesktopVisible(show); } catch { }
            }
            if (layered) AppLayered.SetVisibleAll(show);
            Log(show ? "已显示所有围栏" : "已隐藏所有围栏");
        }

        public App()
        {
            // 确保 WinForms(NotifyIcon 托盘) 的高 DPI 与视觉样式已初始化。
            // 不初始化时，publish 单文件下托盘的内部窗口可能静默创建失败 → 托盘“消失”。
            try
            {
                System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
                System.Windows.Forms.Application.EnableVisualStyles();
            }
            catch { }

            // 任何未处理异常都弹窗提示，避免“双击没反应”却无任何线索
            DispatcherUnhandledException += (_, ex) => ShowError(ex.Exception);
            AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
                ShowError(ex.ExceptionObject as Exception);
            System.Windows.Forms.Application.ThreadException += (_, ex) => ShowError(ex.Exception);
        }

        private static void ShowError(Exception? ex)
        {
            try
            {
                System.Windows.MessageBox.Show(ex?.ToString() ?? "未知错误（无异常对象）",
                    "方寸 运行错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch { }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            // 方寸主界面改为 HwndSource 宿主（不再是 WPF Window），Application.Windows 为空，
            // 必须用显式退出，否则 OnLastWindowClose 会在启动后立即关闭进程。
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // 【DPI】WinForms 控件（快收菜单 ContextMenuStrip、托盘菜单）也要按每屏 DPI 缩放。
            // 必须在创建任何 WinForms 控件之前调用；manifest 已声明 PerMonitorV2，此处是让
            // WinForms 内部缩放逻辑也进入 PerMonitorV2 模式（失败无副作用，仅记录）。
            try
            {
                bool ok = System.Windows.Forms.Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Log($"[DPI] WinForms SetHighDpiMode(PerMonitorV2) => {ok}");
            }
            catch (Exception ex) { Log($"[DPI] SetHighDpiMode 异常：{ex.Message}"); }

            // 单实例守卫：反复双击 exe 会启动多个进程，每个进程都加载并叠加显示全部围栏，
            // 表现为“不停产生新围栏”。已有实例在运行时，新进程直接退出，不再重复创建窗口/污染 config。
            _mutex = new Mutex(true, "FangcunApp_SingleInstance", out bool createdNew);
            _ownsMutex = createdNew;
            if (!createdNew)
            {
                Shutdown();
                return;
            }
            try
            {
                base.OnStartup(e);
                Config = Persistence.Load();
                MigrateDrawerConfig();   // 老的单值抽屉源 → 集合，并清空旧字段
                MigrateLayoutConfig();   // 两套位置记忆 → 每屏一份；两份高度 → ExpandedHeight
                if (Config.Fences.Count == 0)
                    Config.Fences.Add(new Fence { Title = "我的围栏", X = 200, Y = 200 });

                int i = 0;
                foreach (var fence in Config.Fences) EnsureOnScreen(fence, i++);

                // 迁移实验：开关开启时，Bottom 围栏走自绘分层桌面子窗；Top/Window 仍走原 FenceWindow。
                if (Config.UseLayeredBottomFence)
                {
                    var bottom = Config.Fences.Where(f => f.LayerMode == LayerMode.Bottom).ToList();
                    bool layeredOk = AppLayered.Start(bottom);
                    foreach (var fence in Config.Fences)
                    {
                        if (fence.LayerMode != LayerMode.Bottom || !layeredOk)
                        {
                            var w = new FenceWindow(fence, sendToBackOnLoad: true);
                            w.Show();
                        }
                    }
                    AppLayered.Log($"[Layered] 迁移开关开启：Bottom={bottom.Count} 分层启动={layeredOk}");
                }
                else
                {
                    foreach (var fence in Config.Fences)
                    {
                        var w = new FenceWindow(fence, sendToBackOnLoad: true);
                        w.Show();
                    }
                }
                Save(); // 把 EnsureOnScreen 可能写入/修正的 ScreenId·RelX/RelY 立即落盘，避免依赖后续拖动才持久化

                InstallGlobalMouseHook();
                InstallGlobalKeyboardHook();
                SetupTray();
                SetupTaskbarDrawer();
                FavoritesMenu.Initialize();
                Fangcun.Xichuang.Launcher.Initialize();

                // 桌面输入守卫：一次事故（2026-12-13）是模态弹窗把 Progman 置成 WS_DISABLED 后没恢复，
                // 整个桌面拒绝鼠标输入（点一下只有提示音），进程退出也不回滚 —— 只能靠这里持续自愈。
                StartGuardWatch();
            }
            catch (Exception ex)
            {
                ShowError(ex);
                Shutdown();
            }
        }

        // 每秒巡检：①桌面被禁用则当场恢复（否则整机点桌面无响应）②分层围栏的拖动/捕获粘滞复位。
        private static void StartGuardWatch()
        {
            if (_guardTimer != null) return;
            _guardTimer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(1),
                System.Windows.Threading.DispatcherPriority.Background, (_, _) =>
                {
                    DesktopGuard.EnsureEnabled();
                    try { AppLayered.WatchdogAll(); } catch { }
                }, Current.Dispatcher);
            _guardTimer.Start();
            DesktopGuard.EnsureEnabled();
        }

        private static readonly object _logLock = new();        internal static void Log(string msg)
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Fangcun");
                Directory.CreateDirectory(dir);
                var line = $"[{DateTime.Now:HH:mm:ss.fff}] {msg}";
                lock (_logLock) File.AppendAllText(Path.Combine(dir, "fangcun.log"), line + Environment.NewLine);
            }
            catch { }
        }

        private void SetupTray()
        {
            try
            {
                Icon icon;
                try { icon = MakeTrayIcon(); }
                catch (Exception ex)
                {
                    Log($"MakeTrayIcon 失败({ex.GetType().Name}: {ex.Message})，改用系统图标兜底");
                    icon = new Icon(SystemIcons.Application, 16, 16);
                }
                _tray = new NotifyIcon
                {
                    Icon = icon,
                    Text = "方寸",
                    Visible = true
                };
                var menu = new ContextMenuStrip();
                menu.ShowItemToolTips = true;   // 否则 ToolStripMenuItem.ToolTipText 不生效
                var autoStart = new ToolStripMenuItem("开机自启") { CheckOnClick = true, Checked = IsAutoStart() };
                autoStart.CheckedChanged += (_, _) => SetAutoStart(autoStart.Checked);
                menu.Items.Add(autoStart);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("新建围栏", null, (_, _) => NewFence());

                // 任务栏抽屉：左键任务栏图标切换抽屉围栏显隐，右键是抽屉的 JumpList。
                // 托盘这里只管"任务栏图标本身要不要显示"；抽屉内容用围栏「…」菜单的「加入抽屉」维护。
                var drawerIcon = new ToolStripMenuItem("显示/隐藏任务栏抽屉");
                drawerIcon.ToolTipText = "控制任务栏上是否显示方寸图标（抽屉入口）；抽屉里放哪些围栏，在围栏「…」菜单里勾「加入抽屉」";
                // 勾选反映"用户意图"（配置开关），与实际是否挂出图标解耦：开关开着但抽屉无围栏时图标不显示，
                // 勾选仍应为真，否则点与不点都写成 true，开关永远关不掉
                menu.Opening += (_, _) => drawerIcon.Checked = Config.TaskbarDrawerEnabled;
                drawerIcon.Click += (_, _) => ToggleTaskbarDrawer();

                // 隐藏/显示所有围栏（文本随围栏数量与当前状态刷新，见 menu.Opening）
                var toggleAll = new ToolStripMenuItem("隐藏所有围栏");
                menu.Opening += (_, _) => UpdateToggleAllItem(toggleAll);
                toggleAll.Click += (_, _) => ToggleAllFences();
                menu.Items.Add(toggleAll);
                // 抽屉开关紧跟在"隐藏所有围栏"下方（两者都是桌面可见性相关）
                menu.Items.Add(drawerIcon);

                // 类 Listary：桌面/资源管理器空白处双击弹出“快收”。
                // 托盘这里是「快收设置」入口：开关、添加/删除、排序、改名、图标统一在设置窗里维护，
                // 快收菜单本身只负责打开收藏的文件夹。
                var favSettings = new ToolStripMenuItem("快收设置")
                {
                    ToolTipText = "启用/关闭快收，并管理收藏文件夹：添加、删除、手动排序、自定义名称与图标"
                };
                favSettings.Click += (_, _) => FavoritesSettingsWindow.ShowSingle();
                menu.Items.Add(favSettings);

                menu.Items.Add(new ToolStripSeparator());
                var xcGather = new ToolStripMenuItem("栖窗（集）");
                xcGather.ToolTipText = "把当前未归入其它栖窗的窗口收进一个新工作区";
                xcGather.Click += (_, _) => Fangcun.Xichuang.Launcher.GatherIntoNew();
                menu.Items.Add(xcGather);
                var xcRestore = new ToolStripMenuItem("栖窗（复）");
                xcRestore.ToolTipText = "按上次保存的配置恢复栖窗并显示";
                xcRestore.Click += (_, _) => Fangcun.Xichuang.Launcher.RestorePrevious();
                menu.Items.Add(xcRestore);
                var xcShow = new ToolStripMenuItem("显示栖窗");
                xcShow.ToolTipText = "重新显示被隐藏或自动折叠的侧栏";
                xcShow.Click += (_, _) => Fangcun.Xichuang.Launcher.ShowSidebar();
                menu.Items.Add(xcShow);
                var xcSettings = new ToolStripMenuItem("栖窗设置");
                xcSettings.Click += (_, _) => Fangcun.Xichuang.Launcher.ShowSettings();
                menu.Items.Add(xcSettings);

                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("退出方寸", null, (_, _) => Shutdown());
                _tray.ContextMenuStrip = menu;
                _tray.DoubleClick += (_, _) => NewFence();
                Log("托盘已创建并可见");
            }
            catch (Exception ex)
            {
                // 托盘失败不让整个程序退出（围栏已显示），仅记录，便于下次诊断
                Log($"SetupTray 失败: {ex}");
            }
        }

        // ---------- 任务栏抽屉：隐形宿主（保住任务栏图标）+ 系统 JumpList ----------
        private static void SetupTaskbarDrawer()
        {
            try
            {
                // 存量配置（旧版按"先加入优先"写入）也可能超额：启动时按同一规则淘汰，
                // 否则老用户会一直遇到"菜单打勾但抽屉里看不到"的怪现象。
                var evicted = EvictOverflowDrawerFences();
                if (evicted.Count > 0)
                {
                    Save();
                    Log($"抽屉启动时清理超额围栏：{string.Join("、", evicted)}");
                }
                ApplyDrawerVisibility();
                RefreshJumpList();
                Log($"任务栏抽屉初始化：{Config.TaskbarDrawerFenceIds.Count} 个围栏，图标{(IsTaskbarDrawerVisible ? "已显示" : "隐藏")}");
            }
            catch (Exception ex)
            {
                Log($"SetupTaskbarDrawer 失败: {ex}");
            }
        }

        /// <summary>
        /// 抽屉里的围栏（**最新加入的排最前**，跳过已被删除/重复的）。空 = 抽屉没有任何条目。
        /// 顺序即系统跳转列表的占位优先级：名额有限时新加入的先拿，旧的被整组淘汰。
        /// </summary>
        public static List<Fence> DrawerFences()
        {
            var list = new List<Fence>();
            for (int i = Config.TaskbarDrawerFenceIds.Count - 1; i >= 0; i--)
            {
                var id = Config.TaskbarDrawerFenceIds[i];
                var f = Config.Fences.FirstOrDefault(x => x.Id == id);
                if (f != null && !list.Any(x => x.Id == f.Id)) list.Add(f);
            }
            return list;
        }

        // 与 RefreshJumpList 共用的"有效条目"判定：路径或解析后的快捷方式目标必须真实存在。
        private static bool HasUsablePath(FenceItem item)
        {
            bool Exists(string? p) => !string.IsNullOrEmpty(p) && (File.Exists(p) || Directory.Exists(p));
            return Exists(item.Path) || Exists(item.TargetPath);
        }

        // 单个围栏最多能贡献的条数（截断到系统上限；单组超限时仍显示前 N 条）
        private static int DrawerItemCount(Fence fence)
            => Math.Min(fence.Items.Count(i => !i.IsEllipsis && HasUsablePath(i)), MaxDrawerItems);

        public static bool IsDrawerFence(Fence fence) => Config.TaskbarDrawerFenceIds.Contains(fence.Id);

        // 老配置只有一个 TaskbarDrawerFenceId：迁移成集合后立刻清空旧字段，
        // 否则用户把围栏移出抽屉后，下次启动又会被"旧字段"复活。
        private static void MigrateDrawerConfig()
        {
            try
            {
                if (Config.TaskbarDrawerFenceIds.Count == 0
                    && !string.IsNullOrEmpty(Config.TaskbarDrawerFenceId)
                    && Config.Fences.Any(f => f.Id == Config.TaskbarDrawerFenceId))
                {
                    Config.TaskbarDrawerFenceIds.Add(Config.TaskbarDrawerFenceId!);
                    Config.TaskbarDrawerEnabled = true;   // 老版本图标是常驻的，迁移后保持可见
                    Log($"抽屉配置迁移：{Config.TaskbarDrawerFenceId}");
                }
                Config.TaskbarDrawerFenceId = null;

                // 清掉已删除围栏的残留 id
                var valid = Config.TaskbarDrawerFenceIds
                    .Where(id => Config.Fences.Any(f => f.Id == id))
                    .Distinct().ToList();
                if (valid.Count != Config.TaskbarDrawerFenceIds.Count) Config.TaskbarDrawerFenceIds = valid;
            }
            catch (Exception ex) { Log($"MigrateDrawerConfig 失败: {ex.Message}"); }
        }

        /// <summary>
        /// 抽屉名额按「最新加入优先」整组分配。放不下的旧围栏直接移出抽屉，
        /// 避免"菜单打勾却不显示"的欺骗状态。返回被移出的围栏标题。
        /// </summary>
        private static List<string> EvictOverflowDrawerFences()
        {
            int used = 0;
            var evictIds = new List<string>();
            // DrawerFences() 已是新加入优先，与 RefreshJumpList 的占位顺序完全一致
            foreach (var fence in DrawerFences())
            {
                int need = DrawerItemCount(fence);
                if (need == 0) continue;
                int sep = used > 0 ? 1 : 0;   // 组间分隔线也占一个系统名额
                if (used + sep + need > MaxDrawerItems) { evictIds.Add(fence.Id); continue; }
                used += sep + need;
            }
            if (evictIds.Count > 0)
                Config.TaskbarDrawerFenceIds = Config.TaskbarDrawerFenceIds.Where(x => !evictIds.Contains(x)).ToList();
            return evictIds.Select(x => Config.Fences.FirstOrDefault(f => f.Id == x)?.Title ?? x).ToList();
        }

        // 围栏菜单「加入抽屉」：勾上=加入，取消=移出。不再"回退到第一个围栏"，
        // 全部取消后抽屉就是空的（任务栏图标也随之消失）。
        public static void ToggleDrawerFence(string id)
        {
            var fence = Config.Fences.FirstOrDefault(f => f.Id == id);
            if (fence == null) return;

            bool wasEmpty = Config.TaskbarDrawerFenceIds.Count == 0;
            bool nowIn;
            if (Config.TaskbarDrawerFenceIds.Contains(id))
            {
                Config.TaskbarDrawerFenceIds.Remove(id);
                nowIn = false;
            }
            else
            {
                Config.TaskbarDrawerFenceIds.Add(id);
                nowIn = true;
                if (wasEmpty) Config.TaskbarDrawerEnabled = true;   // 首次加入时自动亮起任务栏图标
            }

            // 新加入的优先占位；超额时旧围栏整组淘汰，绝不留"勾着但不显示"
            List<string> evicted = nowIn ? EvictOverflowDrawerFences() : new List<string>();
            Save();
            ApplyDrawerVisibility();
            RefreshJumpList();
            Log($"抽屉{(nowIn ? "加入" : "移出")}「{fence.Title}」，当前 {Config.TaskbarDrawerFenceIds.Count} 个围栏"
                + (evicted.Count > 0 ? $"，已满额自动移出：{string.Join("、", evicted)}" : ""));
            if (evicted.Count > 0)
                _tray?.ShowBalloonTip(6000, "方寸",
                    $"抽屉最多显示 {MaxDrawerItems} 项，已自动移出「{string.Join("、", evicted)}」以容纳「{fence.Title}」。",
                    ToolTipIcon.Info);
        }

        // 任务栏图标是否存在 —— 宿主窗口可见时才有任务栏按钮
        public static bool IsTaskbarDrawerVisible => _drawer != null && _drawer.IsVisible;

        /// <summary>托盘「显示/隐藏任务栏抽屉」：只控制任务栏上那个方寸图标显不显示。
        /// 关键：取反基准必须是【配置开关】而不是实际可见性——当"开关开着但抽屉无围栏"时，
        /// 实际可见性恒为 false，若按它取反会把开关永远写成 true，导致开关关不掉、气泡反复弹。</summary>
        public static void ToggleTaskbarDrawer()
        {
            Config.TaskbarDrawerEnabled = !Config.TaskbarDrawerEnabled;
            Save();
            ApplyDrawerVisibility();
            bool shown = IsTaskbarDrawerVisible;
            Log($"任务栏抽屉图标 → {(Config.TaskbarDrawerEnabled ? "显示" : "隐藏")}（实际{(shown ? "已显示" : "未显示")}）");
            // 想显示却没有内容时任务栏不会出现图标，给一次明确提示，免得以为开关坏了
            if (Config.TaskbarDrawerEnabled && !shown)
                _tray?.ShowBalloonTip(4000, "方寸", "抽屉里还没有围栏。右键任意围栏标题栏，勾选「加入抽屉」。", ToolTipIcon.Info);
        }

        /// <summary>围栏被删除时联动抽屉：从抽屉列表移除、刷新 JumpList、必要时收起任务栏图标。
        /// 不这样做的话运行期 JumpList 会残留该围栏条目，且最后一个抽屉围栏被删后图标不消失（要重启才清）。</summary>
        public static void OnFenceDeleted(string id)
        {
            if (!Config.TaskbarDrawerFenceIds.Remove(id)) return;
            RefreshJumpList();
            ApplyDrawerVisibility();
            Log($"围栏删除：已从抽屉移除，剩余 {Config.TaskbarDrawerFenceIds.Count} 个围栏");
        }

        // 按"开关 + 是否有内容"决定宿主窗口显隐。没加入任何围栏时不挂图标（避免首启一个空图标）。
        private static void ApplyDrawerVisibility()
        {
            try
            {
                // 用"实际存在的围栏数"而不是 id 数量：围栏被删掉后不留一个空图标
                bool want = Config.TaskbarDrawerEnabled && DrawerFences().Count > 0;
                if (!want)
                {
                    if (_drawer != null && _drawer.IsVisible) _drawer.Hide();
                    return;
                }
                if (_drawer == null) _drawer = new TaskbarDrawerWindow();
                _drawer.ApplyFences(DrawerFences());
                var d = _drawer;
                d.SuppressToggle = true;   // Show() 会把窗口恢复成 Normal，别被当成"用户点了任务栏图标"
                try
                {
                    if (!d.IsVisible) d.Show();
                    d.WindowState = WindowState.Minimized;   // 最小化才有任务栏按钮，也不会弹出来
                }
                finally
                {
                    // 状态变化可能异步投递，延后复位
                    d.Dispatcher.BeginInvoke(new Action(() => d.SuppressToggle = false),
                        System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                }
            }
            catch (Exception ex) { Log($"ApplyDrawerVisibility 失败: {ex}"); }
        }

        /// <summary>
        /// 左键点任务栏方寸图标：切换抽屉里所有围栏的显隐（有隐藏的就全显示，全显示就全隐藏），
        /// 不弹任何窗口。宿主窗口拦截 SC_RESTORE 后调用这里。
        /// </summary>
        public static void ToggleDrawerFencesVisibility()
        {
            var fences = DrawerFences();
            if (fences.Count == 0) { Log("抽屉为空，左键无操作"); return; }

            var wins = SnapshotWindows();
            var targets = fences.Select(f => wins.FirstOrDefault(w => w.Fence.Id == f.Id))
                                .Where(w => w != null).Select(w => w!).ToList();
            var ids = fences.Select(f => f.Id).ToList();
            bool layered = Config.UseLayeredBottomFence;
            int layeredCount = layered ? AppLayered.SurfaceCount : 0;
            if (targets.Count == 0 && layeredCount == 0) { Log("抽屉围栏窗口未找到"); return; }

            bool anyVisible = targets.Any(w => w.IsDesktopVisible)
                              || (layered && AppLayered.AnyVisibleIn(ids));
            bool show = !anyVisible;
            foreach (var w in targets)
            {
                try { w.SetDesktopVisible(show); }
                catch (Exception ex) { Log($"切换围栏显隐失败: {ex.Message}"); }
            }
            int ln = layered ? AppLayered.SetVisibleByFenceIds(ids, show) : 0;
            Log($"任务栏左键：{(show ? "显示" : "隐藏")} {targets.Count + ln} 个抽屉围栏");
        }

        // explorer.exe 的【绝对路径】。JumpTask.ApplicationPath 必须是完整路径，
        // 只写 "explorer.exe" 会被 WPF/Shell 判为无效并把整条任务剔除。
        private static readonly string ExplorerPath =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

        // 任务栏右键菜单实际能展示的条目上限（再多的会被系统折叠/截断）
        private const int MaxDrawerItems = 12;

        /// <summary>
        /// 按抽屉里的围栏生成任务栏右键跳转列表。
        /// 多个围栏依次排列，围栏之间插一条**空 JumpTask** 当分隔线：
        /// WPF 会给 Title 为空的 JumpTask 打上 AppUserModel_IsDestListSeparator，
        /// 但仅限默认 Tasks 分类（设了 CustomCategory 会被判 InvalidItem）。
        /// </summary>
        public static void RefreshJumpList()
        {
            try
            {
                var fences = DrawerFences();
                var list = new JumpList();
                // 提交时 Shell 可能逐项/整类拒绝，WPF 会静默清空集合；挂事件把真实原因写进日志
                list.JumpItemsRejected += (_, e) =>
                    Log($"JumpItemsRejected: {e.RejectedItems.Count} 项, 原因={string.Join(",", e.RejectionReasons)}");
                list.JumpItemsRemovedByUser += (_, e) =>
                    Log($"JumpItemsRemovedByUser: {e.RemovedItems.Count} 项");

                int added = 0;
                int separators = 0;
                foreach (var fence in fences)
                {
                    var items = fence.Items.Where(i => !i.IsEllipsis && HasUsablePath(i)).ToList();
                    int need = Math.Min(items.Count, MaxDrawerItems);
                    if (need == 0) continue;
                    // 整组准入：放不下整组就整组跳过，绝不让后一个围栏只露出半截条目。
                    // 分隔线也占系统名额，必须一起算（与 EvictOverflowDrawerFences 同口径）。
                    int sep = added > 0 ? 1 : 0;
                    if (added + sep + need > MaxDrawerItems) continue;
                    if (sep > 0)
                    {
                        list.JumpItems.Add(new JumpTask());
                        separators++;
                    }

                    for (int n = 0; n < need; n++)
                    {
                        var item = items[n];
                        string app = item.Path;
                        if ((string.IsNullOrEmpty(app) || (!File.Exists(app) && !Directory.Exists(app)))
                            && !string.IsNullOrEmpty(item.TargetPath)
                            && (File.Exists(item.TargetPath) || Directory.Exists(item.TargetPath)))
                            app = item.TargetPath!;
                        if (string.IsNullOrEmpty(app)) continue;

                        var task = new JumpTask
                        {
                            Title = string.IsNullOrEmpty(item.DisplayName)
                                ? Path.GetFileNameWithoutExtension(app)
                                : item.DisplayName,
                            // ApplicationPath 只接受可执行文件的完整路径：
                            // 直填 .lnk / 文件夹 / 文档会被整条丢弃；相对名 "explorer.exe" 同样被丢弃。
                            // 用 explorer.exe 绝对路径中转，目标作参数——.lnk 的参数、工作目录、提权
                            // 仍由 Shell 解析，文件夹/文档也能打开。
                            ApplicationPath = ExplorerPath,
                            Arguments = $"\"{app}\""
                        };

                        // 图标必须导出成 .ico 再给 JumpTask：不设 IconResourcePath 时 Shell 画的是
                        // 本进程的图标（就是"部分条目显示默认方寸图标"的原因）；而 .lnk 也不是合法图标资源。
                        // 取图标的口径与围栏内显示保持一致：自定义图标 > 快捷方式目标 > 条目路径。
                        string iconSrc = app;
                        int iconIdx = -1;
                        if (!string.IsNullOrEmpty(item.IconPath) && File.Exists(item.IconPath!))
                        {
                            iconSrc = item.IconPath!;
                            iconIdx = item.IconIndex;
                        }
                        else if (!string.IsNullOrEmpty(item.TargetPath)
                                 && (File.Exists(item.TargetPath) || Directory.Exists(item.TargetPath)))
                        {
                            iconSrc = item.TargetPath!;
                        }
                        string? icoFile = IconService.EnsureIconFile(iconSrc, iconIdx);
                        if (icoFile != null)
                        {
                            task.IconResourcePath = icoFile;
                            task.IconResourceIndex = 0;
                        }

                        list.JumpItems.Add(task);
                        added++;
                    }
                }

                if (added == 0)
                {
                    // 主动写一个空列表清掉旧 JumpList。否则最后一个围栏移出/条目全失效后，
                    // 系统里仍残留旧跳转列表（宿主 Hide 只是掩盖，重启/删项场景会露出旧条目）。
                    JumpList.SetJumpList(Current, list);
                    Log($"RefreshJumpList: 抽屉为空（围栏 {fences.Count} 个），已清空旧跳转列表");
                    return;
                }
                JumpList.SetJumpList(Current, list);
                Log($"RefreshJumpList: 围栏 {fences.Count} 个, 条目 {added} 项, 提交 {list.JumpItems.Count} 项（含 {separators} 分隔线）");
            }
            catch (Exception ex)
            {
                Log($"RefreshJumpList 失败: {ex}");
            }
        }

        // 开机自启：写入 HKCU\...\Run（无需管理员），值为本进程 exe 路径
        private static bool IsAutoStart()
        {
            try { using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"); return k?.GetValue("Fangcun") != null; }
            catch { return false; }
        }

        private static void SetAutoStart(bool on)
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true)!;
                if (on)
                {
                    var exe = Process.GetCurrentProcess().MainModule?.FileName;
                    if (!string.IsNullOrEmpty(exe)) k.SetValue("Fangcun", $"\"{exe}\"");
                }
                else k.DeleteValue("Fangcun", false);
            }
            catch { }
        }

        // 灰色圆角方形 + 白色“寸”字
        private static Icon MakeTrayIcon()
        {
            const int size = 64;
            using var bmp = new Bitmap(size, size);
            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var brush = new SolidBrush(Color.FromArgb(0x66, 0x66, 0x66));
            int pad = 6, r = 14;
            var rect = new Rectangle(pad, pad, size - pad * 2, size - pad * 2);
            using var path = new GraphicsPath();
            path.AddArc(rect.X, rect.Y, r, r, 180, 90);
            path.AddArc(rect.Right - r, rect.Y, r, r, 270, 90);
            path.AddArc(rect.Right - r, rect.Bottom - r, r, r, 0, 90);
            path.AddArc(rect.X, rect.Bottom - r, r, r, 90, 90);
            path.CloseFigure();
            g.FillPath(brush, path);

            // 30（原 34）：任务栏缩到 16/24px 后"寸"字不顶到圆角边缘，留白更匀
            using var font = new Font("Microsoft YaHei", 30, System.Drawing.FontStyle.Bold);
            using var sf = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center
            };
            g.DrawString("寸", font, Brushes.White, new RectangleF(0, 0, size, size), sf);

            return Icon.FromHandle(bmp.GetHicon());
        }

        protected override void OnExit(ExitEventArgs e)
        {
            IsShuttingDown = true;
            try { _drawer?.Close(); } catch { }   // 置 IsShuttingDown 后 OnClosing 不再拦截
            // 退出前把栖窗快照写盘（名字 + 布局 + 成员窗口身份），下次启动才能恢复
            try { Fangcun.Xichuang.Launcher.Shutdown(); } catch { }
            try { FavoritesMenu.Shutdown(); } catch { }
            try { UninstallGlobalMouseHook(); } catch { }
            try { UninstallGlobalKeyboardHook(); } catch { }
            try { AppLayered.Stop(); } catch { }
            _tray?.Dispose();
            if (_ownsMutex) _mutex?.ReleaseMutex();
            _mutex?.Dispose();
            base.OnExit(e);
        }

        public static void Save() => Persistence.Save(Config);

        // 收藏夹双击钩子用：屏幕物理像素点是否落在任一可见围栏上。
        // 围栏内部不算“桌面/资源管理器空白”，避免在围栏上双击也弹收藏夹。
        public static bool IsPointOverVisibleFence(int x, int y)
        {
            foreach (var w in SnapshotWindows())
            {
                try
                {
                    if (!w.IsDesktopVisible) continue;
                    if (NativeMethods.GetWindowRect(w.Hwnd, out var r)
                        && x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom)
                        return true;
                }
                catch { }
            }
            // 迁移版分层围栏也参与围栏区域判定，避免在分层围栏上双击误弹快收
            if (Config.UseLayeredBottomFence && AppLayered.IsPointOver(x, y)) return true;
            return false;
        }

        // 快收在桌面空白处唤起时，桌面被激活，挂在桌面下的「置底」围栏可能被系统顺势提到普通窗口之上。
        // 快收弹完/关闭后把置底围栏重新沉回桌面层；置顶/窗口模式保持用户选择的层级。
        internal static void RestoreBottomFenceZOrder()
        {
            foreach (var w in SnapshotWindows())
            {
                try
                {
                    if (w.IsDesktopVisible && w.Fence.LayerMode == LayerMode.Bottom)
                        w.SendToBack();
                }
                catch { }
            }
        }

        internal static void Notify(string text)
            => _tray?.ShowBalloonTip(2500, "方寸", text, ToolTipIcon.Info);

        // 启动时把每块围栏放回它该在的位置。三级回落：
        //   ① 归属屏在场 → 用该屏那份相对记忆（每屏一份，互不覆盖）；
        //   ② 归属屏不在场 → 任意一块在场的屏有记录就用它显示，但【不改归属屏】，插回即回原位；
        //   ③ 都没有 → 按绝对 X/Y 找屏，找不到归主屏并依次错开。
        // 单位：X/Y/Width/ExpandedHeight 是 DIP；Screen.WorkingArea 是物理像素 → 统一换算成 DIP 再算。
        private static void EnsureOnScreen(Fence fence, int index)
        {
            // 历史配置可能把尺寸写坏了（例如折叠态把 40 落了盘），先按"未折叠"语义修一下
            if (fence.Width < 120) fence.Width = 240;
            if (fence.ExpandedHeight < 80) fence.ExpandedHeight = 320;

            var screens = Screen.AllScreens;

            // ① 归属屏在场
            if (TryPlaceOn(fence, fence.HomeScreenId, screens)) return;

            // ② 归属屏不在：借用在场的屏里已有的那份记忆
            foreach (var s in screens.OrderBy(s => s.DeviceName, StringComparer.OrdinalIgnoreCase))
                if (TryPlaceOn(fence, s.DeviceName, screens)) return;

            // ③ 两套记录都用不上：按绝对坐标找屏，找不到兜底主屏
            Screen target = screens.FirstOrDefault(s =>
                                Dpi.WorkAreaDip(s, Dpi.ScaleOf(s)).Contains((float)fence.X, (float)fence.Y))
                            ?? Screen.PrimaryScreen!;
            var twa = Dpi.WorkAreaDip(target, Dpi.ScaleOf(target));
            bool offAll = !screens.Any(s => Dpi.WorkAreaDip(s, Dpi.ScaleOf(s)).IntersectsWith(
                new RectangleF((float)fence.X, (float)fence.Y, (float)fence.Width, (float)fence.Height)));
            if (offAll)
            {
                // 完全在所有屏幕外（含历史污染坐标）→ 归位主屏左上，依次错开
                var pwa = Dpi.WorkAreaDip(Screen.PrimaryScreen!, Dpi.ScaleOf(Screen.PrimaryScreen!));
                fence.X = pwa.Left + 40 + index * 28;
                fence.Y = pwa.Top + 40 + index * 28;
            }
            ClampTo(fence, twa);
            // 只有归属屏在场、或尚未建立归属时才写归属。归属屏只是不在场（拔了 HDMI）时，
            // 这里只是临时借主屏显示，不能改写归属屏，否则 HDMI 插回后没法回到原位。
            bool homePresent = !string.IsNullOrEmpty(fence.HomeScreenId)
                && screens.Any(s => s.DeviceName == fence.HomeScreenId);
            if (homePresent || string.IsNullOrEmpty(fence.HomeScreenId))
                RememberPlacement(fence, target);
        }

        // 把围栏记到某块屏（DIP 相对该屏工作区左上角），并把它设为归属屏。
        internal static void RememberPlacement(Fence fence, Screen s)
        {
            var wa = Dpi.WorkAreaDip(s, Dpi.ScaleOf(s));
            fence.Placements[s.DeviceName] = new FencePlacement { X = fence.X - wa.Left, Y = fence.Y - wa.Top };
            fence.HomeScreenId = s.DeviceName;
        }

        // 该屏在场且有位置记录 → 摆上去（并用该屏 DIP 工作区夹取）。不改归属屏。
        private static bool TryPlaceOn(Fence fence, string? screenId, Screen[] screens)
        {
            if (string.IsNullOrEmpty(screenId)) return false;
            if (!fence.Placements.TryGetValue(screenId!, out var p)) return false;
            var s = screens.FirstOrDefault(x => x.DeviceName == screenId);
            if (s == null) return false;
            var wa = Dpi.WorkAreaDip(s, Dpi.ScaleOf(s));
            fence.X = wa.Left + p.X;
            fence.Y = wa.Top + p.Y;
            ClampTo(fence, wa);
            return true;
        }

        // 一次性迁移旧布局字段：两套位置槽 → 每屏一份；两份高度 → ExpandedHeight。
        private static void MigrateLayoutConfig()
        {
            var screens = Screen.AllScreens;
            foreach (var f in Config.Fences)
            {
                // 旧配置带 Height/NormalHeight（可能互相打架且有折叠污染）→ 迁移成唯一真相源 ExpandedHeight。
                // 注意不能只看 ExpandedHeight < 80：新字段默认就是 320，会把旧高度悄悄盖掉。
                bool hasLegacyHeight = f.LegacyHeight.HasValue || f.LegacyNormalHeight.HasValue;
                if (hasLegacyHeight || f.ExpandedHeight < 80)
                {
                    f.ExpandedHeight = f.LegacyNormalHeight is > 80 ? f.LegacyNormalHeight.Value
                                     : f.LegacyHeight is > 80 ? f.LegacyHeight.Value
                                     : f.ExpandedHeight > 80 ? f.ExpandedHeight : 320;
                }
                f.LegacyHeight = null;
                f.LegacyNormalHeight = null;

                if (f.Placements.Count == 0)
                {
                    // X/Y 落在某块在场的屏上 → 以它为准。旧 RelX 可能已过期（曾出现 X=415 / RelX=5 打架），
                    // 而 X/Y 是上次真实落点，可信度更高。
                    string? screenOfXY = null;
                    foreach (var s in screens)
                    {
                        var wa = Dpi.WorkAreaDip(s, Dpi.ScaleOf(s));
                        if (f.X >= wa.Left - 4 && f.X <= wa.Right && f.Y >= wa.Top - 4 && f.Y <= wa.Bottom)
                        {
                            f.Placements[s.DeviceName] = new FencePlacement { X = f.X - wa.Left, Y = f.Y - wa.Top };
                            screenOfXY = s.DeviceName;
                            break;
                        }
                    }
                    // 旧主记忆的屏可能不在场，照样留一条（插回时回原位）
                    if (!string.IsNullOrEmpty(f.ScreenId) && f.ScreenId != screenOfXY
                        && !f.Placements.ContainsKey(f.ScreenId!))
                    {
                        f.Placements[f.ScreenId!] = new FencePlacement { X = f.RelX ?? 0, Y = f.RelY ?? 0 };
                    }
                    // 旧兜底记忆：那次停在别的屏上的位置
                    if (!string.IsNullOrEmpty(f.FallbackScreenId) && !f.Placements.ContainsKey(f.FallbackScreenId!))
                    {
                        f.Placements[f.FallbackScreenId!] = new FencePlacement
                        { X = f.FallbackRelX ?? 0, Y = f.FallbackRelY ?? 0 };
                    }
                    f.HomeScreenId = !string.IsNullOrEmpty(f.ScreenId) ? f.ScreenId : screenOfXY;
                }

                f.ScreenId = null; f.RelX = null; f.RelY = null;
                f.FallbackScreenId = null; f.FallbackRelX = null; f.FallbackRelY = null;
            }
        }

        private static void ClampTo(Fence fence, RectangleF wa)
        {
            if (fence.X < wa.Left) fence.X = wa.Left + 8;
            if (fence.Y < wa.Top) fence.Y = wa.Top + 8;
            if (fence.X + fence.Width > wa.Right) fence.X = wa.Right - fence.Width - 8;
            if (fence.Y + fence.Height > wa.Bottom) fence.Y = wa.Bottom - fence.Height - 8;
        }

        // 运行期显示器变化（拔 HDMI 等）后的重排：与启动时 EnsureOnScreen 同样的三级回落，
        // 但【绝不改归属屏】—— 拔掉副屏只是临时借主屏显示，HDMI 插回后靠归属屏那份 Placements 回原位。
        internal static Screen RelayoutForDisplayChange(Fence fence, int index)
        {
            if (fence.Width < 120) fence.Width = 240;
            if (fence.ExpandedHeight < 80) fence.ExpandedHeight = 320;
            var screens = Screen.AllScreens;

            // ① 归属屏在场 → 按该屏记录摆回（插回 HDMI / 改分辨率 / 改缩放）
            if (TryPlaceOn(fence, fence.HomeScreenId, screens))
                return screens.First(s => s.DeviceName == fence.HomeScreenId);

            // ② 归属屏不在 → 借用在场的屏里已有的记录（不写归属）
            foreach (var s in screens.OrderBy(s => s.DeviceName, StringComparer.OrdinalIgnoreCase))
                if (TryPlaceOn(fence, s.DeviceName, screens)) return s;

            // ③ 没有记录 → 按绝对坐标找屏；完全在屏外（HDMI 拔掉后）→ 主屏左上依次错开
            Screen target = screens.FirstOrDefault(s =>
                                Dpi.WorkAreaDip(s, Dpi.ScaleOf(s)).Contains((float)fence.X, (float)fence.Y))
                            ?? Screen.PrimaryScreen!;
            bool offAll = !screens.Any(s => Dpi.WorkAreaDip(s, Dpi.ScaleOf(s)).IntersectsWith(
                new RectangleF((float)fence.X, (float)fence.Y, (float)fence.Width, (float)fence.Height)));
            if (offAll)
            {
                var pwa = Dpi.WorkAreaDip(Screen.PrimaryScreen!, Dpi.ScaleOf(Screen.PrimaryScreen!));
                fence.X = pwa.Left + 40 + index * 28;
                fence.Y = pwa.Top + 40 + index * 28;
                target = Screen.PrimaryScreen!;
            }
            ClampTo(fence, Dpi.WorkAreaDip(target, Dpi.ScaleOf(target)));
            return target;
        }

        public static void NewFence()
        {
            var fence = new Fence { Title = "新围栏", X = 320, Y = 320 };
            Config.Fences.Add(fence);
            if (Config.UseLayeredBottomFence && fence.LayerMode == LayerMode.Bottom && AppLayered.CreateFor(fence))
            {
                // 分层围栏已建
            }
            else
            {
                new FenceWindow(fence).Show();
            }
            Save();
        }
    }
}
