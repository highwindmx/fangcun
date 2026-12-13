// 单行文本输入窗（纯 WPF 构建）。
//
// 为什么不再用 WinForms Form.ShowDialog()：本机实测那次重命名弹窗把桌面 Progman 窗口
// 置成了 WS_DISABLED（未指定 owner 时 WinForms 会拿当前激活/前台窗口当 owner 去 EnableWindow(FALSE)），
// 结果是整个桌面停止接受鼠标输入、每次点击只响提示音，且进程退出后仍不恢复。
// WPF 窗口的逐屏 DPI、字体度量都由 WPF 自己处理，也顺带解决"弹窗内容被截断"。
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Fangcun
{
    internal sealed class TextPromptWindow : Window
    {
        private readonly TextBox _box;

        public string Value => _box.Text.Trim();

        private TextPromptWindow(string title, string label, string initial)
        {
            Title = title;
            Width = 360;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStyle = WindowStyle.ToolWindow;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = false;
            FontFamily = new FontFamily("Microsoft YaHei");
            FontSize = 13;
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F7F7F9"));

            var root = new Grid { Margin = new Thickness(16, 14, 16, 14) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var caption = new TextBlock
            {
                Text = label,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#555555")),
            };
            Grid.SetRow(caption, 0);
            root.Children.Add(caption);

            _box = new TextBox
            {
                Text = initial,
                Margin = new Thickness(0, 6, 0, 0),
                Height = 28,
                Padding = new Thickness(6, 0, 6, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            _box.KeyDown += (_, e) => { if (e.Key == Key.Escape) { DialogResult = false; } };
            Grid.SetRow(_box, 1);
            root.Children.Add(_box);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 14, 0, 0),
            };
            var cancel = new Button { Content = "取消", Width = 76, Height = 26, IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
            var ok = new Button { Content = "确定", Width = 76, Height = 26, IsDefault = true };
            cancel.Click += (_, _) => DialogResult = false;
            ok.Click += (_, _) => { if (Value.Length > 0) DialogResult = true; };
            buttons.Children.Add(cancel);
            buttons.Children.Add(ok);
            Grid.SetRow(buttons, 2);
            root.Children.Add(buttons);

            Content = root;

            Loaded += (_, _) =>
            {
                _box.Focus();
                _box.SelectAll();
            };
        }

        /// <summary>弹出输入框；确定返回去空白后的文本，取消返回 null。</summary>
        public static string? Ask(string title, string label, string initial)
        {
            var w = new TextPromptWindow(title, label, initial);
            DesktopGuard.EnsureEnabled();             // 弹窗前兜底：桌面必须保持可交互
            bool? ok = w.ShowDialog();
            DesktopGuard.EnsureEnabled();             // 弹窗后兜底（历史事故点）
            return ok == true ? w.Value : null;
        }
    }
}
