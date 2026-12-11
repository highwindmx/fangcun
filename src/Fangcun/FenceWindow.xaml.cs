using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Data;
using System.Windows.Threading;

using Microsoft.Win32;

namespace Fangcun
{
    // 围栏主窗口。架构（2026-09-02 定稿，已发布，本版修正“HwndSource 子窗不分层”导致不可见）：
    // 顶层 WPF Window + AllowsTransparency=True → WPF 在创建时就带上 WS_EX_LAYERED，
    // 圆角(CornerRadius)+半透明(BgColor=#AARRGGBB)由 WPF 原生 per-pixel alpha 合成，无黑底/黑矩形问题。
    // OnSourceInitialized 里 SetParent 到桌面 WorkerW/Progman → 成为桌面子窗 → Win+D 不隐藏。
    // 缩放交回 Windows 原生：WM_NCHITTEST 对边界返回 HT*，系统拖动窗口四边缩放（无手动像素换算，根除“鼠标边界分离”）。
    // 移动：标题栏区返回 HTCAPTION 由系统原生拖动；双击标题进入重命名。
    public partial class FenceWindow : Window
    {
        private readonly Fence _fence;
        private FenceItem? _dragItem;
        private int _insertIndex = -1;           // 拖拽时实时算出的插入位置（0..Count），供 Drop 使用
        private bool _dragging;                  // 正在拖条目：抑制悬停提示，避免提示浮层遮挡插入指示线
        private bool _userMoving;                // 用户正拖着窗口（WM_ENTERSIZEMOVE..EXITSIZEMOVE，移动/缩放都算）：用于判定主动换屏
        private bool _userSizing;                // 用户正拖着窗口边缘缩放（仅 WM_SIZING）：用于判定尺寸回写，移动不算
        private double _sizingDpiScale = 1.0;    // 开始缩放时的 DPI 比例，用于识别"拖拽途中跨了不同缩放的屏"
        private Point _dragStart;
        private int _anchorIndex = -1;   // Shift 多选的锚点
        private bool _suppressClear;      // 点击发生在条目上时抑制“点空白处清空选区”
        private bool _expanded;          // 角标向下撑大（展开全部）态：点击后保持显示全部；用户手动缩回则自动退回截断态
        private double _normalHeight;
        // 尺寸守护：配置里的 Width/Height 是唯一权威。只有用户拖窗口边缘（_userSizing）才允许改变尺寸；
        // Windows 贴靠/最大化/显示器迁移等会绕过 WM_SIZING 直接改窗口矩形，导致"配置没变但窗口变大"。
        private bool _sizeGuardArmed;            // Loaded 之后才启用，避开初始化布局的中间尺寸
        private bool _sizeGuardBusy;             // 正在按配置恢复，防止 SizeChanged 递归
        // 点击围栏外取消选中由 App 层的【单一全局鼠标钩子】统一分发（原来每个围栏各装一条 WH_MOUSE_LL）。
        // 监视模式：文件夹监视器（FileSystemWatcher）。仅 SyncMode==Watch 时启用。
        private FileSystemWatcher? _watcher;

        // 心跳：reparent 态下检测桌面父窗口（Explorer 重启）失效则重挂
        private readonly DispatcherTimer _heartbeat = new() { Interval = TimeSpan.FromSeconds(3) };

        // 快收唤出会激活桌面 → owner=桌面的置底围栏被连带抬起。根治：判定桌面双击时同步摘掉 owner，
        // 菜单关闭后恢复。_favOwnerDetached 标记"当前处于快收临时摘 owner 态"，让心跳不要重挂。
        // 兜底定时器：若菜单最终没弹出（判定后被取消）导致 Closed 不触发，到点强制恢复 owner，
        // 防止围栏永久失去 Win+D 免疫。
        private bool _favOwnerDetached;
        private readonly DispatcherTimer _favOwnerFallback = new() { Interval = TimeSpan.FromMilliseconds(2500) };

        private IntPtr _hwnd;
        private IntPtr _desktopHost;   // 桌面 owner（SHELLDLL_DefView），设 owner 后窗口仍顶层、坐标不变
        private bool _reparented;      // = 是否已成功设 owner（Win+D 免疫）
        private static bool _sent052C;

        private string? _manualBg;          // 随桌面自适应关闭时要还原的手动背景色
        private string? _manualTitleBar;    // 随桌面自适应关闭时要还原的手动栏底色
        private string? _manualItemColor;   // 随桌面自适应关闭时要还原的手动条目字体色
        private string? _manualTitleColor;  // 随桌面自适应关闭时要还原的手动标题/按钮字色
        private bool _tintApplied;          // 是否已把 BgColor/TitleBarColor/字色覆盖为壁纸自适应值
        private bool _closed;
        private readonly bool _sendBackOnLoad; // 启动还原的围栏：Loaded 后沉到桌面层，不盖住正在用的应用窗口

        // 壁纸轮询：记录上次壁纸签名（路径|时间戳），心跳比对变化时重算自适应（兜底第三方换壁纸不触发系统事件）
        private string? _lastTintSig;
        // 背景/栏底原始绑定（构造后捕获），变色淡入时临时解绑再于动画结束复原
        private Binding? _bgBinding, _barBinding;
        // 拖动/缩放 debounce：自适应开启时，移动或缩放围栏后延迟 200ms 重算自适应（避免拖动每帧都 LockBits 采样壁纸卡顿）
        private readonly DispatcherTimer _tintDebounce = new() { Interval = TimeSpan.FromMilliseconds(200) };
        // 抽屉 JumpList 刷新 debounce：条目增删或属性变化时批量合并，避免文件监视器批量变更反复写跳转列表
        private readonly DispatcherTimer _drawerRefreshDebounce = new() { Interval = TimeSpan.FromMilliseconds(150) };

        // ---------- 主题预设（浅色/深色），值与"背景样式/栏底/字色"全套匹配 ----------
        // "主题"菜单按"当前 Style 颜色==哪套预设"决定勾选；都不是 → 判为自定义。
        private static readonly (string Bg, string Bar, string Ink) DarkPreset = ("#80000000", "#33000000", "#FFFFFF");
        private static readonly (string Bg, string Bar, string Ink) LightPreset = ("#99FFFFFF", "#C0FFFFFF", "#000000");

        public FenceWindow(Fence fence, bool sendToBackOnLoad = false)
        {
            _fence = fence;
            _sendBackOnLoad = sendToBackOnLoad;
            DataContext = _fence;
            InitializeComponent();

            // 捕获背景/栏底原始绑定，供变色淡入时临时解绑、动画结束复原（保持与 Style.* 的双向绑定）
            _bgBinding = BindingOperations.GetBinding(RootBorder, BackgroundProperty);
            _barBinding = BindingOperations.GetBinding(TitleBar, BackgroundProperty);

            // 顶层窗口直接用 WPF 逻辑坐标定位（WPF 自动处理 DPI），无需手动像素换算
            Left = _fence.X;
            Top = _fence.Y;
            Width = _fence.Width;

            // 折叠前高度单独持久化（NormalHeight）：折叠只把窗口缩到 40，不覆盖用户设定的高度。
            // 旧配置没有 NormalHeight，或 Height 被折叠态污染成 40 时，退回默认 320。
            _normalHeight = _fence.Collapsed
                ? (_fence.NormalHeight > 80 ? _fence.NormalHeight : 320)
                : (_fence.Height > 80 ? _fence.Height : 320);
            _fence.NormalHeight = _normalHeight;
            Height = _fence.Collapsed ? 40 : _normalHeight;
            if (!_fence.Collapsed) _fence.Height = _normalHeight;
            Scroller.Visibility = _fence.Collapsed ? Visibility.Collapsed : Visibility.Visible;
            _fence.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(Fence.Collapsed))
                    Scroller.Visibility = _fence.Collapsed ? Visibility.Collapsed : Visibility.Visible;
                else if (e.PropertyName == nameof(Fence.Overflow))
                    ApplyOverflowMode();
            };
            // 围栏条目增删改/重排，以及条目内部属性（重命名/换图标）变化后，若它是任务栏抽屉的数据源，
            // 都要同步刷新系统 JumpList。用 150ms 节流避免文件监视器批量变更时反复写跳转列表。
            _fence.Items.CollectionChanged += DrawerItemsOnCollectionChanged;
            _drawerRefreshDebounce.Tick += (_, _) => { _drawerRefreshDebounce.Stop(); if (App.IsDrawerFence(_fence)) App.RefreshJumpList(); };
            // 旧配置迁移：快捷方式条目补上解析目标、显示名去掉 .lnk（启动后随 App.Save() 落盘，只跑一次）
            foreach (var it in _fence.Items) NormalizeItem(it);
            // 迁移已完成，再挂属性订阅，避免启动时批量改属性触发无谓刷新
            foreach (var it in _fence.Items) it.PropertyChanged += DrawerItemOnPropertyChanged;
            ApplyOverflowMode();

            // 随桌面自适应：勾选/取消时实时覆盖或还原背景；监听系统壁纸变更自动刷新
            _fence.Style.PropertyChanged += Style_PropertyChanged;
            SystemEvents.UserPreferenceChanged += OnUserPrefChanged;
            if (_fence.Style.UseWallpaperTint) ApplyWallpaperTint();

            // 重命名编辑态：窗口失去激活时立即收尾，避免 TextBox 卡在编辑态。
            // （激活失败、焦点从未建立的场景再由 StartRename 的焦点检查与心跳兜底。）
            Deactivated += (_, _) => { if (!_closed) CommitRename("窗口失焦"); };

            Loaded += (_, _) =>
            {
                _titleBarHeight = Math.Max(26, TitleBar.ActualHeight);
                ApplyClip();
                // 启动还原的围栏：reparent(设 owner=桌面)后沉到桌面层，避免刚启动就盖住用户正在用的窗口；
                // 置底模式亦在加载完成后再沉底一次（与 ApplyLayerMode 的初始化呼应，确保不盖住应用窗口）。
                if (_sendBackOnLoad || _fence.LayerMode == LayerMode.Bottom) SendToBack();
                // 布局稳定后再启用尺寸守护，并立即校验一次：启动后窗口可能已被外部（贴靠/显示器迁移）撑大
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                    (Action)(() => { _sizeGuardArmed = true; EnforceConfiguredSize(); }));
            };
            SizeChanged += (_, _) =>
            {
                _titleBarHeight = Math.Max(26, TitleBar.ActualHeight);
                // 尺寸绝不在 SizeChanged 里写回模型！
                // 这里曾有旁路：_userSizing 为真时写 _fence.Width/Height，而 LocationChanged 里
                // 无条件的 Save() 会把它持久化——绕过 WM_EXITSIZEMOVE 的日志/DPI/折叠态检查。
                // 移动窗口被副屏边界夹取、跨 DPI 重算、分辨率变更、拔插屏幕都会触发 SizeChanged，
                // 尺寸就是这样被系统悄悄改大且不留 CommitSize 日志的。
                // 现在尺寸只在 WM_EXITSIZEMOVE 一处统一落盘（见 HwndHook）。
                ApplyClip();
                // 省略模式：布局/尺寸变化后刷新右下角截断计数角标
                if (_fence.Overflow == OverflowMode.Ellipsis) RefreshBadge();
                // 自适应开启时，缩放围栏后延迟重算，使背景随所在桌面区域变化（缺陷2）
                if (_fence.Style.UseWallpaperTint) { _tintDebounce.Stop(); _tintDebounce.Start(); }
                // 尺寸守护：非用户拖边缘造成的偏离，一律按配置恢复（详见 EnforceConfiguredSize）
                EnforceConfiguredSize();
            };
            LocationChanged += (_, _) =>
            {
                // owner 模式下窗口仍是顶层，Left/Top 恒为屏幕坐标，写回无污染风险
                _fence.X = Left;   // 位置写回（尺寸不在这里写，见 SizeChanged / EnforceConfiguredSize）
                _fence.Y = Top;
                UpdateScreenMemory();   // 仅当记住的显示器在场才更新记忆，副屏拔掉时不覆盖
                Save();
                // 自适应开启时，移动围栏后延迟重算，使背景随所在桌面区域变化（缺陷2）
                if (_fence.Style.UseWallpaperTint) { _tintDebounce.Stop(); _tintDebounce.Start(); }
            };

            _heartbeat.Tick += Heartbeat_Tick;
            _heartbeat.Start();

            // 快收桌面双击时摘 owner、菜单关闭后恢复；兜底定时器防菜单没弹出时 owner 永久丢失。
            _favOwnerFallback.Tick += (_, _) =>
            {
                _favOwnerFallback.Stop();
                if (_favOwnerDetached)
                {
                    Log("快收兜底：菜单未关闭但已超时，恢复桌面 owner");
                    RestoreOwnerAfterFavorites();
                }
            };
            App.FavoritesOwnerDetach += OnFavoritesOwnerDetach;
            App.FavoritesOwnerRestore += OnFavoritesOwnerRestore;

            // 拖动/缩放后重算自适应：停止操作 200ms 后再算一次，使背景随围栏所在桌面区域变化（缺陷2）
            _tintDebounce.Tick += (_, _) =>
            {
                _tintDebounce.Stop();
                if (!_closed && _fence.Style.UseWallpaperTint) ApplyWallpaperTint();
            };
            Log($"FenceWindow ctor: '{_fence.Title}' at ({_fence.X},{_fence.Y}) {_fence.Width}x{_fence.Height}");
            App.RegisterWindow(this); // 供托盘"隐藏/显示所有围栏"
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

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            _hwnd = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(_hwnd).AddHook(HwndHook);
            ApplyLayerMode();            // 按 LayerMode 应用 owner / Topmost / 不激活 / z 序（内部按需 reparent 到桌面）
            ApplySyncMode();             // 按 SyncMode 启动/关闭文件夹监视（重启恢复时若配置为监视则自动接管）
            // 多显示器插拔：副屏插回时自动把本围栏还原到其记忆的相对位置（无需重启）
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += SystemEvents_DisplaySettingsChanged;
            Closed += (_, _) =>
            {
                DisposeWatcher();
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= SystemEvents_DisplaySettingsChanged;
            };
        }

        // ---------- 跨显示器记忆（副屏拔插后还原位置）----------
        // 两套位置各记一份、互不覆盖：
        //   主记忆 ScreenId/RelX/RelY        —— 围栏"应该待在哪块屏、屏上哪个位置"（副屏在场时用它）
        //   兜底记忆 FallbackScreenId/RelX/Y —— 主记忆的屏不在场时，停放在当前屏（通常是主屏）的位置
        // 这样副屏拔掉后摆在主屏的位置被记住，重插副屏仍回副屏，再次拔掉又回到那个主屏位置。
        private void UpdateScreenMemory()
        {
            try
            {
                // 用窗口中心的屏幕坐标判定所在显示器，而非 Screen.FromHandle(_hwnd)：
                // 挂桌面壳(owner=SHELLDLL_DefView)的分层顶层窗经 FromHandle/MonitorFromWindow 常误报主屏，
                // 会把 ScreenId 错记成主屏并落盘，导致重启后按“主屏”还原。FromPoint 基于真实位置，免疫该失真。
                var center = new System.Drawing.Point(
                    (int)(Left + Math.Max(ActualWidth, 1) / 2),
                    (int)(Top + Math.Max(ActualHeight, 1) / 2));
                var cur = System.Windows.Forms.Screen.FromPoint(center);
                var wa = cur.WorkingArea;
                double relX = Left - wa.Left, relY = Top - wa.Top;

                bool rememberedPresent = !string.IsNullOrEmpty(_fence.ScreenId)
                    && System.Windows.Forms.Screen.AllScreens.Any(s => s.DeviceName == _fence.ScreenId);

                // ① 主记忆的屏在场，且窗口就在它上面 → 更新主记忆
                if (rememberedPresent && _fence.ScreenId == cur.DeviceName)
                {
                    _fence.RelX = relX;
                    _fence.RelY = relY;
                    return;
                }

                // ② 主记忆的屏在场，且【用户正拖着围栏】跨到别的屏 → 主动换屏：改写主记忆，兜底记忆作废。
                //    限定 _userMoving（拖动，含移动/缩放；不能用 _userSizing——那只在拖边缘缩放时为真，
                //    单纯把围栏拖到别的屏就识别不到）。副屏刚插回时系统先把窗口留在主屏、随后才由
                //    DisplaySettingsChanged 还原回副屏；那一瞬间 _userMoving=false，不会被误判成换屏。
                if (rememberedPresent && _userMoving)
                {
                    string oldId = _fence.ScreenId ?? "";
                    _fence.ScreenId = cur.DeviceName;
                    _fence.RelX = relX;
                    _fence.RelY = relY;
                    _fence.FallbackScreenId = null;
                    _fence.FallbackRelX = 0;
                    _fence.FallbackRelY = 0;
                    Log($"UpdateScreenMemory: 换屏 {oldId} -> {_fence.ScreenId} (RelX={relX:0}, RelY={relY:0})");
                    return;
                }

                // ③ 主记忆的屏不在场（副屏被拔）：此刻在主屏只是系统兜底，绝不覆盖主记忆。
                //    兜底记忆只在【用户自己拖动】时写：否则拔掉副屏的瞬间系统把窗口甩到主屏，
                //    LocationChanged 会把上次用户摆好的主屏位置覆盖掉 —— 这正是"回到主屏的位置
                //    不是上次记住的地址"的根因。
                if (_userMoving)
                {
                    _fence.FallbackScreenId = cur.DeviceName;
                    _fence.FallbackRelX = relX;
                    _fence.FallbackRelY = relY;
                    Log($"UpdateScreenMemory: 兜底位 {cur.DeviceName} (RelX={relX:0}, RelY={relY:0})");
                }

                // 老配置没有主记忆：顺手把当前位置记成主记忆（初始化时也要记，不限定拖动）
                if (string.IsNullOrEmpty(_fence.ScreenId))
                {
                    _fence.ScreenId = cur.DeviceName;
                    _fence.RelX = relX;
                    _fence.RelY = relY;
                }
            }
            catch (Exception ex)
            {
                Log($"UpdateScreenMemory 异常: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // 显示器配置变化（拔/插副屏）：
        //   记忆的显示器重新出现 → 还原到它的相对位置；
        //   记忆的显示器仍不在、而窗口被系统甩到所有屏幕之外 → 用兜底记忆救回来（其余情况交给系统/用户拖动）。
        private void SystemEvents_DisplaySettingsChanged(object? sender, EventArgs e)
        {
            try
            {
                if (!string.IsNullOrEmpty(_fence.ScreenId))
                {
                    var scr = System.Windows.Forms.Screen.AllScreens.FirstOrDefault(s => s.DeviceName == _fence.ScreenId);
                    if (scr != null)
                    {
                        PlaceRelative(scr, _fence.RelX, _fence.RelY);
                        return;
                    }
                }
                if (IsOffAllScreens() && !string.IsNullOrEmpty(_fence.FallbackScreenId))
                {
                    var fb = System.Windows.Forms.Screen.AllScreens.FirstOrDefault(s => s.DeviceName == _fence.FallbackScreenId);
                    if (fb != null) PlaceRelative(fb, _fence.FallbackRelX, _fence.FallbackRelY);
                }
            }
            catch { }
        }

        // 按「某显示器工作区左上角 + 相对偏移」摆放，并夹回该工作区内
        private void PlaceRelative(System.Windows.Forms.Screen scr, double relX, double relY)
        {
            var wa = scr.WorkingArea;
            Left = wa.Left + relX;
            Top = wa.Top + relY;
            if (Left < wa.Left) Left = wa.Left + 8;
            if (Top < wa.Top) Top = wa.Top + 8;
            // 夹取必须用【配置尺寸】而非运行时 Width/Height：DPI 变更瞬间 WPF 会把 DIP 尺寸乘缩放比，
            // 用被污染的值夹取会把位置也算歪（表现为拔插后围栏位置跟着跑）。
            double cfgW = _fence.Width, cfgH = _fence.Collapsed ? _titleBarHeight : _fence.Height;
            if (Left + cfgW > wa.Right) Left = wa.Right - cfgW - 8;
            if (Top + cfgH > wa.Bottom) Top = wa.Bottom - cfgH - 8;
            _fence.X = Left;
            _fence.Y = Top;
            Save();
            // 自适应开启时，跨屏移动后重算背景
            if (_fence.Style.UseWallpaperTint) { _tintDebounce.Stop(); _tintDebounce.Start(); }
            // 显示变更后系统可能继续调整窗口矩形，延后再守护一次（此时 DPICHANGED 已处理完）
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                (Action)EnforceConfiguredSize);
        }

        // 窗口是否已经落在所有显示器的工作区之外（拔屏后系统没搬或搬歪的场景）
        private bool IsOffAllScreens()
        {
            var rect = new System.Drawing.Rectangle(
                (int)Left, (int)Top,
                Math.Max((int)ActualWidth, 1), Math.Max((int)ActualHeight, 1));
            foreach (var s in System.Windows.Forms.Screen.AllScreens)
                if (System.Drawing.Rectangle.Intersect(rect, s.WorkingArea).Width > 0) return false;
            return true;
        }

        // ---------- 层叠模式（置底 / 置顶 / 窗口）----------
        // 关键约束：Windows 里「owner=桌面（Win+D 免疫）」与「浮到所有普通窗口之上」互斥——
        //   被拥有的窗口必须始终待在 owner 之上，而桌面 owner(SHELLDLL_DefView) 位于 z 序最底层，
        //   所以挂了桌面 owner 的窗口永远浮不到普通窗口上面（即使加了 WS_EX_TOPMOST 也被钉在桌面层之上、普通窗口之下）。
        // 因此三种模式各自成立、不互相叠加：
        //   置底：owner=桌面（Win+D 不隐藏）+ 不激活 + 沉到桌面层之上、普通窗口之下（默认，等同原行为）。
        //   置顶：解除桌面 owner，用 SetWindowPos(HWND_TOPMOST) 成为真正的「总在最前」窗口（始终在普通窗口之上）；
        //         不抢焦点（WS_EX_NOACTIVATE）；代价是 Win+D 会像普通置顶窗一样被隐藏（Windows 置顶窗的标准行为，无法与桌面 owner 共存）。
        //   窗口：解除桌面 owner、去掉置顶、去掉不激活 → 独立顶层窗口，随普通窗口 z 序、可聚焦、Win+D 会最小化、可 Alt+Tab。
        // 切换模式时直接调用本方法即可即时生效（属性已先写回 _fence 并由 Save 持久化）。
        internal void ApplyLayerMode()
        {
            if (_hwnd == IntPtr.Zero) return;
            try
            {
                LayerMode mode = _fence.LayerMode;

                // 桌面 owner：仅置底需要（Win+D 免疫）；置顶/窗口都解除（挂了桌面 owner 会钉死在底层带，无法浮到普通窗口上）
                if (mode == LayerMode.Bottom)
                {
                    if (!_reparented) ReparentToDesktop();
                }
                else if (_reparented)
                {
                    NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_HWNDPARENT, IntPtr.Zero);
                    _reparented = false;
                    _desktopHost = IntPtr.Zero;
                }

                // 不激活样式：置底/置顶不抢焦点；窗口允许正常激活（点击即聚焦，失焦自然下沉）
                SetNoActivate(mode != LayerMode.Window);

                // z 序 / topmost 带：必须用 SetWindowPos 的锚点物理地移入/移出 topmost 带。
                // 仅用 SetWindowLong 改 WS_EX_TOPMOST 位是不可靠的——窗口仍会卡在 topmost 带里，
                // 导致切回「窗口/置底」后即使清了样式位，失焦也不下沉、仍浮在普通窗口之上。
                uint swp = NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE;
                switch (mode)
                {
                    case LayerMode.Top:
                        // 不挂桌面 owner + 进 topmost 带 → 真正总在最前（Win+D 会随之隐藏，标准置顶窗行为）
                        NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0, swp);
                        break;

                    case LayerMode.Window:
                        // 退出 topmost 带 → 回归普通 z 序带；再提到普通带最前一次，之后随点击/Alt+Tab 自然变化（失焦即下沉）
                        NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0, swp);
                        NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOP, 0, 0, 0, 0, swp);
                        break;

                    case LayerMode.Bottom:
                    default:
                        // 退出 topmost 带 → 回归普通 z 序带；再沉底（桌面 owner 之上、普通窗口之下）
                        NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0, swp);
                        SendToBack();
                        break;
                }
                Log($"ApplyLayerMode: {mode} reparented={_reparented}");
            }
            catch (Exception ex)
            {
                Log($"ApplyLayerMode 异常: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ---------- 同步模式（手动 / 监视）----------
        // 监视模式：用 FileSystemWatcher 监视 WatchPath 文件夹，按 WatchFilter 后缀筛选，
        // 把文件夹内的文件实时同步进围栏（新增→加入、删除→移除、重命名→更新路径/名称）。
        // 围栏成为该文件夹的“活镜像”；双击打开仍指向真实文件/快捷方式。
        internal void ApplySyncMode()
        {
            if (_closed) return;
            DisposeWatcher();
            if (_fence.SyncMode != SyncMode.Watch) return;       // 手动模式：不监视
            if (string.IsNullOrWhiteSpace(_fence.WatchPath) || !Directory.Exists(_fence.WatchPath))
            {
                Log($"ApplySyncMode: 监视路径无效或不存在: '{_fence.WatchPath}'");
                return;
            }
            try
            {
                var w = new FileSystemWatcher(_fence.WatchPath)
                {
                    Filter = "*.*",                 // 多后缀统一用 *.*，再按扩展名手动筛选
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                };
                w.Created += (_, e) => OnWatchCreated(e.FullPath);
                w.Deleted += (_, e) => OnWatchDeleted(e.FullPath);
                w.Renamed += (_, e) => OnWatchRenamed(e.OldFullPath, e.FullPath);
                w.Error += Watcher_Error;
                w.EnableRaisingEvents = true;
                _watcher = w;
                // 进入/重启监视：以文件夹当前内容为准全量重建（清掉旧条目，载入全部匹配项）
                ResyncFromFolder();
                Log($"ApplySyncMode: 监视已启动 -> {_fence.WatchPath} (filter='{_fence.WatchFilter}')");
            }
            catch (Exception ex)
            {
                Log($"ApplySyncMode 异常: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private void DisposeWatcher()
        {
            try { _watcher?.Dispose(); } catch { }
            _watcher = null;
        }

        // 解析 WatchFilter 为小写扩展名集合（含前导点，如 ".txt"）。空集合=不过滤（全部）。
        private HashSet<string> ParseFilters()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(_fence.WatchFilter)) return set;
            foreach (var raw in _fence.WatchFilter.Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var s = raw.Trim().ToLowerInvariant();
                if (s.Length == 0) continue;
                if (s == "*" || s == "*.*") continue;            // 通配=全部
                if (s.StartsWith(".")) s = s.TrimStart('*');     // "*.txt" -> ".txt"
                else s = "." + s.TrimStart('*').TrimStart('.');  // "txt" -> ".txt"
                set.Add(s);
            }
            return set;
        }

        private bool MatchesFilter(string path)
        {
            var filters = ParseFilters();
            if (filters.Count == 0) return true;                // 不过滤：全部文件
            return filters.Contains(Path.GetExtension(path));
        }

        // 以文件夹当前内容为准全量重建围栏条目（进入/重启监视时调用）
        private void ResyncFromFolder()
        {
            if (!Directory.Exists(_fence.WatchPath)) return;
            try
            {
                var filters = ParseFilters();
                var files = Directory.EnumerateFileSystemEntries(_fence.WatchPath)
                    .Where(p => filters.Count == 0 || filters.Contains(Path.GetExtension(p)))
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                Dispatcher.Invoke(() =>
                {
                    _fence.Items.Clear();
                    foreach (var p in files)
                        _fence.Items.Add(CreateItem(p));
                    Reindex(); Save(); ScheduleBadgeUpdate();
                });
            }
            catch (Exception ex)
            {
                Log($"ResyncFromFolder 异常: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private void OnWatchCreated(string path)
        {
            if (!MatchesFilter(path)) return;
            Dispatcher.Invoke(() =>
            {
                if (_fence.Items.Any(x => x.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) return;
                _fence.Items.Add(CreateItem(path));
                Reindex(); Save(); ScheduleBadgeUpdate();
            });
        }

        private void OnWatchDeleted(string path)
        {
            Dispatcher.Invoke(() =>
            {
                var it = _fence.Items.FirstOrDefault(x => x.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
                if (it != null) { _fence.Items.Remove(it); Reindex(); Save(); ScheduleBadgeUpdate(); }
            });
        }

        private void OnWatchRenamed(string oldPath, string newPath)
        {
            Dispatcher.Invoke(() =>
            {
                var it = _fence.Items.FirstOrDefault(x => x.Path.Equals(oldPath, StringComparison.OrdinalIgnoreCase));
                if (it != null)
                {
                    it.Path = newPath;
                    var fresh = CreateItem(newPath);      // 重新解析目标/图标（.lnk 可能被换成别的程序或图标）
                    it.TargetPath = fresh.TargetPath;
                    it.IconPath = fresh.IconPath;
                    it.IconIndex = fresh.IconIndex;
                    it.DisplayName = fresh.DisplayName;
                    Save(); ScheduleBadgeUpdate();
                }
                else if (MatchesFilter(newPath))   // 重命名后也匹配筛选：当作新增处理
                {
                    _fence.Items.Add(CreateItem(newPath));
                    Reindex(); Save(); ScheduleBadgeUpdate();
                }
            });
        }

        private void Watcher_Error(object sender, ErrorEventArgs e)
        {
            // 内部缓冲区溢出等错误：重建监视器（常见原因：短时间内大量文件变动）
            Log($"Watcher_Error: {e.GetException().Message}，尝试重建监视");
            ApplySyncMode();
        }

        // ---------- 点击围栏外取消选中 ----------
        // 围栏是 WS_EX_NOACTIVATE（点击不抢焦点），所以点击外部不会触发 Deactivated，只能靠全局钩子。
        // 钩子已收敛到 App 层单例（一个进程只装一条 WH_MOUSE_LL），这里只提供本窗口的判定入口。
        public void ClearSelectionIfOutside(int screenX, int screenY)
        {
            // 低频钩子回调：无选中项且不在重命名态就直接返回，连 GetWindowRect 都不做
            bool renaming = TitleEdit.Visibility == Visibility.Visible;
            if (_hwnd == IntPtr.Zero || (!renaming && !_fence.Items.Any(x => x.IsSelected))) return;
            NativeMethods.GetWindowRect(_hwnd, out NativeMethods.RECT r);
            bool inside = screenX >= r.Left && screenX <= r.Right && screenY >= r.Top && screenY <= r.Bottom;
            if (!inside)
            {
                // 重命名编辑态兜底：点围栏外时 TextBox 未必能收到 LostFocus（例如点中的是另一个
                // WS_EX_NOACTIVATE 围栏/桌面，焦点根本没转移），会导致编辑态卡死、标题变成 HTCLIENT、
                // NOACTIVATE 样式也不恢复——表现为围栏“点不动”，挪一下位置才恢复。
                if (TitleEdit.Visibility == Visibility.Visible)
                    Dispatcher.BeginInvoke((Action)(() => { if (!_closed) CommitRename("外部点击"); }));
                if (_fence.Items.Any(x => x.IsSelected))
                    Dispatcher.BeginInvoke((Action)ClearSelection);
            }
        }

        // ---------- 桌面常驻：把窗口 owner 设为桌面 SHELLDLL_DefView（Win+D 不隐藏） ----------
        // 关键认知（2026-09-02 14:05→本版）：之前一路用 SetParent(把窗变 WS_CHILD 子窗)去贴桌面，
        // 在本机反复失败/不可见：①贴 Progman → `reparented=False`（AllowsTransparency 分层窗跨进程
        // SetParent 不生效，坐标被改却不显示→不可见）；②只贴可见 WorkerW → 本机常常找不到可见含
        // DefView 的 WorkerW → 回退顶层 → Win+D 仍隐藏。
        // 正解（winsoft666 逃逸 Win+D 三法之"方式二"）：**不改父窗，只把窗口的【所有者 owner】设为
        // SHELLDLL_DefView**（`SetWindowLongPtr(hwnd, GWL_HWNDPARENT, defView)`）。窗口仍是独立顶层窗：
        //   - layered/AllowsTransparency 正常合成（不再被改成子窗 → 无黑底/不可见）；
        //   - 坐标仍是屏幕坐标（不引入父相对负坐标污染）；
        //   - owner 归属桌面 → Win+D"显示桌面"的最小化遍历视其为桌面一部分 → **不隐藏**。
        // 该方法与 SetParent 完全不同：SetParent 建子窗关系（WS_CHILD），GWL_HWNDPARENT 建 owner 关系（顶层+owned）。
        private void ReparentToDesktop()
        {
            try
            {
                var defView = FindDefView();
                if (defView == IntPtr.Zero)
                {
                    Log("Reparent: 未找到 SHELLDLL_DefView 桌面宿主，保持独立顶层窗口（Win+D 不免疫）");
                    _reparented = false;
                    return;
                }
                _desktopHost = defView;
                // 设 owner（不是 SetParent 子窗）。窗口保持顶层，坐标/分层不受影响。
                NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_HWNDPARENT, defView);
                _reparented = NativeMethods.GetWindow(_hwnd, NativeMethods.GW_OWNER) == defView;
                int ex = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWLP_EXSTYLE);
                Log($"Reparent(owner): defView={defView} owned={_reparented} layered={(ex & NativeMethods.WS_EX_LAYERED) != 0} at({_fence.X},{_fence.Y}) {_fence.Width}x{_fence.Height}");
            }
            catch (Exception ex)
            {
                Log($"Reparent 异常: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // 不激活样式（WS_EX_NOACTIVATE）：点击围栏不抢前台焦点，Z 序原地不动，绝不盖住正在用的应用窗口。
        // 重命名编辑态需临时移除该样式并 Activate，使 TextBox 能获取键盘焦点；提交后恢复。
        // 窗口模式不参与不激活（点击应可正常聚焦，像普通窗口），即便 enable=true 也不强制设置。
        private void SetNoActivate(bool enable)
        {
            try
            {
                int ex = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWLP_EXSTYLE);
                bool want = enable && _fence.LayerMode != LayerMode.Window;
                if (want) ex |= (int)NativeMethods.WS_EX_NOACTIVATE;
                else ex &= ~(int)NativeMethods.WS_EX_NOACTIVATE;
                NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWLP_EXSTYLE, new IntPtr(ex));
            }
            catch { }
        }

        private static string ClassName(IntPtr h)
        {
            try
            {
                var s = new System.Text.StringBuilder(256);
                NativeMethods.GetClassName(h, s, s.Capacity);
                return s.ToString();
            }
            catch { return "?"; }
        }

        // 定位桌面 SHELLDLL_DefView 窗口（桌面图标容器）。顺序：
        //   1) Progman 的直接子窗；
        //   2) 先给 Progman 发 0x052C 让 explorer 生成承载 DefView 的 WorkerW（异步，短重试），
        //      再枚举所有顶层窗找含 SHELLDLL_DefView 的（WorkerW 可见性不做硬要求，找到即用）。
        // 找不到才返回 IntPtr.Zero（保持独立顶层）。
        private IntPtr FindDefView()
        {
            var progman = NativeMethods.FindWindow("Progman", null);

            IntPtr direct = IntPtr.Zero;
            if (progman != IntPtr.Zero)
                direct = NativeMethods.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (direct != IntPtr.Zero) return direct;

            if (!_sent052C && progman != IntPtr.Zero)
            {
                NativeMethods.SendMessageTimeout(progman, 0x052C, IntPtr.Zero, IntPtr.Zero, 0, 1000, out _);
                _sent052C = true;
            }

            for (int attempt = 0; attempt < 4; attempt++)
            {
                // 直接在 DefView 所在 WorkerW/其他宿主里找
                IntPtr found = IntPtr.Zero;
                IntPtr top = IntPtr.Zero;
                NativeMethods.EnumWindows((hwnd, _) =>
                {
                    // 只查 WorkerW / Progman 这两类桌面壳窗口内部
                    var cls = new System.Text.StringBuilder(256);
                    NativeMethods.GetClassName(hwnd, cls, cls.Capacity);
                    if (cls.ToString() != "WorkerW") return true;
                    var def = NativeMethods.FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
                    if (def != IntPtr.Zero) { found = def; return false; }
                    return true;
                }, IntPtr.Zero);
                if (found != IntPtr.Zero) return found;

                if (progman != IntPtr.Zero)
                {
                    direct = NativeMethods.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
                    if (direct != IntPtr.Zero) return direct;
                }
                System.Threading.Thread.Sleep(80);
            }
            return IntPtr.Zero;
        }

        // 快收判定桌面双击时同步摘 owner（钩子内、桌面被激活之前）。
        // 只处理置底 + 已挂桌面 owner 的围栏；摘除后窗口仍独立顶层、坐标/分层不变，
        // 只是不再"属于桌面"→ 桌面激活时不会被连带抬起。心跳靠 _favOwnerDetached 跳过重挂。
        private void OnFavoritesOwnerDetach()
        {
            if (_closed || _fence.LayerMode != LayerMode.Bottom || !_reparented || _hwnd == IntPtr.Zero) return;
            try
            {
                NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_HWNDPARENT, IntPtr.Zero);
                bool detached = NativeMethods.GetWindow(_hwnd, NativeMethods.GW_OWNER) == IntPtr.Zero;
                _reparented = false;
                _favOwnerDetached = detached;
                if (detached)
                {
                    _favOwnerFallback.Stop();
                    _favOwnerFallback.Start();
                }
                Log($"快收摘 owner: detached={detached}（桌面激活期间不浮起）");
            }
            catch (Exception ex) { Log($"快收摘 owner 异常: {ex.Message}"); }
        }

        // Win+D 恢复窗口后，系统会把 owner=桌面的置底围栏连带抬到普通窗口之上（浮起）。
        // 根治：在同一个同步调用栈里【先摘 owner、再立刻重挂回桌面】——重挂会重置 owned 窗口
        // 的 z 带到桌面层，且不产生可见中间态（无消息泵介入）。绝不主动 SetWindowPos 压 z 序：
        // 那是"事后沉底"，会闪且牵连同层的快收菜单（已多次验证失败）。
        internal void ReseatOwnerAfterWinD()
        {
            if (_closed || _hwnd == IntPtr.Zero || _fence.LayerMode != LayerMode.Bottom) return;
            // 快收正在摘 owner 期间不要插手，避免和快收的 detach/restore 打架。
            if (_favOwnerDetached) return;
            try
            {
                // 诊断：记录浮起时围栏上方相邻窗口 + topmost 位，确认到底在哪个 z 带。
                // 上一版只重挂 owner（owned=True）却仍浮起，说明根因是 z 序/带，不是 owner。
                IntPtr prev = NativeMethods.GetWindow(_hwnd, NativeMethods.GW_HWNDPREV);
                string prevInfo = prev == IntPtr.Zero ? "顶" : $"{ClassName(prev)}:{WindowTitle(prev)}";
                int exBefore = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWLP_EXSTYLE);
                bool topmost = (exBefore & NativeMethods.WS_EX_TOPMOST) != 0;

                // 1) 保持桌面 owner（Win+D 免疫的前提）——幂等重挂，同栈完成。
                IntPtr def = FindDefView();
                if (def != IntPtr.Zero)
                    NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_HWNDPARENT, def);

                // 2) 真正修浮起：先退出 topmost 带（HWND_BOTTOM 只在当前带内有效，
                //    若围栏被抬进 topmost 带则单纯沉底无效），再沉到普通窗口带最底。
                //    这与启动还原 ApplyLayerMode(Bottom) 用的是同一套已验证动作。
                uint swp = NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE;
                NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0, swp);
                SendToBack();

                IntPtr prevAfter = NativeMethods.GetWindow(_hwnd, NativeMethods.GW_HWNDPREV);
                string prevAfterInfo = prevAfter == IntPtr.Zero ? "顶" : $"{ClassName(prevAfter)}:{WindowTitle(prevAfter)}";
                Log($"[WinD] 沉底 topmost={topmost} 上方[{prevInfo}]→[{prevAfterInfo}] at({_fence.X},{_fence.Y})");
            }
            catch (Exception ex) { Log($"[WinD] 沉底异常: {ex.Message}"); }
        }

        private static string WindowTitle(IntPtr h)
        {
            try
            {
                var sb = new System.Text.StringBuilder(128);
                NativeMethods.GetWindowText(h, sb, sb.Capacity);
                return sb.ToString();
            }
            catch { return ""; }
        }

        // 快收菜单关闭后恢复桌面 owner（重新获得 Win+D 免疫）。置顶/窗口模式或本就没摘的不动。
        private void OnFavoritesOwnerRestore()
        {
            if (!_favOwnerDetached) return;
            RestoreOwnerAfterFavorites();
        }

        private void RestoreOwnerAfterFavorites()
        {
            _favOwnerFallback.Stop();
            if (!_favOwnerDetached) return;
            _favOwnerDetached = false;
            if (_closed || _hwnd == IntPtr.Zero) return;
            try
            {
                // 恢复桌面 owner：若期间模式被切走（置顶/窗口）就不重挂，交给 ApplyLayerMode 管
                if (_fence.LayerMode != LayerMode.Bottom) { Log("快收恢复：模式已非置底，不重挂 owner"); return; }
                ReparentToDesktop();
                Log($"快收恢复 owner: owned={_reparented}");
            }
            catch (Exception ex) { Log($"快收恢复 owner 异常: {ex.Message}"); }
        }

        private void Heartbeat_Tick(object? sender, EventArgs e)
        {
            if (_hwnd == IntPtr.Zero) return;
            try
            {
                // Explorer 重启/桌面刷新后 owner 失效 → 重新设 owner
                bool ownerGone = _reparented && (_desktopHost == IntPtr.Zero ||
                    !NativeMethods.IsWindow(_desktopHost) ||
                    NativeMethods.GetWindow(_hwnd, NativeMethods.GW_OWNER) != _desktopHost);
                if (ownerGone)
                {
                    Log("Heartbeat: 桌面 owner 失效，重新设 owner");
                    _reparented = false;
                    ReparentToDesktop();
                }

                // 编辑态兜底：TextBox 可见但焦点不在它身上（Activate 被拒 / LostFocus 丢失）→
                // 自动收尾，避免围栏永久停在“标题拖不动、点击像没反应”的卡死态。
                if (!_closed && TitleEdit.Visibility == Visibility.Visible && !TitleEdit.IsFocused)
                    CommitRename("心跳无焦点");

                // 壁纸变更轮询：仅自适应开启时，比对壁纸签名（路径|时间戳），变了就重算（兜底第三方换壁纸不触发系统事件）
                if (_fence.Style.UseWallpaperTint)
                {
                    var sig = WallpaperTint.GetWallpaperSignature();
                    if (sig != null && sig != _lastTintSig)
                    {
                        _lastTintSig = sig;
                        ApplyWallpaperTint();
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// 尺寸守护：配置里的 Width/Height 是唯一权威。
        /// 只有用户拖窗口边缘（_userSizing）才允许改变尺寸，并由 WM_EXITSIZEMOVE 写回配置；
        /// Windows 贴靠/最大化/显示器迁移等会绕过 WM_SIZING 直接改窗口矩形——那正是
        /// 「config 尺寸没变、窗口却变大了」的来源（无 CommitSize 日志可查）。
        /// 这里检测到非用户造成的偏离就按配置恢复，并记 SizeDrift 日志便于定位。
        /// </summary>
        private void EnforceConfiguredSize()
        {
            if (!_sizeGuardArmed || _sizeGuardBusy || _userSizing || _fence.Collapsed) return;
            if (ActualWidth <= 0 || ActualHeight <= 0) return;

            double dw = Math.Abs(ActualWidth - _fence.Width);
            double dh = Math.Abs(ActualHeight - _fence.Height);
            if (dw <= 1.5 && dh <= 1.5) return;

            Log($"SizeDrift '{_fence.Title}': 配置 {_fence.Width:F1}x{_fence.Height:F1} -> 实际 {ActualWidth:F1}x{ActualHeight:F1}，按配置恢复");
            _sizeGuardBusy = true;
            Width = _fence.Width;
            Height = _fence.Height;
            // 等布局把恢复后的尺寸落定再解锁，避免同一轮 SizeChanged 反复进入
            // 原用 ApplicationIdle 解锁：显示变更风暴中该优先级可能长时间不到来，守护被 _sizeGuardBusy 卡死。
            // 改为一次性 120ms 定时器，任何情况下都能解锁。
            var unlock = new DispatcherTimer(TimeSpan.FromMilliseconds(120),
                System.Windows.Threading.DispatcherPriority.Background,
                (s, _) => { (s as DispatcherTimer)?.Stop(); _sizeGuardBusy = false; },
                Dispatcher);
            unlock.Start();
        }

        // ---------- WndProc 钩子：原生缩放 / 原生移动 / 双击重命名 ----------
        private IntPtr HwndHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == NativeMethods.WM_DPICHANGED)
            {
                // 围栏尺寸以配置为唯一权威。HDMI 拔插时 WPF 为保持物理像素会把 DIP 尺寸乘 DPI 比，
                // 不采纳 lParam 的建议矩形；等 WPF 处理完本消息后按配置恢复，避免肉眼可见的跳变。
                Log($"WM_DPICHANGED '{_fence.Title}': 配置 {_fence.Width:F1}x{_fence.Height:F1}，忽略系统建议矩形");
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, (Action)(() =>
                {
                    if (_closed || _fence.Collapsed) return;
                    if (Math.Abs(Width - _fence.Width) > 1.5 || Math.Abs(Height - _fence.Height) > 1.5)
                    {
                        Log($"WM_DPICHANGED 恢复 '{_fence.Title}': {Width:F1}x{Height:F1} -> {_fence.Width:F1}x{_fence.Height:F1}");
                        Width = _fence.Width;
                        Height = _fence.Height;
                    }
                }));
                // 不设 handled：让 WPF 照常更新 DPI 相关资源（字体/主题画笔）
            }

            // 用户拖拽【边缘缩放】的生命周期：由 WM_SIZING 标记，退出时落盘一次。
            // 关键：WM_ENTERSIZEMOVE/EXITSIZEMOVE 在【移动】窗口时也发——把围栏拖到副屏时
            // 系统夹取/跨屏重算引起的尺寸变化曾被当成用户设定写回，这正是「副屏围栏自己变大」的根因。
            // 移动不发 WM_SIZING，因此这里只认真实缩放；跨 DPI / 分辨率变更等系统行为也不落盘。
            if (msg == NativeMethods.WM_ENTERSIZEMOVE)
            {
                _userMoving = true;   // 移动也开始：主动换屏判定需要它（缩放判定另用 _userSizing）
            }
            else if (msg == NativeMethods.WM_SIZING)
            {
                _userSizing = true;
                _sizingDpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            }
            else if (msg == NativeMethods.WM_EXITSIZEMOVE)
            {
                // 拖拽途中若跨到了不同缩放的显示器，窗口尺寸会被 DPI 换算改写（物理尺寸守恒、DIP 尺寸变），
                // 那不是用户的设定，不落盘；仅记录位置（位置由 LocationChanged 负责）。
                double dpiNow = VisualTreeHelper.GetDpi(this).DpiScaleX;
                bool sameDpi = Math.Abs(dpiNow - _sizingDpiScale) < 0.001;
                if (_userSizing && sameDpi && !_fence.Collapsed && ActualWidth > 0 && ActualHeight > 0)
                {
                    Log($"CommitSize '{_fence.Title}': {_fence.Width:F1}x{_fence.Height:F1} -> {ActualWidth:F1}x{ActualHeight:F1}");
                    _fence.Width = ActualWidth;
                    _fence.Height = ActualHeight;
                    _normalHeight = Math.Max(ActualHeight, 80);
                    _fence.NormalHeight = _normalHeight;
                    Save();
                }
                _userSizing = false;
                _userMoving = false;
            }

            if (msg == NativeMethods.WM_NCHITTEST)
            {
                int x = (short)(lParam.ToInt32() & 0xFFFF);
                int y = (short)((lParam.ToInt32() >> 16) & 0xFFFF);
                Point p = PointFromScreen(new Point(x, y)); // 窗口逻辑坐标
                double m = 6, w = ActualWidth, h = ActualHeight;

                // 重命名编辑态：标题区交回 WPF（让 TextBox/按钮可点击），仅四边仍可缩放
                bool editing = TitleEdit.Visibility == Visibility.Visible;
                bool left = p.X <= m, right = p.X >= w - m, top = p.Y <= m, bottom = p.Y >= h - m;
                if (top && left) { handled = true; return new IntPtr(NativeMethods.HTTOPLEFT); }
                if (top && right) { handled = true; return new IntPtr(NativeMethods.HTTOPRIGHT); }
                if (bottom && left) { handled = true; return new IntPtr(NativeMethods.HTBOTTOMLEFT); }
                if (bottom && right) { handled = true; return new IntPtr(NativeMethods.HTBOTTOMRIGHT); }
                if (left) { handled = true; return new IntPtr(NativeMethods.HTLEFT); }
                if (right) { handled = true; return new IntPtr(NativeMethods.HTRIGHT); }
                if (top) { handled = true; return new IntPtr(NativeMethods.HTTOP); }
                if (bottom) { handled = true; return new IntPtr(NativeMethods.HTBOTTOM); }

                // 标题栏区域：左键返回 HTCAPTION 由系统原生拖动；
                // 右键被按下则返回 HTCLIENT（否则 HTCAPTION 会让右键被系统吞掉、只弹系统菜单，导致 ContextMenu 只在非 HTCAPTION 区能开）。
                // 编辑态也交回 WPF（避免抢 TextBox/按钮点击）。
                if (!editing && p.Y <= _titleBarHeight)
                {
                    // 右侧按钮条（… 菜单 / ▾ 折叠）区域交回 WPF（可点击）
                    Rect strip = BtnStrip.TransformToVisual(this)
                        .TransformBounds(new Rect(0, 0, BtnStrip.ActualWidth, BtnStrip.ActualHeight));
                    bool rbtn = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_RBUTTON) & 0x8000) != 0;
                    if (!strip.Contains(p) && !rbtn)
                    {
                        handled = true;
                        return new IntPtr(NativeMethods.HTCAPTION);
                    }
                }
                handled = true;
                return new IntPtr(NativeMethods.HTCLIENT);
            }
            if (msg == NativeMethods.WM_SETCURSOR)
            {
                // lParam 低 16 位 = 命中测试结果(HT*)，高 16 位 = 触发的鼠标消息
                int ht = (short)(lParam.ToInt32() & 0xFFFF);
                // 标题栏(HTCAPTION)悬停 → 显示移动光标(四箭头)。系统不自动给，需手动 SetCursor。
                // 缩放边角/按钮(HTCLIENT)则交回默认处理：边角显示缩放光标、按钮走 WPF 自身 Cursor。
                if (ht == NativeMethods.HTCAPTION)
                {
                    NativeMethods.SetCursor(NativeMethods.LoadCursor(IntPtr.Zero, NativeMethods.IDC_SIZEALL));
                    handled = true;
                    return new IntPtr(1);
                }
                return IntPtr.Zero; // 其余交系统/WPF（缩放光标、按钮 Hand、文本 I 型等）
            }
            if (msg == NativeMethods.WM_NCLBUTTONDBLCLK)
            {
                // wParam 为命中测试值；标题栏双击 → 重命名
                int ht = wParam.ToInt32();
                if (ht == NativeMethods.HTCAPTION)
                {
                    StartRename();
                    handled = true;
                    return IntPtr.Zero;
                }
            }
            if (msg == NativeMethods.WM_MOUSEACTIVATE)
            {
                // 重命名编辑态：允许窗口正常激活（焦点已在 TextBox，且样式已临时移除）；
                // 窗口模式：点击正常激活（像普通窗口）；
                // 其余（置底/置顶）：返回 MA_NOACTIVATE，点击不抢前台焦点，围栏保持 Z 序原位、不盖当前窗口。
                if (TitleEdit.Visibility == Visibility.Visible || _fence.LayerMode == LayerMode.Window)
                    return IntPtr.Zero;
                handled = true;
                return new IntPtr(NativeMethods.MA_NOACTIVATE);
            }
            return IntPtr.Zero;
        }

        // ---------- 圆角裁剪：每像素 alpha 下靠 Clip 保证圆角外透明，无需 SetWindowRgn ----------
        private void ApplyClip()
        {
            try
            {
                RootBorder.Clip = new RectangleGeometry(
                    new Rect(0, 0, RootBorder.ActualWidth, RootBorder.ActualHeight), 12, 12);
            }
            catch { }
        }

        // 分层窗下透明度完全由 BgColor 的 #AARRGGBB 经 WPF per-pixel alpha 合成，改色后绑定自动刷新，无需手动重绘
        internal void RefreshBackground() { }

        // ---------- 随桌面自适应（中性半透明玻璃背景） ----------
        // 不把壁纸区域平均色直接填回背景（同色 80% 叠自己≈不透明色板，观感不透），
        // 而是按区域明暗生成中性玻璃(RGB 与壁纸色相无关)+~60% alpha → 桌面透出、透明可辨。
        // 栏底同源略暗；条目/标题字色按明暗切黑/白。见 WallpaperTint.cs 顶部注释。
        private void Style_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(FenceStyle.UseWallpaperTint))
            {
                if (_fence.Style.UseWallpaperTint) ApplyWallpaperTint();
                else RestoreManualBg();
            }
        }

        private void OnUserPrefChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            // 壁纸变更会触发 Desktop 分类的用户偏好变更
            if (e.Category == UserPreferenceCategory.Desktop && _fence.Style.UseWallpaperTint && !_closed)
                Dispatcher.BeginInvoke(() => ApplyWallpaperTint());
        }

        private void ApplyWallpaperTint()
        {
            if (!_fence.Style.UseWallpaperTint) return;
            try
            {
                if (!_tintApplied) // 记住用户手动色（背景 + 栏底 + 条目字 + 标题字）
                {
                    _manualBg = _fence.Style.BgColor;
                    _manualTitleBar = _fence.Style.TitleBarColor;
                    _manualItemColor = _fence.Style.ItemColor;
                    _manualTitleColor = _fence.Style.TitleColor;
                    _tintApplied = true;
                }
                // 围栏屏幕矩形（Left/Top 即屏幕坐标，主屏原点 0,0）。围栏 reparent 到桌面后可能为父相对负坐标，
                // 用当前屏幕位置即可；若在屏外 WallpaperTint.Compute 会自动退回整图平均。
                var rect = new Rect(Left, Top, ActualWidth, ActualHeight);
                // 一次采样算齐背景/栏底/字色：原实现三次调用各自加载整张壁纸（4K 约 33MB×3），
                // 现由缓存位图 + SampleLumaOnce 一次完成，瞬时分配从约 100MB 降到零大数组。
                var luma = WallpaperTint.SampleLumaOnce(rect);
                if (!luma.HasValue) return;
                var bg = WallpaperTint.GlassFromLuma(luma.Value, isBar: false);
                var bar = WallpaperTint.GlassFromLuma(luma.Value, isBar: true);
                var ink = WallpaperTint.InkFromLuma(luma.Value);
                FadeBackground(_bgBinding, RootBorder, BackgroundProperty, bg);
                if (_fence.Style.BgColor != bg) _fence.Style.BgColor = bg; // 触发绑定（淡入结束复原后反映此值）
                FadeBackground(_barBinding, TitleBar, BackgroundProperty, bar);
                if (_fence.Style.TitleBarColor != bar) _fence.Style.TitleBarColor = bar;
                if (_fence.Style.ItemColor != ink.BodyInk) _fence.Style.ItemColor = ink.BodyInk;
                if (_fence.Style.TitleColor != ink.BarInk) _fence.Style.TitleColor = ink.BarInk;
                _lastTintSig = WallpaperTint.GetWallpaperSignature(); // 记录当前壁纸签名，供心跳轮询比对
                Save();
            }
            catch { }
        }

        // 变色淡入：临时解绑目标(dp) 的原绑定、以旧色起手的 SolidColorBrush 做 ~220ms ColorAnimation 到 newHex，
        // 动画结束复原原始绑定（继续跟随 Style.*）。newHex 无效或无可动画笔刷时直接复原绑定。
        private void FadeBackground(Binding? origBinding, DependencyObject target, DependencyProperty dp, string? newHex)
        {
            if (newHex == null || origBinding == null) return;
            Color newColor;
            try { newColor = (Color)ColorConverter.ConvertFromString(newHex); }
            catch { BindingOperations.SetBinding(target, dp, origBinding); return; }
            var oldBrush = target.GetValue(dp) as SolidColorBrush;
            if (oldBrush == null) { BindingOperations.SetBinding(target, dp, origBinding); return; }

            var animBrush = new SolidColorBrush(oldBrush.Color);
            BindingOperations.ClearBinding(target, dp);
            target.SetValue(dp, animBrush);
            var anim = new ColorAnimation(newColor, TimeSpan.FromMilliseconds(220)) { FillBehavior = FillBehavior.Stop };
            anim.Completed += (_, _) => BindingOperations.SetBinding(target, dp, origBinding);
            animBrush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
        }

        private void RestoreManualBg()
        {
            if (_tintApplied)
            {
                _tintApplied = false;
                if (_manualBg != null && _fence.Style.BgColor != _manualBg)
                    _fence.Style.BgColor = _manualBg;
                if (_manualTitleBar != null && _fence.Style.TitleBarColor != _manualTitleBar)
                    _fence.Style.TitleBarColor = _manualTitleBar;
                if (_manualItemColor != null && _fence.Style.ItemColor != _manualItemColor)
                    _fence.Style.ItemColor = _manualItemColor;
                if (_manualTitleColor != null && _fence.Style.TitleColor != _manualTitleColor)
                    _fence.Style.TitleColor = _manualTitleColor;
                Save();
            }
        }

        // ---------- 溢出模式（省略 = 右下角截断计数角标，不塞占位格） ----------
        private void ApplyOverflowMode()
        {
            // 两种模式都直接绑定全部条目；省略模式仅隐藏滚动条，溢出由右下角角标承载（不再插入"还有 N 项"占位格）
            ItemsHost.ItemsSource = _fence.Items;
            Scroller.VerticalScrollBarVisibility = _fence.Overflow == OverflowMode.Ellipsis
                ? ScrollBarVisibility.Hidden
                : ScrollBarVisibility.Auto;
            if (_fence.Overflow != OverflowMode.Ellipsis)
            {
                _expanded = false;
                TruncBadge.Visibility = Visibility.Collapsed;
            }
            ScheduleBadgeUpdate();
        }

        // 布局完成后再测真实可见条目数：枚举条目容器，任一轴越出 Scroller 视口者即被截断。
        // 同时统计向下（底部溢出）与向右（右侧溢出）两种截断，根除去"最右图标凭空消失却不计"的旧不对称。
        // ---------- 抽屉 JumpList 刷新（条目增删 + 条目属性变化，统一走节流） ----------
        private void DrawerItemsOnCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            // 新增条目挂属性订阅、移除条目退订，避免批量变更时重复挂载或泄漏
            if (e.NewItems != null)
                foreach (FenceItem it in e.NewItems) it.PropertyChanged += DrawerItemOnPropertyChanged;
            if (e.OldItems != null)
                foreach (FenceItem it in e.OldItems) it.PropertyChanged -= DrawerItemOnPropertyChanged;
            ScheduleDrawerRefresh();
        }

        private void DrawerItemOnPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            // 只有影响 JumpList 的字段才触发：显示名、路径、真实目标、图标路径/索引
            if (e.PropertyName is nameof(FenceItem.DisplayName) or nameof(FenceItem.Path)
                or nameof(FenceItem.TargetPath) or nameof(FenceItem.IconPath) or nameof(FenceItem.IconIndex))
                ScheduleDrawerRefresh();
        }

        private void ScheduleDrawerRefresh()
        {
            if (!App.IsDrawerFence(_fence) || _closed) return;
            _drawerRefreshDebounce.Stop();
            _drawerRefreshDebounce.Start();
        }

        private void ScheduleBadgeUpdate()
            => Scroller.Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)RefreshBadge);

        private void RefreshBadge()
        {
            if (_fence.Overflow != OverflowMode.Ellipsis) { TruncBadge.Visibility = Visibility.Collapsed; return; }
            int truncated = CountTruncated();
            // 已向下撑大：若用户又把围栏缩到放不下全部，则退回截断态显示角标；否则保持隐藏
            if (_expanded && truncated > 0) _expanded = false;
            if (_expanded) { TruncBadge.Visibility = Visibility.Collapsed; return; }
            if (truncated > 0) { TruncBadgeText.Text = truncated.ToString(); TruncBadge.Visibility = Visibility.Visible; }
            else TruncBadge.Visibility = Visibility.Collapsed;
        }

        private int CountTruncated()
        {
            int n = 0;
            for (int i = 0; i < _fence.Items.Count; i++)
            {
                if (ItemsHost.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement cp || cp.ActualHeight <= 0) continue;
                var pt = cp.TranslatePoint(new Point(0, 0), Scroller);
                bool bottomOut = pt.Y + cp.ActualHeight > Scroller.ViewportHeight + 0.5;
                bool topOut = pt.Y < -0.5;
                bool rightOut = pt.X + cp.ActualWidth > Scroller.ViewportWidth + 0.5;
                bool leftOut = pt.X < -0.5;
                if (bottomOut || topOut || rightOut || leftOut) n++;
            }
            return n;
        }

        // 点击右下角角标：向下撑大显示全部并持久化新高度（不再缩回）；若围栏足够放下则角标自动隐藏，
        // 若受工作区高度限制放不下全部，则保持截断态、角标继续显示剩余数量。
        private void TruncBadge_Click(object sender, MouseButtonEventArgs e)
        {
            if (_fence.Overflow != OverflowMode.Ellipsis || _expanded) return;

            // 高度上限必须按【围栏所在显示器】的工作区算：SystemParameters.WorkArea 是主屏的，
            // 围栏在副屏时会把上限算错（副作用是"撑大后高度莫名其妙不对"）。同时把物理像素换算成 DIP。
            double maxH;
            try
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                var topCenter = PointToScreen(new Point(ActualWidth / 2, 0));
                var scr = System.Windows.Forms.Screen.FromPoint(
                    new System.Drawing.Point((int)topCenter.X, (int)topCenter.Y));
                maxH = scr.WorkingArea.Bottom / dpi.DpiScaleY - Top - 8;
            }
            catch
            {
                maxH = SystemParameters.WorkArea.Bottom - Top;
            }
            if (maxH < 80) maxH = 80;   // 贴着屏幕底边时不至于算出负数

            double needed = 16 + TitleBar.ActualHeight + Scroller.ExtentHeight;
            double h = Math.Min(needed, maxH);
            if (h <= ActualHeight + 0.5) return;   // 受工作区限制已经放不下更多：保持截断态，角标继续显示剩余数量

            Height = h;
            _fence.Height = h;
            // 撑大后的高度就是用户此刻认可的高度：同步到折叠前高度，避免折叠再展开又缩回去
            _normalHeight = h;
            _fence.NormalHeight = h;
            _expanded = true;
            Save();
            RefreshBadge();
            e.Handled = true;
        }

        // ---------- 条目增删/排序 ----------
        // 建立条目：快捷方式解析出真实目标，供图标/定位/兜底打开使用。
        // 路径仍保留 .lnk 本身——直达启动会带上快捷方式的参数与工作目录，带「以管理员身份运行」时也由 Shell 正常弹 UAC。
        private static FenceItem CreateItem(string path)
        {
            var t = Fangcun.Xichuang.ShellOpen.ResolveShortcut(path);
            string name = Path.GetFileName(path) ?? path;
            // 快捷方式显示名去掉 .lnk 后缀（与资源管理器一致）
            if (name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) name = name[..^4];

            return new FenceItem
            {
                Path = path,
                DisplayName = name,
                TargetPath = t?.TargetPath,
                IconPath = t?.IconLocation,
                IconIndex = t?.IconIndex ?? 0
            };
        }

        // 旧配置迁移：补齐快捷方式的目标、自定义图标与显示名（IconPath 只在缺时补，不覆盖新解析值）
        private static void NormalizeItem(FenceItem it)
        {
            var t = Fangcun.Xichuang.ShellOpen.ResolveShortcut(it.Path);
            if (t == null) return;
            if (string.IsNullOrEmpty(it.TargetPath)) it.TargetPath = t.TargetPath;
            if (string.IsNullOrEmpty(it.IconPath) && !string.IsNullOrEmpty(t.IconLocation))
            {
                it.IconPath = t.IconLocation;
                it.IconIndex = t.IconIndex;
            }
            if (!string.IsNullOrEmpty(it.DisplayName)
                && it.DisplayName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                it.DisplayName = it.DisplayName[..^4];
        }

        private void AddPaths(string[] paths)
        {
            foreach (var p in paths)
                _fence.Items.Add(CreateItem(p));
            Reindex();
            Save();
            ScheduleBadgeUpdate();
        }

        private void MoveItem(FenceItem dragged, int insertIndex)
        {
            if (dragged.IsEllipsis) return;
            int oldIndex = _fence.Items.IndexOf(dragged);
            if (oldIndex < 0) return;
            int n = _fence.Items.Count;
            // insertIndex 为 0..n（n = 插到末尾之后）。最终落点 p：
            //   插入点 ≤ 原位置 → p = insertIndex（移除自身不影响其左侧槽位）
            //   插入点 >  原位置 → p = insertIndex - 1（移除自身后右侧槽位左移一位）
            int ins = insertIndex;
            if (ins < 0) ins = 0;
            if (ins > n) ins = n;                       // 允许“插到末尾之后”
            int p = ins <= oldIndex ? ins : ins - 1;
            if (p < 0) p = 0;
            if (p > n - 1) p = n - 1;
            if (p != oldIndex) _fence.Items.Move(oldIndex, p);
            Reindex();
            Save();
            ScheduleBadgeUpdate();
        }

        // 多条整体重排：按光标实时算出的 insertIndex 插入（移除被拖项时同步左移，保证所见即所得）
        private void MoveItems(List<FenceItem> dragged, int insertIndex)
        {
            if (dragged == null || dragged.Count == 0) return;
            int shift = dragged.Count(d => _fence.Items.IndexOf(d) < insertIndex); // 落在插入点之前的被拖项，移除后会使目标左移
            int insertAt = insertIndex - shift;
            if (insertAt < 0) insertAt = 0;
            foreach (var d in dragged) _fence.Items.Remove(d);
            if (insertAt > _fence.Items.Count) insertAt = _fence.Items.Count;
            foreach (var d in dragged) _fence.Items.Insert(insertAt++, d);
            Reindex();
            Save();
            ScheduleBadgeUpdate();
        }

        private void Reindex() => _fence.Items.Select((it, i) => { it.Order = i; return it; }).ToList();

        // ---------- 拖拽 / 多选 ----------
        private void ClearSelection()
        {
            foreach (var it in _fence.Items) it.IsSelected = false;
            _anchorIndex = -1;
        }

        private List<FenceItem> SelectedItems() => _fence.Items.Where(x => x.IsSelected).ToList();

        // 悬停提示只展示完整文件名；拖拽中 / 省略占位格一律不弹，避免提示浮层盖住插入指示线或干扰落点判断。
        // ToolTip 是 WS_EX_NOACTIVATE 的 Popup，靠鼠标事件触发，不要求窗口 Active、也不抢键盘焦点，
        // 与围栏的 WS_EX_NOACTIVATE + MA_NOACTIVATE 设计互不干扰。
        private void Item_ToolTipOpening(object sender, ToolTipEventArgs e)
        {
            if (_dragging) { e.Handled = true; return; }
            if (sender is FrameworkElement fe && fe.DataContext is FenceItem it && it.IsEllipsis)
                e.Handled = true;
        }

        private void Item_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            if (((FrameworkElement)sender).DataContext is not FenceItem item) return;
            _suppressClear = true;   // 点在条目上：不要被 Scroller 的空白点击清空（双击打开也需保留选区）
            if (e.ClickCount == 2) { OpenItem(item); return; }
            _dragItem = item;
            _dragStart = e.GetPosition(this);
            // 注意：用物理按键状态而非 Keyboard.Modifiers —— 后者在 Preview 事件中常返回 None（已知 WPF 坑），
            // 会导致 Ctrl/Shift 判定失效、每次都走单选分支、多选永远不生效。
            bool ctrl = Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl);
            bool shift = Keyboard.IsKeyDown(Key.LeftShift) || Keyboard.IsKeyDown(Key.RightShift);
            int idx = _fence.Items.IndexOf(item);
            if (ctrl)
            {
                // Ctrl+点击：切换该条目选中态
                item.IsSelected = !item.IsSelected;
                if (item.IsSelected) _anchorIndex = idx;
            }
            else if (shift && _anchorIndex >= 0)
            {
                // Shift+点击：从锚点区间全选
                int a = Math.Min(_anchorIndex, idx), b = Math.Max(_anchorIndex, idx);
                for (int i = a; i <= b; i++) _fence.Items[i].IsSelected = true;
            }
            else
            {
                // 普通点击：未选中则单选；已选中(含多选组中)则保留选区以便整体拖拽
                if (!item.IsSelected) { ClearSelection(); item.IsSelected = true; _anchorIndex = idx; }
            }
        }

        private void Item_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (_dragItem == null || e.LeftButton != MouseButtonState.Pressed) return;
            if ((e.GetPosition(this) - _dragStart).Length < 4) return;
            var item = _dragItem;
            _dragItem = null;
            // 拖出集合：多选时拖出全部选中项，否则仅当前项
            var sel = SelectedItems();
            var set = (sel.Count > 1 && sel.Contains(item)) ? sel : new List<FenceItem> { item };
            // 同时携带真实文件路径(FileDrop)与内部重排格式；仅允许 Copy：拖出只生成副本，绝不移动原文件。
            var data = new DataObject();
            if (set.Count == 1) data.SetData("fenceItem", set[0]);          // 单条：内部重排
            else data.SetData("fenceItems", set);                           // 多条：内部整体重排
            data.SetData(DataFormats.FileDrop, set.Select(x => x.Path).ToArray());
            // 拖拽期间关掉本条目的悬停提示：否则提示浮层会一直挂在光标旁，盖住插入指示线与落点。
            _dragging = true;
            var fe = sender as FrameworkElement;
            if (fe != null) ToolTipService.SetIsEnabled(fe, false);
            try { DragDrop.DoDragDrop(this, data, DragDropEffects.Copy); }
            finally
            {
                _dragging = false;
                if (fe != null) ToolTipService.SetIsEnabled(fe, true);
                // 拖拽结束（落定或被 Esc 取消）后兜底清除指示线；Drop 里也会清，这里覆盖取消场景
                HideInsertionLine();
                _insertIndex = -1;
            }
        }

        private void Item_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_dragItem != null)
            {
                _dragItem = null;
                ((FrameworkElement)sender).ReleaseMouseCapture();
            }
        }

        private void Item_Drop(object sender, DragEventArgs e) => HandleDrop(sender, e);
        private void ItemsHost_Drop(object sender, DragEventArgs e) => HandleDrop(sender, e);

        private void Item_DragEnter(object sender, DragEventArgs e) => SetDropEffect(e);
        private void Item_DragOver(object sender, DragEventArgs e)
        {
            SetDropEffect(e);
            UpdateInsertion(e);
        }
        private void Item_DragLeave(object sender, DragEventArgs e) => HideInsertionLine();
        private void ItemsHost_DragEnter(object sender, DragEventArgs e) => SetDropEffect(e);
        private void ItemsHost_DragOver(object sender, DragEventArgs e)
        {
            SetDropEffect(e);
            UpdateInsertion(e);
        }
        private void ItemsHost_DragLeave(object sender, DragEventArgs e) => HideInsertionLine();

        private void SetDropEffect(DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
                e.Effects = DragDropEffects.Copy;
            else if (e.Data.GetDataPresent("fenceItem"))
                e.Effects = DragDropEffects.Move;
            else
                e.Effects = DragDropEffects.None;
            e.Handled = true;
        }

        // 拖拽悬停时：按光标位置实时算出插入索引并画出指示线；松手时 HandleDrop 复用该索引
        private void UpdateInsertion(DragEventArgs e)
        {
            if (!e.Data.GetDataPresent("fenceItem") && !e.Data.GetDataPresent("fenceItems")) return;
            var dragged = GetDraggedSet(e);
            Point cursor = e.GetPosition(ItemsHost);
            _insertIndex = ComputeInsertionIndex(cursor, dragged);
            ShowInsertionLine(_insertIndex);
            e.Handled = true;
        }

        private void HandleDrop(object sender, DragEventArgs e)
        {
            // 判定顺序：多条重排(fenceItems) > 单条重排(fenceItem) > 外部新增(FileDrop)。
            // 内部拖拽同时携带重排格式与 FileDrop：必须优先按重排处理，否则误判为新增而重复。
            if (e.Data.GetDataPresent("fenceItems"))
            {
                MoveItems((List<FenceItem>)e.Data.GetData("fenceItems")!, _insertIndex);
                e.Handled = true;
            }
            else if (e.Data.GetDataPresent("fenceItem"))
            {
                MoveItem((FenceItem)e.Data.GetData("fenceItem")!, _insertIndex);
                e.Handled = true;
            }
            else if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                AddPaths((string[])e.Data.GetData(DataFormats.FileDrop)!);
                e.Handled = true;
            }
            HideInsertionLine();
            _insertIndex = -1;
        }

        // 取本次拖拽涉及的全部被拖条目（用于插入计算时跳过它们自身）
        private HashSet<FenceItem>? GetDraggedSet(DragEventArgs e)
        {
            try
            {
                if (e.Data.GetDataPresent("fenceItems"))
                    return new HashSet<FenceItem>((List<FenceItem>)e.Data.GetData("fenceItems")!);
                if (e.Data.GetDataPresent("fenceItem"))
                    return new HashSet<FenceItem> { (FenceItem)e.Data.GetData("fenceItem")! };
            }
            catch { }
            return null;
        }

        // 按光标在条目区内的位置计算插入索引：图标模式看 X 半区(换行网格按阅读序)，列表模式看 Y 半区。
        // 跳过被拖条目自身，避免"落回自己原位"干扰；落空白处时取最近条目判定前/后。
        private int ComputeInsertionIndex(Point cursor, HashSet<FenceItem>? dragged)
        {
            var items = _fence.Items;
            bool list = _fence.Style.ItemLayout == "List";
            var rects = new List<(FenceItem it, Rect r)>();
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                if (dragged != null && dragged.Contains(it)) continue;
                if (ItemsHost.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement cp) continue;
                var topLeft = cp.TransformToAncestor(ItemsHost).Transform(new Point(0, 0));
                rects.Add((it, new Rect(topLeft, new Size(cp.ActualWidth, cp.ActualHeight))));
            }
            if (rects.Count == 0) return Math.Max(0, items.Count - (dragged?.Count ?? 0));

            // 1) 光标落在某条目矩形内 → 按半区判定插其前/后
            foreach (var (it, r) in rects)
            {
                if (r.Contains(cursor))
                {
                    bool before = list ? cursor.Y < r.Top + r.Height / 2 : cursor.X < r.Left + r.Width / 2;
                    int idx = items.IndexOf(it);
                    return before ? idx : idx + 1;
                }
            }
            // 2) 空隙处：先判“整体末尾之后”的拖放区域（图标模式最后一行下方空白、列表模式最后一条下方空白）
            //    → 直接追加到末尾（拖到末尾/最后一行时指示线与落点一致，不再被近端条目的半区误判成中间插入）。
            double maxBottom = rects.Max(t => t.r.Bottom);
            if (cursor.Y >= maxBottom) return items.Count;
            // 3) 其余空隙：取中心最近条目，按半区判定前/后
            var nearest = rects.OrderBy(t => (t.r.X + t.r.Width / 2 - cursor.X) * (t.r.X + t.r.Width / 2 - cursor.X)
                                            + (t.r.Y + t.r.Height / 2 - cursor.Y) * (t.r.Y + t.r.Height / 2 - cursor.Y)).First();
            bool beforeN = list ? cursor.Y < nearest.r.Top + nearest.r.Height / 2 : cursor.X < nearest.r.Left + nearest.r.Width / 2;
            int nIdx = items.IndexOf(nearest.it);
            return beforeN ? nIdx : nIdx + 1;
        }

        private Rect? GetItemRect(int index)
        {
            if (index < 0 || index >= _fence.Items.Count) return null;
            if (ItemsHost.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement cp) return null;
            var topLeft = cp.TransformToAncestor(ItemsHost).Transform(new Point(0, 0));
            return new Rect(topLeft, new Size(cp.ActualWidth, cp.ActualHeight));
        }

        // 在插入边界画一条高亮线：列表模式=水平线(跨条目宽度)，图标模式=竖直线(贴目标格左/右)
        private void ShowInsertionLine(int index)
        {
            bool list = _fence.Style.ItemLayout == "List";
            Rect? before = GetItemRect(index - 1);   // 插入点之前的条目
            Rect? at = GetItemRect(index);           // 插入点之后的条目
            double x, y, w, h;
            if (list)
            {
                var r = before ?? at;
                if (r == null) { HideInsertionLine(); return; }
                x = 2; y = (before != null ? r.Value.Bottom : r.Value.Top) - 1;
                w = Math.Max(ItemsHost.ActualWidth - 4, 40); h = 3;
            }
            else
            {
                var r = before ?? at;
                if (r == null) { HideInsertionLine(); return; }
                x = (before != null ? r.Value.Right : r.Value.Left) - 1; y = r.Value.Top;
                w = 3; h = r.Value.Height;
            }
            InsertionLine.Width = w;
            InsertionLine.Height = h;
            Canvas.SetLeft(InsertionLine, x);
            Canvas.SetTop(InsertionLine, y);
            InsertionLine.Visibility = Visibility.Visible;
        }

        private void HideInsertionLine() => InsertionLine.Visibility = Visibility.Collapsed;

        private void ItemsHost_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
            => _suppressClear = false;   // 隧道先复位；若点击落在条目上，条目 handler 会置 true

        // 空白处（Scroller 任意非条目区域）点击：清空选区
        private void Scroller_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!_suppressClear) ClearSelection();
        }

        private void OpenItem(FenceItem item)
        {
            try
            {
                // 快捷方式本身被删/改名，但真实目标还在 → 直接打开目标，不让条目变成死链接
                string path = item.Path;
                if ((string.IsNullOrEmpty(path) || (!File.Exists(path) && !Directory.Exists(path)))
                    && !string.IsNullOrEmpty(item.TargetPath)
                    && (File.Exists(item.TargetPath) || Directory.Exists(item.TargetPath)))
                    path = item.TargetPath!;

                if (string.IsNullOrEmpty(path) || (!File.Exists(path) && !Directory.Exists(path)))
                {
                    System.Windows.MessageBox.Show("找不到文件，原文件可能已被移动或重命名。",
                        "方寸", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                // 快捷方式（.lnk）解析出真实目标直达启动；解析不出/带管理员标志时自动回退为原 .lnk
                Fangcun.Xichuang.ShellOpen.Open(path);
            }
            catch (Exception)
            {
                System.Windows.MessageBox.Show("无法打开该文件。",
                    "方寸", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // ---------- 条目右键菜单 ----------
        private FenceItem? MenuFenceItem(object sender)
            => ((FrameworkElement)sender).DataContext as FenceItem;

        private void ItemOpen_Click(object sender, RoutedEventArgs e)
        {
            var it = MenuFenceItem(sender);
            if (it == null) return;
            OpenItem(it);
        }

        private void ItemOpenLocation_Click(object sender, RoutedEventArgs e)
        {
            var it = MenuFenceItem(sender);
            if (it == null || string.IsNullOrEmpty(it.Path)) return;
            try
            {
                // 快捷方式定位到真实目标更符合直觉；目标不在时回落到 .lnk 自身
                string p = !string.IsNullOrEmpty(it.TargetPath)
                           && (File.Exists(it.TargetPath) || Directory.Exists(it.TargetPath))
                    ? it.TargetPath!
                    : it.Path;
                if (Directory.Exists(p))
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{p}\"") { UseShellExecute = true });
                else if (File.Exists(p))
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{p}\"") { UseShellExecute = true });
                else
                {
                    var dir = Path.GetDirectoryName(p);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
                    else
                        System.Windows.MessageBox.Show("找不到该文件的位置，原文件可能已被移动或重命名。",
                            "方寸", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch { }
        }

        private void ItemRemove_Click(object sender, RoutedEventArgs e)
        {
            var it = MenuFenceItem(sender);
            if (it == null) return;
            _fence.Items.Remove(it);
            Reindex();
            Save();
            ScheduleBadgeUpdate();
        }

        // ---------- 折叠 ----------
        private void BtnCollapse_Click(object sender, RoutedEventArgs e)
        {
            if (!_fence.Collapsed)
            {
                // 记下折叠前的真实高度（单独字段持久化），折叠本身绝不改动用户的尺寸设定
                _normalHeight = ActualHeight > 80 ? ActualHeight : (_fence.NormalHeight > 80 ? _fence.NormalHeight : 320);
                _fence.NormalHeight = _normalHeight;
                _fence.Collapsed = true;
                Height = 40;
            }
            else
            {
                _fence.Collapsed = false;
                double h = _normalHeight > 80 ? _normalHeight : 320;
                _fence.Height = h;   // 展开即恢复原高度，并确保落盘的是完整高度而不是 40
                Height = h;
            }
            Save();
        }

        // ---------- “…” 菜单按钮：左键打开围栏菜单 ----------
        private void BtnMenu_Click(object sender, RoutedEventArgs e)
        {
            var cm = TitleBar.ContextMenu;
            if (cm == null) return;
            cm.PlacementTarget = BtnMenu;
            cm.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            cm.IsOpen = true;
        }

        // 3b：以围栏名为栖窗归集——打开围栏内文件/文件夹（默认应用），把产生的窗口拢进对应栖窗，不越界到其他窗口
        private void MenuXichuangGather_Click(object sender, RoutedEventArgs e)
        {
            var paths = _fence.Items
                .Where(it => !it.IsEllipsis && !string.IsNullOrWhiteSpace(it.Path))
                .Select(it => it.Path)
                .ToList();
            Fangcun.Xichuang.Launcher.ActivateWorkspace(_fence.Title, paths);
        }

        // ---------- 重命名（标题） ----------
        private void StartRename()
        {
            SetNoActivate(false);   // 临时允许激活，使 TextBox 可获取键盘焦点
            this.Activate();
            TitleEdit.Text = _fence.Title;
            TitleText.Visibility = Visibility.Collapsed;
            TitleEdit.Visibility = Visibility.Visible;
            TitleEdit.Focus();
            Keyboard.Focus(TitleEdit);   // WPF 焦点与 Win32 激活是两套，两个都要设
            TitleEdit.SelectAll();

            // 坑：后台进程调 Activate() 可能被 Windows 前台锁拒绝，此时 Focus() 静默失败，
            // TextBox 可见却没有任何焦点 → LostFocus 永不触发 → 编辑态卡死：
            // 标题区 WM_NCHITTEST 被判 HTCLIENT（拖不动）、NOACTIVATE 样式回不来（点击行为异常），
            // 用户要再点一下/挪一下才恢复。500ms 后确认焦点，拿不到就自动退出编辑态。
            var focusCheck = new DispatcherTimer(TimeSpan.FromMilliseconds(500),
                DispatcherPriority.Background,
                (s, _) =>
                {
                    (s as DispatcherTimer)?.Stop();
                    if (!_closed && TitleEdit.Visibility == Visibility.Visible && !TitleEdit.IsFocused)
                        CommitRename("激活失败");
                }, Dispatcher);
            focusCheck.Start();
        }
        private void MenuRename_Click(object sender, RoutedEventArgs e) => StartRename();
        private void TitleEdit_LostFocus(object sender, RoutedEventArgs e) => CommitRename();
        private void TitleEdit_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) CommitRename();
            else if (e.Key == Key.Escape) CancelRename();
        }

        // 退出编辑态：幂等。统一在这里按当前层叠模式恢复 NOACTIVATE——
        // 原来写死 SetNoActivate(true)，窗口模式下重命名一次后会被错误地变成“不激活”。
        private void CommitRename(string? reason = null)
        {
            if (TitleEdit.Visibility != Visibility.Visible) return;
            if (!string.IsNullOrWhiteSpace(TitleEdit.Text)) _fence.Title = TitleEdit.Text;
            TitleEdit.Visibility = Visibility.Collapsed;
            TitleText.Visibility = Visibility.Visible;
            SetNoActivate(_fence.LayerMode != LayerMode.Window);
            if (!string.IsNullOrEmpty(reason)) Log($"CommitRename({reason}): '{_fence.Title}'");
            Save();
        }

        private void CancelRename()
        {
            if (TitleEdit.Visibility != Visibility.Visible) return;
            TitleEdit.Visibility = Visibility.Collapsed;
            TitleText.Visibility = Visibility.Visible;
            SetNoActivate(_fence.LayerMode != LayerMode.Window);
        }

        // ---------- 右键菜单（围栏） ----------
        // 「预设主题」子菜单：自适应/浅色/深色 立即应用；自定义→进入配置窗手动调色。
        // 配置窗里的预设选择会回调本类的 ApplyPresetTheme；手动改色会回调 ExitAdaptive（让自定义粘住）。
        private void MenuPreset_Click(object sender, RoutedEventArgs e)
        {
            if (((MenuItem)sender).Tag is string tag)
                ApplyPresetTheme(tag);
            UpdatePresetChecks();
        }
        private void MenuConfig_Click(object sender, RoutedEventArgs e)
        {
            ExitAdaptive();   // 选「自定义」即退出自适应，确保主题不再跟随壁纸、菜单正确显示「自定义」
            new FenceSettingsWindow(_fence, this, "custom").ShowDialog();
            UpdatePresetChecks();
            Save();
        }

        // 按当前主题给「预设主题」子菜单四项打勾（自适应/浅色/深色/自定义，互斥）。
        private void UpdatePresetChecks()
        {
            string th = ResolveTheme(_fence.Style);
            PresetAdaptive.IsChecked = th == "Adaptive";
            PresetLight.IsChecked = th == "Light";
            PresetDark.IsChecked = th == "Dark";
            PresetCustom.IsChecked = th == "Custom";
        }

        // 预设主题：浅色/深色=固定预设；自适应=跟随桌面壁纸明暗(UseWallpaperTint)；自定义=把当前样式固定下来、退出自适应。
        // 关键顺序：先清 _tintApplied/_manual*(使关自适应时 RestoreManualBg 直接 return、不还原旧色)，
        // 再关 UseWallpaperTint(触发 Style_PropertyChanged→RestoreManualBg，此时已 no-op)，最后按选择处理：
        //   Adaptive → 重新置 true 触发 Style_PropertyChanged→ApplyWallpaperTint 立刻套用；
        //   Light/Dark → 覆盖预设色（带淡入）；Custom → 不动颜色(保留用户当前样式)。
        // 同时供配置窗预设区回调使用。
        internal void ApplyPresetTheme(string tag)
        {
            _tintApplied = false;
            _manualBg = _manualTitleBar = _manualItemColor = _manualTitleColor = null;
            if (tag == "Adaptive") { _fence.Style.UseWallpaperTint = true; ApplyWallpaperTint(); } // 显式重算：即便已为 true（值不变不触发 PropertyChanged）也按当前壁纸/位置刷新
            else if (tag == "Light") { _fence.Style.UseWallpaperTint = false; ApplyThemeColors(LightPreset); }
            else if (tag == "Dark") { _fence.Style.UseWallpaperTint = false; ApplyThemeColors(DarkPreset); }
            // "Custom"：保持现状（自适应已关、颜色未动）
            Save();
        }

        // 手动改自定义配色时调用：退出自适应，使手填色不被后续壁纸重算覆盖（自定义=手动样式）。
        internal void ExitAdaptive()
        {
            if (!_fence.Style.UseWallpaperTint) return;
            _tintApplied = false;
            _manualBg = _manualTitleBar = _manualItemColor = _manualTitleColor = null;
            _fence.Style.UseWallpaperTint = false; // 触发 Style_PropertyChanged→RestoreManualBg(no-op，快照已清)
        }

        private void ApplyThemeColors((string Bg, string Bar, string Ink) p)
        {
            var s = _fence.Style;
            s.ItemColor = p.Ink;
            s.TitleColor = p.Ink;
            FadeBackground(_bgBinding, RootBorder, BackgroundProperty, p.Bg);
            FadeBackground(_barBinding, TitleBar, BackgroundProperty, p.Bar);
            if (s.BgColor != p.Bg) s.BgColor = p.Bg;
            if (s.TitleBarColor != p.Bar) s.TitleBarColor = p.Bar;
        }

        // 推导主题（静态版，供配置窗预设区初值）：UseWallpaperTint 开着→Adaptive；否则颜色==某套预设→Light/Dark；都不等→Custom。
        internal static string ResolveTheme(FenceStyle s)
        {
            if (s.UseWallpaperTint) return "Adaptive";
            bool eq(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            if (eq(s.BgColor, DarkPreset.Bg) && eq(s.TitleBarColor, DarkPreset.Bar)) return "Dark";
            if (eq(s.BgColor, LightPreset.Bg) && eq(s.TitleBarColor, LightPreset.Bar)) return "Light";
            return "Custom";
        }


        private void MenuOverflow_Click(object sender, RoutedEventArgs e)
        {
            if (((MenuItem)sender).Tag is string tag && Enum.TryParse<OverflowMode>(tag, out var m))
            { _fence.Overflow = m; Save(); }
        }
        private void MenuLayer_Click(object sender, RoutedEventArgs e)
        {
            if (((MenuItem)sender).Tag is string tag && Enum.TryParse<LayerMode>(tag, out var m))
            { _fence.LayerMode = m; ApplyLayerMode(); Save(); }
        }
        private void MenuDelete_Click(object sender, RoutedEventArgs e)
        {
            App.Config.Fences.Remove(_fence);
            App.OnFenceDeleted(_fence.Id);   // 若它在抽屉里：移除 id + 刷新 JumpList + 必要时收起任务栏图标
            App.Save();
            Close();
        }
        private void MenuNewFence_Click(object sender, RoutedEventArgs e) => App.NewFence();

        // ---------- 同步模式（手动 / 监视）----------
        private void MenuSync_Click(object sender, RoutedEventArgs e)
        {
            if (((MenuItem)sender).Tag is not string tag || !Enum.TryParse<SyncMode>(tag, out var m))
            { SyncSyncChecks(); return; }
            if (m == SyncMode.Manual)
            {
                _fence.SyncMode = SyncMode.Manual;
                ApplySyncMode();   // 关闭监视，保留现有条目转为手动管理
                Save();
            }
            else
            {
                // 打开配置窗输入地址+后缀；确认后由窗体回写并启动监视。取消则保持原模式不变。
                var dlg = new MonitorConfigWindow(_fence) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    _fence.SyncMode = SyncMode.Watch;
                    ApplySyncMode();
                    Save();
                }
            }
            SyncSyncChecks();
        }

        private void SyncSyncChecks()
        {
            SyncManual.IsChecked = _fence.SyncMode == SyncMode.Manual;
            SyncWatch.IsChecked = _fence.SyncMode == SyncMode.Watch;
        }

        // ---------- 重命名退出编辑模式：点击围栏内非编辑控件即提交 ----------
        private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (TitleEdit.Visibility == Visibility.Visible &&
                !(e.OriginalSource is TextBox tb && tb == TitleEdit))
                CommitRename();
        }

        // 围栏菜单打开时：提交未完成的重命名，并按当前设置给"显示模式/溢出模式"打勾。
        // 注意必须用 ContextMenu 的 Opened 事件（不是 ContextMenuOpening——后者只在该元素作为宿主时触发，
        // 挂在 ContextMenu 自身元素上从不触发，导致勾选不更新/永不勾选）。
        private void TitleCtx_Opened(object? sender, RoutedEventArgs e)
        {
            if (TitleEdit.Visibility == Visibility.Visible) CommitRename();
            LayoutIcon.IsChecked = _fence.Style.ItemLayout == "Icon";
            LayoutList.IsChecked = _fence.Style.ItemLayout == "List";
            OverflowScroll.IsChecked = _fence.Overflow == OverflowMode.Scroll;
            OverflowEllipsis.IsChecked = _fence.Overflow == OverflowMode.Ellipsis;
            LayerBottom.IsChecked = _fence.LayerMode == LayerMode.Bottom;
            LayerTop.IsChecked = _fence.LayerMode == LayerMode.Top;
            LayerWindow.IsChecked = _fence.LayerMode == LayerMode.Window;
            SyncManual.IsChecked = _fence.SyncMode == SyncMode.Manual;
            SyncWatch.IsChecked = _fence.SyncMode == SyncMode.Watch;
            MenuTaskbarDrawer.IsChecked = App.IsDrawerFence(_fence);
            UpdatePresetChecks();
        }

        // 围栏「…」菜单的「加入抽屉」：勾上=加入任务栏右键抽屉，取消=移出。
        // 可同时加入多个围栏（抽屉里按加入顺序排列，围栏之间自动加分隔线）；
        // 全部移出后抽屉为空，任务栏图标也随之隐藏。
        private void MenuTaskbarDrawer_Click(object sender, RoutedEventArgs e)
        {
            App.ToggleDrawerFence(_fence.Id);
            MenuTaskbarDrawer.IsChecked = App.IsDrawerFence(_fence);
        }

        // ---------- 显示模式（图标/列表） ----------
        private void MenuLayout_Click(object sender, RoutedEventArgs e)
        {
            if (((MenuItem)sender).Tag is string tag)
            { _fence.Style.ItemLayout = tag; Save(); }
        }

        private double _titleBarHeight = 26;

        public Fence Fence => _fence;

        // 供 App 判断鼠标是否落在围栏上（收藏夹双击钩子排除围栏区域）
        internal IntPtr Hwnd => _hwnd;

        // 真实可见性（Win32），供任务栏左键切换抽屉围栏显隐使用
        public bool IsDesktopVisible => _hwnd != IntPtr.Zero ? NativeMethods.IsWindowVisible(_hwnd) : IsVisible;

        // 托盘"隐藏/显示所有围栏"：用 Win32 ShowWindow 直接显隐，避免 WPF Hide/Show 的副作用。
        // owner 模式下窗口仍是顶层、坐标系统不变，恢复显示无需重新定位（无需 SetWindowPos）。
        public void SetDesktopVisible(bool visible)
        {
            if (_hwnd == IntPtr.Zero)
            {
                if (visible) Show();
                return;
            }
            NativeMethods.ShowWindow(_hwnd, visible ? NativeMethods.SW_SHOW : NativeMethods.SW_HIDE);
        }

        // 把窗口沉到 Z 序最底（HWND_BOTTOM）。围栏 owner=桌面 SHELLDLL_DefView，
        // 沉底后仍保持在桌面之上、普通应用窗口之下（标准桌面 widget 层级），
        // 启动还原时调用可避免刚启动就浮在用户应用窗口之上。
        public void SendToBack()
        {
            if (_hwnd == IntPtr.Zero) return;
            try
            {
                NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_BOTTOM, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }
            catch { }
        }

        public new void Close()
        {
            _heartbeat.Stop();
            _favOwnerFallback.Stop();
            App.FavoritesOwnerDetach -= OnFavoritesOwnerDetach;
            App.FavoritesOwnerRestore -= OnFavoritesOwnerRestore;
            _closed = true;
            _fence.Style.PropertyChanged -= Style_PropertyChanged;
            SystemEvents.UserPreferenceChanged -= OnUserPrefChanged;
            App.UnregisterWindow(this);
            base.Close();
        }

        private void Save() => App.Save();
    }
}
