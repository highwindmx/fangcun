using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;

namespace Fangcun
{
    /// <summary>
    /// 任务栏图标宿主（不可见）：只为让方寸在任务栏有一个图标，右键可显示系统 JumpList 抽屉。
    /// 左键点任务栏图标原本会恢复本窗口，这里拦截 SC_RESTORE 改为切换抽屉围栏显隐；
    /// 窗口本体 1x1 且置于屏幕外，永远不会弹出来。
    /// 托盘「显示/隐藏任务栏抽屉」通过 Show/Hide 控制任务栏按钮是否存在。
    /// </summary>
    public partial class TaskbarDrawerWindow : Window
    {
        private readonly List<Fence> _fences = new();
        private bool _hookReady;
        private bool _busy;

        public TaskbarDrawerWindow()
        {
            InitializeComponent();
            Title = "方寸";

            // 屏外 1x1：即使个别 Windows 版本绕过 SC_RESTORE 直接恢复窗口，用户也看不到它
            Left = -32000;
            Top = -32000;
            WindowState = WindowState.Minimized;   // 最小化仍有任务栏按钮；Hide 则没有

            Loaded += (_, _) =>
            {
                Left = -32000;
                Top = -32000;
                _hookReady = true;
            };
        }

        /// <summary>同步抽屉里的围栏（标题按数量变化），左键切换显隐时以这里为准。</summary>
        public void ApplyFences(IReadOnlyList<Fence> fences)
        {
            _fences.Clear();
            _fences.AddRange(fences);
            Title = _fences.Count switch
            {
                0 => "方寸",
                1 => $"方寸 - {_fences[0].Title}",
                _ => $"方寸 - {_fences[0].Title} 等 {_fences.Count} 个围栏"
            };
        }

        public IReadOnlyList<Fence> Fences => _fences;

        /// <summary>程序自身显隐（托盘开关）时置位：Show() 也会把窗口恢复成 Normal，
        /// 不能把这次状态变化误当成"用户点了任务栏图标"去切换围栏显隐。</summary>
        public bool SuppressToggle { get; set; }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            try
            {
                var src = (HwndSource)PresentationSource.FromVisual(this)!;
                src.AddHook(WndProc);
            }
            catch { }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_SYSCOMMAND = 0x0112;
            const int SC_RESTORE = 0xF120;
            if (msg == WM_SYSCOMMAND && (wParam.ToInt64() & 0xFFF0) == SC_RESTORE)
            {
                // 吞掉系统的"恢复窗口"默认动作，换成切换抽屉围栏显隐
                handled = true;
                if (_hookReady && !SuppressToggle) App.ToggleDrawerFencesVisibility();
                return IntPtr.Zero;
            }
            return IntPtr.Zero;
        }

        protected override void OnStateChanged(EventArgs e)
        {
            base.OnStateChanged(e);
            // 兜底：某些交互路径直接 ShowWindow(SW_RESTORE) 而不发 SC_RESTORE，
            // 一旦被恢复成 Normal 就立刻切回最小化，绝不让它出现在屏幕外/任务栏预览里。
            if (_hookReady && !_busy && !SuppressToggle && WindowState == WindowState.Normal)
            {
                _busy = true;
                try
                {
                    App.ToggleDrawerFencesVisibility();
                    WindowState = WindowState.Minimized;
                }
                finally { _busy = false; }
            }
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (!App.IsShuttingDown)
            {
                e.Cancel = true;
                WindowState = WindowState.Minimized;
                return;
            }
            base.OnClosing(e);
        }
    }
}
