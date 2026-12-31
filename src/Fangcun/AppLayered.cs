// 迁移版围栏的生命周期管理：创建自绘分层桌面子窗、统一消息泵驱动、右键菜单、打开、日志。
// 与 App 协作：Bottom 模式的围栏走这里（FenceSurface），Top/Window 模式仍走原 FenceWindow。
// 消息泵借 WPF Dispatcher（它本身 pump Win32 消息），无需独立线程。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using Microsoft.Win32;
using WF = System.Windows.Forms;
using L = Fangcun.LayeredNative;

namespace Fangcun
{
    internal static class AppLayered
    {
        static readonly List<FenceSurface> _surfaces = new();
        static IntPtr _defView;
        static bool _started;
        static readonly object _logLock = new();

        // ToolTip：一个透明无激活的宿主 + WinForms ToolTip（noactivate，不抢焦点，自动换行）
        static WF.Form? _tipHost;
        static WF.ToolTip? _tip;
        // 壁纸变更轮询签名（兜底第三方换壁纸不触发系统事件）
        static string? _lastWallpaperSig;
        static System.Windows.Threading.DispatcherTimer? _wallTimer;
        // 显示器配置变化防抖（拔插 HDMI / 分辨率 / 缩放变化后等系统稳定再重排）
        static System.Windows.Threading.DispatcherTimer? _displayDebounce;

        static string LogPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Fangcun", "fangcun-layered.log");

        public static void Log(string msg)
        {
            try
            {
                lock (_logLock) File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}{Environment.NewLine}");
            }
            catch { }
        }

        // 供 App 在 OnStartup 调用。fence 坐标是 DIP（屏幕坐标），内部换算成 DefView 父相对的【物理像素】。
        public static bool Start(IEnumerable<Fence> bottomFences)
        {
            if (_started) return true;
            _started = true;
            try { WF.Application.SetHighDpiMode(WF.HighDpiMode.PerMonitorV2); } catch { }
            int hr = L.OleInitialize(IntPtr.Zero);
            Log($"[Layered] OleInitialize=0x{hr:X8}");
            _defView = FindDefView();
            if (_defView == IntPtr.Zero) { Log("[Layered] 未找到 SHELLDLL_DefView，分层围栏不可用"); return false; }
            Log($"[Layered] defView=0x{_defView.ToInt64():X}");
            NativeMethods.GetWindowRect(_defView, out var dr);

            InitTip();
            SystemEvents.UserPreferenceChanged += OnUserPrefChanged;
            // 分层模式必须自己听显示器插拔：围栏是挂在 DefView 上的子窗，系统不会像顶层窗口那样
            // 帮它搬家，拔掉 HDMI 后它仍停在副屏坐标 → 彻底不可见（FenceWindow 有这段，分层模式漏了）。
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            StartWallpaperWatch();

            foreach (var f in bottomFences)
            {
                double scale = ScaleForFence(f);
                int px = (int)Math.Round(f.X * scale) - dr.Left;
                int py = (int)Math.Round(f.Y * scale) - dr.Top;
                var s = new FenceSurface(f);
                if (s.Create(_defView, px, py, scale)) _surfaces.Add(s);
            }
            foreach (var s in _surfaces) s.ApplySyncMode();     // 监视模式：文件夹实时同步
            return _surfaces.Count > 0;
        }

        // 该围栏所在屏的缩放比（DIP 屏幕坐标 → 物理像素）。找不到按主屏算。
        static double ScaleForFence(Fence f)
        {
            foreach (var s in WF.Screen.AllScreens)
            {
                double sc = Dpi.ScaleOf(s);
                var wa = Dpi.WorkAreaDip(s, sc);
                if (f.X >= wa.Left - 4 && f.X <= wa.Right && f.Y >= wa.Top - 4 && f.Y <= wa.Bottom)
                    return sc;
            }
            var primer = WF.Screen.PrimaryScreen;
            return primer != null ? Dpi.ScaleOf(primer) : 1.0;
        }

        // 运行时新建围栏（App.NewFence 用）
        public static bool CreateFor(Fence fence)
        {
            if (!_started || _defView == IntPtr.Zero) return false;
            NativeMethods.GetWindowRect(_defView, out var dr);
            double scale = ScaleForFence(fence);
            int px = (int)Math.Round(fence.X * scale) - dr.Left;
            int py = (int)Math.Round(fence.Y * scale) - dr.Top;
            var s = new FenceSurface(fence);
            if (s.Create(_defView, px, py, scale))
            {
                _surfaces.Add(s);
                s.ApplySyncMode();
                return true;
            }
            return false;
        }

        public static void Stop()
        {
            ReleaseGhostOverlays();
            foreach (var s in _surfaces) s.Dispose();
            _surfaces.Clear();
            _started = false;
            if (_wallTimer != null) { _wallTimer.Stop(); _wallTimer = null; }
            if (_displayDebounce != null) { _displayDebounce.Stop(); _displayDebounce = null; }
            SystemEvents.UserPreferenceChanged -= OnUserPrefChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            HideToolTip();
            _tipHost?.Dispose(); _tip?.Dispose();
            _tipHost = null; _tip = null;
            try { L.OleUninitialize(); } catch { }
        }

        public static void RefreshAll()
        {
            foreach (var s in _surfaces) s.Refresh();
        }

        // 只刷新单个围栏：重命名/移除条目/切换显示模式等单围栏操作用它，
        // 避免 RefreshAll 逐个 RenderPush(UpdateLayeredWindow) 把其它分层子窗也推到 z 序顶部
        // （表现为"重命名时所有围栏一起浮起"）。目标围栏自身仍会提序，符合"仅当前围栏浮起"。
        public static void RefreshOne(Fence fence)
        {
            var s = _surfaces.FirstOrDefault(x => x.Fence.Id == fence.Id);
            s?.Refresh();
        }

        public static void RemoveByFenceId(string id)
        {
            var s = _surfaces.FirstOrDefault(x => x.Fence.Id == id);
            if (s != null) { s.Dispose(); _surfaces.Remove(s); }
        }

        public static void SetVisibleAll(bool show) { foreach (var s in _surfaces) s.SetVisible(show); }

        public static int SetVisibleByFenceIds(IEnumerable<string> ids, bool show)
        {
            var set = new HashSet<string>(ids);
            int n = 0;
            foreach (var s in _surfaces)
                if (set.Contains(s.Fence.Id)) { s.SetVisible(show); n++; }
            return n;
        }

        public static bool AnyVisibleIn(IEnumerable<string> ids)
        {
            var set = new HashSet<string>(ids);
            return _surfaces.Any(s => set.Contains(s.Fence.Id) && s.IsVisible);
        }
        public static void SendToBackAll() { foreach (var s in _surfaces) s.SendToBack(); }
        public static bool AnyVisible => _surfaces.Any(s => s.IsVisible);
        public static int SurfaceCount => _surfaces.Count;

        public static bool IsPointOver(int x, int y)
        {
            foreach (var s in _surfaces)
            {
                if (!s.IsVisible) continue;
                if (NativeMethods.GetWindowRect(s.Hwnd, out var r) &&
                    x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom) return true;
            }
            return false;
        }

        // ---------- ToolTip ----------
        static void InitTip()
        {
            try
            {
                // 透明宿主：不显示、无激活；ToolTip.Show(text, host, point) 用屏幕坐标
                _tipHost = new WF.Form
                {
                    FormBorderStyle = WF.FormBorderStyle.None,
                    ShowInTaskbar = false,
                    StartPosition = WF.FormStartPosition.Manual,
                    Location = new System.Drawing.Point(-10000, -10000),
                    Size = new System.Drawing.Size(1, 1),
                    Opacity = 0,
                };
                var handle = _tipHost.Handle; // 强制创建句柄
                _tip = new WF.ToolTip { AutoPopDelay = 5000, InitialDelay = 1, ReshowDelay = 1, ShowAlways = true };
            }
            catch (Exception ex) { Log($"[Layered] ToolTip 初始化失败: {ex.Message}"); }
        }

        public static void ShowToolTip(string text)
        {
            if (_tip == null || _tipHost == null || _tipHost.IsDisposed) return;
            try
            {
                var p = WF.Cursor.Position;
                // ToolTip.Show 的 point 相对宿主 client；宿主在 -10000 处，故加上宿主左上偏移换回屏幕坐标
                _tip.Show(text, _tipHost, p.X - _tipHost.Location.X + 12, p.Y - _tipHost.Location.Y + 20);
            }
            catch { }
        }

        public static void HideToolTip()
        {
            try { if (_tip != null && _tipHost != null && !_tipHost.IsDisposed) _tip.Hide(_tipHost); } catch { }
        }

        // ---------- 双击打开 ----------
        public static void OpenItem(Fence fence, FenceItem item)
        {
            try
            {
                string path = item.Path;
                if ((string.IsNullOrEmpty(path) || (!File.Exists(path) && !Directory.Exists(path)))
                    && !string.IsNullOrEmpty(item.TargetPath)
                    && (File.Exists(item.TargetPath) || Directory.Exists(item.TargetPath)))
                    path = item.TargetPath!;
                if (string.IsNullOrEmpty(path) || (!File.Exists(path) && !Directory.Exists(path)))
                {
                    Log($"[Layered] 打开失败（路径不存在）: {path}");
                    // 与旧 FenceWindow.OpenItem 一致：路径没了必须给出用户可见的反馈，
                    // 不能只写日志（分层围栏是桌面子窗，静默返回会被当成"点了没反应"）。
                    System.Windows.MessageBox.Show("找不到文件，原文件可能已被移动或重命名。",
                        "方寸", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                Fangcun.Xichuang.ShellOpen.Open(path);
                Log($"[Layered] 打开 '{item.DisplayName}'");
            }
            catch (Exception ex)
            {
                Log($"[Layered] 打开异常: {ex.Message}");
                System.Windows.MessageBox.Show("无法打开该文件。",
                    "方寸", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // ---------- 右键菜单（全量对齐 FenceWindow）----------
        public static void ShowContextMenu(Fence fence, IntPtr hwnd, FenceItem? item, List<FenceItem>? selected = null)
        {
            try
            {
                var cm = new WF.ContextMenuStrip();
                if (item != null)
                {
                    var targets = (selected != null && selected.Count > 1 && selected.Contains(item)) ? selected : new List<FenceItem> { item };
                    cm.Items.Add("打开", null, (_, _) => { foreach (var it in targets) OpenItem(fence, it); });
                    cm.Items.Add("打开所在位置", null, (_, _) => OpenLocation(item));
                    cm.Items.Add(new WF.ToolStripSeparator());
                    cm.Items.Add(targets.Count > 1 ? $"从围栏移除（{targets.Count}）" : "从围栏移除", null, (_, _) =>
                    {
                        foreach (var it in targets) fence.Items.Remove(it);
                        App.Save(); RefreshOne(fence);
                    });
                    cm.Items.Add(new WF.ToolStripSeparator());
                    cm.Items.Add("复制路径", null, (_, _) =>
                    {
                        try
                        {
                            var sb = new StringBuilder();
                            foreach (var it in targets) sb.AppendLine(ResolvePath(it));
                            WF.Clipboard.SetText(sb.ToString().TrimEnd());
                        }
                        catch { }
                    });
                }
                else
                {
                    cm.Items.Add("重命名", null, (_, _) => RenameFence(fence));
                    cm.Items.Add("栖窗归集", null, (_, _) =>
                    {
                        var paths = fence.Items.Where(it => !it.IsEllipsis && !string.IsNullOrWhiteSpace(it.Path))
                            .Select(it => it.Path).ToList();
                        try { Fangcun.Xichuang.Launcher.ActivateWorkspace(fence.Title, paths); } catch (Exception ex) { Log($"[Layered] 栖窗归集异常: {ex.Message}"); }
                    });
                    var drawer = new WF.ToolStripMenuItem("加入抽屉") { Checked = App.IsDrawerFence(fence) };
                    drawer.Click += (_, _) => App.ToggleDrawerFence(fence.Id);
                    cm.Items.Add(drawer);
                    cm.Items.Add(new WF.ToolStripSeparator());

                    // 预设主题
                    var theme = new WF.ToolStripMenuItem("预设主题");
                    string cur = CurrentTheme(fence);
                    foreach (var (tag, label) in new[] { ("Adaptive", "自适应"), ("Light", "浅色"), ("Dark", "深色"), ("Custom", "自定义") })
                    {
                        var t = tag;
                        var mi = new WF.ToolStripMenuItem(label, null, (_, _) => ApplyTheme(fence, t)) { Checked = cur == t };
                        theme.DropDownItems.Add(mi);
                    }
                    cm.Items.Add(theme);

                    // 显示模式
                    var layout = new WF.ToolStripMenuItem("显示模式");
                    foreach (var (tag, label) in new[] { ("Icon", "图标"), ("List", "列表") })
                    {
                        var t = tag;
                        layout.DropDownItems.Add(new WF.ToolStripMenuItem(label, null, (_, _) =>
                        {
                            fence.Style.ItemLayout = t; App.Save(); RefreshOne(fence);
                        }) { Checked = fence.Style.ItemLayout == t });
                    }
                    cm.Items.Add(layout);

                    // 溢出模式
                    var overflow = new WF.ToolStripMenuItem("溢出模式");
                    foreach (var (tag, label) in new[] { ("Scroll", "滚动"), ("Ellipsis", "省略") })
                    {
                        var t = tag;
                        overflow.DropDownItems.Add(new WF.ToolStripMenuItem(label, null, (_, _) =>
                        {
                            fence.Overflow = t == "Scroll" ? OverflowMode.Scroll : OverflowMode.Ellipsis;
                            App.Save(); RefreshOne(fence);
                        }) { Checked = (t == "Scroll") == (fence.Overflow == OverflowMode.Scroll) });
                    }
                    cm.Items.Add(overflow);

                    // 同步模式
                    var sync = new WF.ToolStripMenuItem("同步模式");
                    sync.DropDownItems.Add(new WF.ToolStripMenuItem("手动", null, (_, _) =>
                    {
                        fence.SyncMode = SyncMode.Manual; App.Save();
                        var s = _surfaces.FirstOrDefault(x => x.Fence.Id == fence.Id); s?.ApplySyncMode();
                    }) { Checked = fence.SyncMode == SyncMode.Manual });
                    sync.DropDownItems.Add(new WF.ToolStripMenuItem("监视文件夹…", null, (_, _) =>
                    {
                        try
                        {
                            new MonitorConfigWindow(fence).ShowDialog();
                            App.Save();
                            var s = _surfaces.FirstOrDefault(x => x.Fence.Id == fence.Id); s?.ApplySyncMode();
                        }
                        catch (Exception ex) { Log($"[Layered] 监视配置异常: {ex.Message}"); }
                    }) { Checked = fence.SyncMode == SyncMode.Watch });
                    cm.Items.Add(sync);

                    // 层叠模式（选项显示中文标签，不再暴露英文枚举名）
                    var layer = new WF.ToolStripMenuItem("层叠模式");
                    foreach (var (m, label) in new[] { (LayerMode.Bottom, "底部"), (LayerMode.Top, "顶部"), (LayerMode.Window, "窗口") })
                    {
                        var mm = m;
                        var it = new WF.ToolStripMenuItem(label, null, (_, _) =>
                        {
                            fence.LayerMode = mm; App.Save();
                            MessageBox.Show("切换层叠模式将在下次启动生效。", "方寸");
                        });
                        it.Checked = fence.LayerMode == mm;
                        layer.DropDownItems.Add(it);
                    }
                    cm.Items.Add(layer);
                    cm.Items.Add(new WF.ToolStripSeparator());
                    cm.Items.Add("围栏设置", null, (_, _) =>
                    {
                        try { new FenceSettingsWindow(fence, null).ShowDialog(); } catch { }
                    });
                    cm.Items.Add("新建围栏", null, (_, _) => App.NewFence());
                    cm.Items.Add("删除围栏", null, (_, _) =>
                    {
                        App.Config.Fences.Remove(fence);
                        App.OnFenceDeleted(fence.Id);
                        App.Save();
                        RemoveByFenceId(fence.Id);
                    });
                }
                var pos = WF.Cursor.Position;
                // 走 MenuDismisser：WPF 消息泵下 ContextMenuStrip 自带的“点外部关闭/ESC 关闭”都不工作，
                // 由它接管生命周期（点任何非菜单处、含桌面 → 消失；ESC → 消失）。
                MenuDismisser.ShowAt(cm, new System.Drawing.Point(pos.X, pos.Y));
            }
            catch (Exception ex) { Log($"[Layered] 菜单异常: {ex.Message}"); }
        }

        static string ResolvePath(FenceItem item)
        {
            if (!string.IsNullOrEmpty(item.TargetPath) && (File.Exists(item.TargetPath) || Directory.Exists(item.TargetPath))) return item.TargetPath!;
            return item.Path;
        }

        static void OpenLocation(FenceItem item)
        {
            try
            {
                string p = ResolvePath(item);
                if (Directory.Exists(p)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{p}\"") { UseShellExecute = true });
                else if (File.Exists(p)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{p}\"") { UseShellExecute = true });
                else
                {
                    // 与旧 FenceWindow.ItemOpenLocation_Click 三级回落完全一致：
                    // 目标不在 → 退回其所在目录（文件删了目录还在时最有用）→ 目录也不在才提示。
                    var dir = Path.GetDirectoryName(p);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
                    else
                    {
                        Log($"[Layered] 打开所在位置失败（路径不存在）: {p}");
                        System.Windows.MessageBox.Show("找不到该文件的位置，原文件可能已被移动或重命名。",
                            "方寸", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
            }
            catch
            {
                System.Windows.MessageBox.Show("无法打开该文件的位置。",
                    "方寸", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        public static void RenameFence(Fence fence)
        {
            // 用 WPF 输入窗（原 WinForms Form.ShowDialog 会误把桌面当 owner 去 EnableWindow(FALSE)，
            // 直接把整个桌面变成"点一下只有提示音"）；弹窗前先放掉可能残留的鼠标捕获。
            try { L.ReleaseCapture(); } catch { }
            var text = TextPromptWindow.Ask("重命名围栏", "围栏名称", fence.Title);
            if (string.IsNullOrWhiteSpace(text) || text == fence.Title) return;
            fence.Title = text.Trim();
            App.Save();
            RefreshOne(fence);
            Log($"[Layered] 重命名 → '{fence.Title}'");
        }

        // ---------- 预设主题（对齐 FenceWindow.ApplyPresetTheme）----------
        static readonly (string Bg, string Bar, string Ink) DarkPreset = ("#80000000", "#33000000", "#FFFFFF");
        static readonly (string Bg, string Bar, string Ink) LightPreset = ("#99FFFFFF", "#C0FFFFFF", "#000000");

        static string CurrentTheme(Fence fence)
        {
            var s = fence.Style;
            if (s.UseWallpaperTint) return "Adaptive";
            if (s.BgColor == DarkPreset.Bg && s.TitleBarColor == DarkPreset.Bar) return "Dark";
            if (s.BgColor == LightPreset.Bg && s.TitleBarColor == LightPreset.Bar) return "Light";
            return "Custom";
        }

        public static void ApplyTheme(Fence fence, string tag)
        {
            var s = fence.Style;
            switch (tag)
            {
                case "Adaptive":
                    s.UseWallpaperTint = true;
                    ApplyWallpaperTint(fence);
                    break;
                case "Light":
                    s.UseWallpaperTint = false;
                    s.BgColor = LightPreset.Bg; s.TitleBarColor = LightPreset.Bar;
                    s.ItemColor = LightPreset.Ink; s.TitleColor = LightPreset.Ink;
                    break;
                case "Dark":
                    s.UseWallpaperTint = false;
                    s.BgColor = DarkPreset.Bg; s.TitleBarColor = DarkPreset.Bar;
                    s.ItemColor = DarkPreset.Ink; s.TitleColor = DarkPreset.Ink;
                    break;
                case "Custom":
                    try { new FenceSettingsWindow(fence, null).ShowDialog(); } catch { }
                    break;
            }
            App.Save(); RefreshOne(fence);
            Log($"[Layered] 主题 '{fence.Title}' → {tag}");
        }

        // 壁纸自适应：一次采样算齐背景/栏底/字色（复用 WallpaperTint）
        static void ApplyWallpaperTint(Fence fence)
        {
            if (!fence.Style.UseWallpaperTint) return;
            try
            {
                var rect = new Rect(fence.X, fence.Y, fence.Width, fence.Height);
                var luma = WallpaperTint.SampleLumaOnce(rect);
                if (!luma.HasValue) return;
                var s = fence.Style;
                s.BgColor = WallpaperTint.GlassFromLuma(luma.Value, false);
                s.TitleBarColor = WallpaperTint.GlassFromLuma(luma.Value, true);
                var ink = WallpaperTint.InkFromLuma(luma.Value);
                s.ItemColor = ink.BodyInk; s.TitleColor = ink.BarInk;
            }
            catch (Exception ex) { Log($"[Layered] 壁纸自适应异常: {ex.Message}"); }
        }

        static void StartWallpaperWatch()
        {
            _lastWallpaperSig = WallpaperTint.GetWallpaperSignature();
            _wallTimer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(2),
                System.Windows.Threading.DispatcherPriority.Background, (_, _) =>
                {
                    if (!_surfaces.Any(s => s.Fence.Style.UseWallpaperTint)) return;
                    var sig = WallpaperTint.GetWallpaperSignature();
                    if (sig != _lastWallpaperSig)
                    {
                        _lastWallpaperSig = sig;
                        foreach (var s in _surfaces) ApplyWallpaperTint(s.Fence);
                        RefreshAll();
                        Log("[Layered] 壁纸变化，已重算自适应");
                    }
                }, System.Windows.Application.Current?.Dispatcher ?? System.Windows.Threading.Dispatcher.CurrentDispatcher);
            _wallTimer.Start();
        }

        // 交互看门狗：清理"左键已松却还挂着拖动/捕获"的粘滞态（App 每秒调一次）。
        public static void WatchdogAll()
        {
            EnsureNoGhostOverlay();
            foreach (var s in _surfaces) s.Watchdog();
        }

        // ---------- 幽灵透明遮罩自愈 ----------
        // 现象（2026-12-21 定位）：Windows 11 小组件等 WebView2 宿主会以「可见 + 分层 LWA_ALPHA 且 alpha=0」
        // 的状态悬在桌面(Progman)正上方（实测主屏 1920x1200 的 (48,453)-(1865,1128) 整块下半屏）。
        // 它肉眼完全不可见，却依然参与命中测试：鼠标落在该区域会被它吃掉，桌面/围栏都收不到消息。
        // 围栏因拖动/缩放时持有 SetCapture 不受影响，一松手/重启就"假死"，且恰好只在主屏下半屏发作。
        // 修复：每秒巡检时扫一遍桌面之上的外来顶层窗，命中「不可见分层透明窗 + 与可见围栏相交」就补
        // WS_EX_TRANSPARENT 让点击穿透；等它恢复正常显示（alpha>0）或不再遮挡时再摘掉。
        static readonly HashSet<IntPtr> _ghostOverlays = new();

        static void EnsureNoGhostOverlay()
        {
            if (_surfaces.Count == 0) return;
            IntPtr progman = L.FindWindow("Progman", null);
            if (progman == IntPtr.Zero) return;

            var rects = new List<NativeMethods.RECT>();
            foreach (var s in _surfaces)
                if (s.IsVisible && NativeMethods.GetWindowRect(s.Hwnd, out var r)) rects.Add(r);

            var blocking = new HashSet<IntPtr>();
            if (rects.Count > 0)
            {
                uint self = (uint)Environment.ProcessId;
                L.EnumWindows((h, _) =>
                {
                    if (h == progman) return false;                    // 只扫桌面之上的顶层窗
                    if (blocking.Contains(h) || !OverlapsAnyFence(h, rects)) return true;
                    if (NativeMethods.GetWindowThreadProcessId(h, out uint pid) == 0 || pid == self) return true;
                    if (IsGhostOverlay(h)) blocking.Add(h);
                    return true;
                }, IntPtr.Zero);
            }

            foreach (var h in blocking)
            {
                if (_ghostOverlays.Contains(h)) continue;
                int ex = NativeMethods.GetWindowLong(h, L.GWL_EXSTYLE);
                if ((ex & L.WS_EX_TRANSPARENT) != 0) continue;          // 本来就穿透，不用管
                NativeMethods.SetWindowLongPtr(h, L.GWL_EXSTYLE, new IntPtr(ex | L.WS_EX_TRANSPARENT));
                if ((NativeMethods.GetWindowLong(h, L.GWL_EXSTYLE) & L.WS_EX_TRANSPARENT) == 0) continue;
                _ghostOverlays.Add(h);
                Log($"[Layered] 检测到不可见透明遮罩挡住围栏，已设为点击穿透：hwnd=0x{h.ToInt64():X} cls={ClassName(h)} '{WindowTitle(h)}'");
            }

            if (_ghostOverlays.Count > 0)
            {
                foreach (var h in _ghostOverlays.Where(x => !blocking.Contains(x)).ToList())
                {
                    _ghostOverlays.Remove(h);
                    if (!NativeMethods.IsWindow(h)) continue;
                    int ex = NativeMethods.GetWindowLong(h, L.GWL_EXSTYLE);
                    if ((ex & L.WS_EX_TRANSPARENT) != 0)
                        NativeMethods.SetWindowLongPtr(h, L.GWL_EXSTYLE, new IntPtr(ex & ~L.WS_EX_TRANSPARENT));
                    Log($"[Layered] 透明遮罩恢复（不再遮挡围栏或已恢复可见）：hwnd=0x{h.ToInt64():X}");
                }
            }
        }

        static void ReleaseGhostOverlays()
        {
            foreach (var h in _ghostOverlays)
            {
                try
                {
                    if (!NativeMethods.IsWindow(h)) continue;
                    int ex = NativeMethods.GetWindowLong(h, L.GWL_EXSTYLE);
                    if ((ex & L.WS_EX_TRANSPARENT) != 0)
                        NativeMethods.SetWindowLongPtr(h, L.GWL_EXSTYLE, new IntPtr(ex & ~L.WS_EX_TRANSPARENT));
                }
                catch { }
            }
            _ghostOverlays.Clear();
        }

        static bool OverlapsAnyFence(IntPtr h, List<NativeMethods.RECT> rects)
        {
            if (!NativeMethods.GetWindowRect(h, out var r)) return false;
            if (r.Right <= r.Left || r.Bottom <= r.Top) return false;
            foreach (var f in rects)
                if (r.Left < f.Right && r.Right > f.Left && r.Top < f.Bottom && r.Bottom > f.Top) return true;
            return false;
        }

        // 「全透明幽灵窗」判定：可见且未 cloaked + 分层 + LWA_ALPHA 且 alpha==0（肉眼完全不可见）
        // + 非桌面/任务栏等外壳窗。用 UpdateLayeredWindow 的窗（拿不到 alpha）一律不碰。
        static bool IsGhostOverlay(IntPtr h)
        {
            try
            {
                if (!NativeMethods.IsWindowVisible(h) || !L.IsWindowEnabled(h)) return false;
                if ((NativeMethods.GetWindowLong(h, L.GWL_EXSTYLE) & L.WS_EX_LAYERED) == 0) return false;
                string cls = ClassName(h);
                if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;
                if (!L.GetLayeredWindowAttributes(h, out _, out byte alpha, out uint flags)) return false;
                if ((flags & L.LWA_ALPHA) == 0 || alpha != 0) return false;
                if (L.DwmGetWindowAttribute(h, L.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
                return true;
            }
            catch { return false; }
        }

        static string ClassName(IntPtr h)
        {
            try
            {
                var sb = new StringBuilder(256);
                L.GetClassName(h, sb, sb.Capacity);
                return sb.ToString();
            }
            catch { return ""; }
        }

        static string WindowTitle(IntPtr h)
        {
            try
            {
                var sb = new StringBuilder(256);
                NativeMethods.GetWindowText(h, sb, sb.Capacity);
                return sb.ToString();
            }
            catch { return ""; }
        }

        // 全局鼠标钩子用：点击落在某个分层围栏之外时清空它的条目选中（分层围栏无激活/焦点事件可依赖）。
        public static void ClearSelectionOutside(int screenX, int screenY)
        {
            foreach (var s in _surfaces)
                try { s.ClearSelectionIfOutside(screenX, screenY); } catch { }
        }

        static void OnUserPrefChanged(object? sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category != UserPreferenceCategory.Desktop) return;
            foreach (var s in _surfaces) ApplyWallpaperTint(s.Fence);
            RefreshAll();
        }

        // ---------- 显示器配置变化（拔/插 HDMI、分辨率、缩放）----------
        // 事件在系统线程发出，且此刻 Screen.AllScreens / DefView 常常还没稳定 → 切回 UI 线程再延后防抖。
        static void OnDisplaySettingsChanged(object? sender, EventArgs e)
        {
            var d = System.Windows.Application.Current?.Dispatcher;
            if (d == null) return;
            d.BeginInvoke(new Action(() =>
            {
                if (!_started) return;
                _displayDebounce?.Stop();
                _displayDebounce = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(350),
                    System.Windows.Threading.DispatcherPriority.Background, (_, _) =>
                    {
                        _displayDebounce?.Stop();
                        RelayoutAfterDisplayChange();
                    }, d);
                _displayDebounce.Start();
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        static void RelayoutAfterDisplayChange()
        {
            if (!_started) return;
            try
            {
                IntPtr dv = FindDefView();
                bool hostChanged = dv != IntPtr.Zero && dv != _defView;
                bool childLost = !hostChanged && _surfaces.Any(s => !s.IsWindowAlive);
                if (hostChanged || childLost)
                {
                    // 桌面壳重建（宿主变化）或子窗被系统销毁 → 旧实例已不可用，整批重建
                    Log($"[Layered] 显示变化导致宿主失效（hostChanged={hostChanged} childLost={childLost}），重建分层围栏");
                    ReleaseGhostOverlays();
                    foreach (var s in _surfaces) s.Dispose();
                    _surfaces.Clear();
                    if (dv != IntPtr.Zero) _defView = dv;
                    if (_defView == IntPtr.Zero) return;
                    NativeMethods.GetWindowRect(_defView, out var r0);
                    int bi = 0;
                    foreach (var f in App.Config.Fences.Where(x => x.LayerMode == LayerMode.Bottom))
                    {
                        var scr0 = App.RelayoutForDisplayChange(f, bi++);
                        double sc0 = Dpi.ScaleOf(scr0);
                        int px0 = (int)Math.Round(f.X * sc0) - r0.Left;
                        int py0 = (int)Math.Round(f.Y * sc0) - r0.Top;
                        var s0 = new FenceSurface(f);
                        if (s0.Create(_defView, px0, py0, sc0)) { _surfaces.Add(s0); s0.ApplySyncMode(); }
                    }
                }
                else
                {
                    NativeMethods.GetWindowRect(_defView, out var dr);
                    int i = 0;
                    foreach (var s in _surfaces)
                    {
                        var scr = App.RelayoutForDisplayChange(s.Fence, i++);
                        double sc = Dpi.ScaleOf(scr);
                        int px = (int)Math.Round(s.Fence.X * sc) - dr.Left;
                        int py = (int)Math.Round(s.Fence.Y * sc) - dr.Top;
                        s.RelocateTo(px, py, sc);
                    }
                }
                App.Save();
                Log("[Layered] 显示器配置变化，分层围栏已重排");
            }
            catch (Exception ex) { Log($"[Layered] 显示器变化重排异常: {ex.Message}"); }
        }

        // ---------- DefView ----------
        static IntPtr FindDefView()
        {
            IntPtr progman = L.FindWindow("Progman", null);
            if (progman != IntPtr.Zero)
            {
                IntPtr direct = L.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (direct != IntPtr.Zero) return direct;
                L.SendMessageTimeout(progman, 0x052C, IntPtr.Zero, IntPtr.Zero, 0, 1000, out _);
            }
            for (int a = 0; a < 4; a++)
            {
                IntPtr found = IntPtr.Zero;
                L.EnumWindows((hwnd, _) =>
                {
                    var sb = new StringBuilder(256);
                    L.GetClassName(hwnd, sb, 256);
                    if (sb.ToString() == "WorkerW")
                    {
                        var d = L.FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
                        if (d != IntPtr.Zero) { found = d; return false; }
                    }
                    return true;
                }, IntPtr.Zero);
                if (found != IntPtr.Zero) return found;
                System.Threading.Thread.Sleep(80);
            }
            return IntPtr.Zero;
        }
    }
}
