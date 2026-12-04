using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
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
        // 退出中标记：抽屉窗口点 X 只最小化，只有真的退出才允许 Close
        public static bool IsShuttingDown { get; private set; }
        private static Mutex? _mutex;
        private static bool _ownsMutex;

        // 所有存活围栏窗口实例（用于托盘"隐藏/显示所有围栏"）
        private static readonly List<FenceWindow> _windows = new();
        private static bool _allHidden;
        public static void RegisterWindow(FenceWindow w) { lock (_windows) if (!_windows.Contains(w)) _windows.Add(w); }
        public static void UnregisterWindow(FenceWindow w) { lock (_windows) _windows.Remove(w); }
        private static FenceWindow[] SnapshotWindows() { lock (_windows) return _windows.ToArray(); }

        // 托盘"隐藏/显示所有围栏"：点击一次全部隐藏，再点全部显示；文本随数量/状态刷新
        private static void UpdateToggleAllItem(ToolStripMenuItem item)
        {
            int n = SnapshotWindows().Length;
            item.Enabled = n > 0;
            item.Text = _allHidden ? $"显示所有围栏（{n}）" : $"隐藏所有围栏（{n}）";
            item.Checked = _allHidden;
        }

        private static void ToggleAllFences()
        {
            var wins = SnapshotWindows();
            if (wins.Length == 0) return;
            _allHidden = !_allHidden;
            foreach (var w in wins)
            {
                try { w.SetDesktopVisible(!_allHidden); } catch { }
            }
            Log(_allHidden ? "已隐藏所有围栏" : "已显示所有围栏");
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
                if (Config.Fences.Count == 0)
                    Config.Fences.Add(new Fence { Title = "我的围栏", X = 200, Y = 200 });

                int i = 0;
                foreach (var fence in Config.Fences)
                {
                    EnsureOnScreen(fence, i++);
                    var w = new FenceWindow(fence, sendToBackOnLoad: true);
                    w.Show();
                }
                Save(); // 把 EnsureOnScreen 可能写入/修正的 ScreenId·RelX/RelY 立即落盘，避免依赖后续拖动才持久化

                SetupTray();
                SetupTaskbarDrawer();
                Fangcun.Xichuang.Launcher.Initialize();
            }
            catch (Exception ex)
            {
                ShowError(ex);
                Shutdown();
            }
        }

        private static readonly object _logLock = new();
        private static void Log(string msg)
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
                menu.Opening += (_, _) => drawerIcon.Checked = IsTaskbarDrawerVisible;
                drawerIcon.Click += (_, _) => ToggleTaskbarDrawer();

                // 隐藏/显示所有围栏（文本随围栏数量与当前状态刷新，见 menu.Opening）
                var toggleAll = new ToolStripMenuItem("隐藏所有围栏");
                menu.Opening += (_, _) => UpdateToggleAllItem(toggleAll);
                toggleAll.Click += (_, _) => ToggleAllFences();
                menu.Items.Add(toggleAll);
                // 抽屉开关紧跟在"隐藏所有围栏"下方（两者都是桌面可见性相关）
                menu.Items.Add(drawerIcon);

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
                ApplyDrawerVisibility();
                RefreshJumpList();
                Log($"任务栏抽屉初始化：{Config.TaskbarDrawerFenceIds.Count} 个围栏，图标{(IsTaskbarDrawerVisible ? "已显示" : "隐藏")}");
            }
            catch (Exception ex)
            {
                Log($"SetupTaskbarDrawer 失败: {ex}");
            }
        }

        /// <summary>抽屉里的围栏（按加入顺序，跳过已被删除的）。空 = 抽屉没有任何条目。</summary>
        public static List<Fence> DrawerFences()
        {
            var list = new List<Fence>();
            foreach (var id in Config.TaskbarDrawerFenceIds)
            {
                var f = Config.Fences.FirstOrDefault(x => x.Id == id);
                if (f != null) list.Add(f);
            }
            return list;
        }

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
            Save();
            ApplyDrawerVisibility();
            RefreshJumpList();
            Log($"抽屉{(nowIn ? "加入" : "移出")}「{fence.Title}」，当前 {Config.TaskbarDrawerFenceIds.Count} 个围栏");
        }

        // 任务栏图标是否存在 —— 宿主窗口可见时才有任务栏按钮
        public static bool IsTaskbarDrawerVisible => _drawer != null && _drawer.IsVisible;

        /// <summary>托盘「显示/隐藏任务栏抽屉」：只控制任务栏上那个方寸图标显不显示。</summary>
        public static void ToggleTaskbarDrawer()
        {
            Config.TaskbarDrawerEnabled = !IsTaskbarDrawerVisible;
            Save();
            ApplyDrawerVisibility();
            bool shown = IsTaskbarDrawerVisible;
            Log($"任务栏抽屉图标 → {(shown ? "显示" : "隐藏")}");
            // 想显示却没有内容时任务栏不会出现图标，给一次明确提示，免得以为开关坏了
            if (Config.TaskbarDrawerEnabled && !shown)
                _tray?.ShowBalloonTip(4000, "方寸", "抽屉里还没有围栏。右键任意围栏标题栏，勾选「加入抽屉」。", ToolTipIcon.Info);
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
            if (targets.Count == 0) { Log("抽屉围栏窗口未找到"); return; }

            bool show = !targets.Any(w => w.IsDesktopVisible);
            foreach (var w in targets)
            {
                try { w.SetDesktopVisible(show); }
                catch (Exception ex) { Log($"切换围栏显隐失败: {ex.Message}"); }
            }
            Log($"任务栏左键：{(show ? "显示" : "隐藏")} {targets.Count} 个抽屉围栏");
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
                foreach (var fence in fences)
                {
                    if (added >= MaxDrawerItems) break;
                    var items = fence.Items.Where(i => !i.IsEllipsis).ToList();
                    if (items.Count == 0) continue;
                    if (added > 0) list.JumpItems.Add(new JumpTask());   // 围栏之间的分隔线

                    foreach (var item in items)
                    {
                        if (added >= MaxDrawerItems) break;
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
                    Log($"RefreshJumpList: 抽屉为空（围栏 {fences.Count} 个），跳过写入");
                    return;
                }
                JumpList.SetJumpList(Current, list);
                Log($"RefreshJumpList: 围栏 {fences.Count} 个, 条目 {added} 项, 提交 {list.JumpItems.Count} 项（含分隔线）");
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
            _tray?.Dispose();
            if (_ownsMutex) _mutex?.ReleaseMutex();
            _mutex?.Dispose();
            base.OnExit(e);
        }

        public static void Save() => Persistence.Save(Config);

        // 防止历史版本把围栏坐标写成离屏/污染值（-2106 / 106x63）跑到屏外看不见。
        // 多显示器两级记忆：
        //   ① 主记忆(ScreenId+RelX/RelY)：围栏"该待在哪块屏、屏上哪个位置"，副屏在场时用它；
        //   ② 兜底记忆(FallbackScreenId+RelX/RelY)：主记忆的屏不在场时，停放在当前屏的位置。
        // 两套各记一份、互不覆盖：拔掉副屏回兜底位，插回副屏回主记忆。
        private static void EnsureOnScreen(Fence fence, int index)
        {
            var screens = Screen.AllScreens;

            // 0) 历史配置可能把高度写坏了（例如折叠态把 40 落了盘），先按"未折叠"语义修一下
            if (fence.Width < 120) fence.Width = 240;
            if (!fence.Collapsed && fence.Height < 80) fence.Height = 320;

            // 1) 主记忆的显示器当前仍连接 → 还原到该显示器上的相对位置
            if (!string.IsNullOrEmpty(fence.ScreenId))
            {
                var remembered = screens.FirstOrDefault(s => s.DeviceName == fence.ScreenId);
                if (remembered != null)
                {
                    var wa = remembered.WorkingArea;
                    fence.X = wa.Left + fence.RelX;
                    fence.Y = wa.Top + fence.RelY;
                    ClampTo(fence, wa);
                    return;
                }
            }

            // 2) 主记忆的显示器不在（副屏被拔）→ 优先回到上次停放在当前屏的位置
            if (!string.IsNullOrEmpty(fence.FallbackScreenId))
            {
                var fb = screens.FirstOrDefault(s => s.DeviceName == fence.FallbackScreenId);
                if (fb != null)
                {
                    var wa = fb.WorkingArea;
                    fence.X = wa.Left + fence.FallbackRelX;
                    fence.Y = wa.Top + fence.FallbackRelY;
                    ClampTo(fence, wa);
                    return;   // 绝不改写 ScreenId：副屏插回时仍能回去
                }
            }

            // 3) 两套记忆都用不上：用绝对坐标找当前所在屏；找不到再兜底主屏
            Screen? target = screens.FirstOrDefault(s => s.WorkingArea.Contains((int)fence.X, (int)fence.Y));
            if (target == null)
            {
                var rect = new Rectangle((int)fence.X, (int)fence.Y, (int)fence.Width, (int)fence.Height);
                target = screens.FirstOrDefault(s => Rectangle.Intersect(rect, s.WorkingArea).Width > 0);
            }
            if (target == null)
            {
                // 完全在所有屏幕外（含历史污染坐标）→ 归位主屏左上，依次错开
                var wa = Screen.PrimaryScreen!.WorkingArea;
                fence.X = wa.Left + 40 + index * 28;
                fence.Y = wa.Top + 40 + index * 28;
            }
            else
            {
                // 在场上某屏：夹取回该屏内
                ClampTo(fence, target.WorkingArea);
            }

            // 把落点记进对应的记忆：有主记忆说明是副屏不在场 → 记兜底位；没有主记忆 → 记主记忆
            var cur = screens.FirstOrDefault(s => s.WorkingArea.Contains((int)fence.X, (int)fence.Y))
                      ?? target ?? Screen.PrimaryScreen!;
            var cwa = cur.WorkingArea;
            if (string.IsNullOrEmpty(fence.ScreenId))
            {
                fence.ScreenId = cur.DeviceName;
                fence.RelX = fence.X - cwa.Left;
                fence.RelY = fence.Y - cwa.Top;
            }
            else
            {
                fence.FallbackScreenId = cur.DeviceName;
                fence.FallbackRelX = fence.X - cwa.Left;
                fence.FallbackRelY = fence.Y - cwa.Top;
            }
        }

        private static void ClampTo(Fence fence, Rectangle wa)
        {
            if (fence.X < wa.Left) fence.X = wa.Left + 8;
            if (fence.Y < wa.Top) fence.Y = wa.Top + 8;
            if (fence.X + fence.Width > wa.Right) fence.X = wa.Right - fence.Width - 8;
            if (fence.Y + fence.Height > wa.Bottom) fence.Y = wa.Bottom - fence.Height - 8;
        }

        public static void NewFence()
        {
            var fence = new Fence { Title = "新围栏", X = 320, Y = 320 };
            Config.Fences.Add(fence);
            new FenceWindow(fence).Show();
            Save();
        }
    }
}
