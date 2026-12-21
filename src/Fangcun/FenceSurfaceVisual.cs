// 迁移版围栏的离屏视觉树：代码构建（显式赋值，不用 Binding —— 探针证明 Binding 在游离树不生效）。
// 这棵树不 Show、只 Measure/Arrange/UpdateLayout，由 FenceSurface 用 RenderTargetBitmap 渲染成
// 每像素 alpha 位图推到自绘分层桌面子窗。每个可交互元素打 Tag，命中后据此分派交互。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using C = System.Windows.Controls;
using M = System.Windows.Media;

namespace Fangcun
{
    // 一次渲染要带上的交互状态。
    // 【必须建树前就位】早期版本用对象初始化器在构造后赋值 → Build() 早已按默认值建完，
    // 结果拖入高亮 / 内部重排插入线 / 悬停高亮 / 滚动偏移统统不生效。
    internal readonly record struct SurfaceState(
        bool DragOver, int InsertIndex, bool InsertInList, int Truncated, int? HoverIndex, double ScrollY)
    {
        public static readonly SurfaceState Empty = new(false, -1, false, 0, null, 0);
    }

    // 度量唯一来源：视觉树布局与 FenceSurface 的命中/容量/截断计算共用，
    // 避免两边各写一套常量后逐渐漂移（曾出现加间距后命中错位）。
    internal static class SurfaceMetrics
    {
        public const double BodyPad = 6;          // 玻璃内边距（body.Padding）
        public const double ItemGapX = 4;         // 条目在 canvas 内的左边距
        public const double ItemTopPad = 8;       // 条目区与标题栏之间的呼吸间距
        public const double IconCellW = 76;
        public const double BadgeSize = 26;       // 右下角截断计数角标
        public const double BadgeMargin = 3;

        public static bool IsList(FenceStyle s) => s.ItemLayout == "List";
        public static double BarH(FenceStyle s) => Math.Max(26, s.TitleFontSize + 12);
        public static double CellH(FenceStyle s)
            => IsList(s) ? Math.Max(24, s.ItemFontSize + 10) : (s.ShowItemName ? 74 : 48);
        public static double CellW(FenceStyle s, double w) => IsList(s) ? Math.Max(1, w - 16) : IconCellW;
        public static int Cols(FenceStyle s, double w)
            => IsList(s) ? 1 : Math.Max(1, (int)((w - 16) / IconCellW));

        // 条目区可视高度（不含玻璃内边距、标题栏、顶部间距）
        public static double BodyH(FenceStyle s, double h)
            => Math.Max(1, h - BodyPad * 2 - BarH(s) - ItemTopPad);
        public static int Rows(FenceStyle s, double h)
            => Math.Max(1, (int)Math.Floor(BodyH(s, h) / CellH(s)));
        public static int Capacity(FenceStyle s, double w, double h) => Cols(s, w) * Rows(s, h);
    }

    internal sealed class FenceSurfaceVisual
    {
        public const string TagItem = "item";
        public const string TagTitle = "title";
        public const string TagBtnMenu = "menu";
        public const string TagBtnCollapse = "collapse";
        public const string TagBadge = "badge";
        public const string TagResize = "resize";      // 右下角缩放手柄
        public const string TagInsertLine = "insert";  // 内部重排插入指示线

        private readonly Fence _fence;
        private readonly SurfaceState _state;
        public C.Grid Root { get; }          // 渲染宿主：带 DPI 缩放，尺寸 = 物理像素
        private readonly C.Grid _content;    // 1:1 逻辑（DIP）视觉树，命中测试用它

        // 命中表：元素 Tag → 数据（条目索引 / 按钮名）
        private readonly Dictionary<DependencyObject, (string tag, int index)> _hitMap = new();

        public FenceSurfaceVisual(Fence fence, double width, double height, IEnumerable<FenceItem> items,
                                  SurfaceState state, double scale = 1.0)
        {
            _fence = fence;
            _state = state;
            _content = Build(width, height, items.ToList(), state.Truncated);
            // 逻辑尺寸排版 + 外层整体缩放：文本/圆角仍是矢量，按物理像素位图落盘，150% 下不糊。
            // 缩放放在宿主上而不是内容上——内容保持 DIP 坐标，命中测试直接用 DIP 点，不受变换干扰。
            Root = new C.Grid();
            if (Math.Abs(scale - 1.0) > 0.001) Root.LayoutTransform = new M.ScaleTransform(scale, scale);
            Root.Children.Add(_content);
            var px = new Size(width * scale, height * scale);
            Root.Measure(px);
            Root.Arrange(new Rect(px));
            Root.UpdateLayout();
        }

        static SolidColorBrush Brush(string hex, byte? alphaOverride = null)
        {
            try
            {
                var c = (M.Color)ColorConverter.ConvertFromString(hex);
                if (alphaOverride.HasValue) c.A = alphaOverride.Value;
                return new SolidColorBrush(c);
            }
            catch { return new SolidColorBrush(Colors.White); }
        }

        private C.Grid Build(double width, double height, List<FenceItem> items, int truncated)
        {
            var root = new C.Grid { Width = width, Height = height };
            var s = _fence.Style;
            bool list = SurfaceMetrics.IsList(s);

            // 主体圆角玻璃（拖入时高亮描边）
            var body = new C.Border
            {
                CornerRadius = new CornerRadius(12),
                BorderBrush = _state.DragOver
                    ? new SolidColorBrush(M.Color.FromArgb(0xFF, 0x4C, 0xAF, 0xFF))
                    : new SolidColorBrush(M.Color.FromArgb(0x55, 255, 255, 255)),
                BorderThickness = new Thickness(_state.DragOver ? 2 : 1),
                Padding = new Thickness(SurfaceMetrics.BodyPad),
                Background = Brush(s.BgColor),
            };
            var grid = new C.Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // 标题栏：外层 Border 承载圆角背景，内层 Grid 排标题/按钮。
            // 折叠态整块围栏只剩标题栏（高 40），四角全圆才能贴合背景玻璃的圆角；
            // 展开态只圆顶部两角（外框圆角 12 - BodyPad 6 = 6），底部直角接条目区，避免悬浮条割裂感。
            var barH = SurfaceMetrics.BarH(s);
            var barCorner = _fence.Collapsed
                ? new CornerRadius(6)
                : new CornerRadius(6, 6, 0, 0);
            var titleBarBg = new C.Border
            {
                Height = barH,
                Tag = TagTitle,
                CornerRadius = barCorner,
                Background = Brush(s.TitleBarColor),
            };
            Grid.SetRow(titleBarBg, 0);
            var titleBar = new C.Grid();
            var title = new TextBlock
            {
                Text = _fence.Title,
                Foreground = Brush(s.TitleColor),
                FontFamily = new FontFamily(s.TitleFontFamily),
                FontSize = s.TitleFontSize,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(8, 0, 52, 0),
                Tag = TagTitle,
            };
            title.HorizontalAlignment = s.TitleAlign switch
            {
                "Center" => HorizontalAlignment.Center,
                "Right" => HorizontalAlignment.Right,
                _ => HorizontalAlignment.Left,
            };
            titleBar.Children.Add(title);
            var strip = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            strip.Children.Add(MakeGlyph("⋯", TagBtnMenu, s.TitleColor));
            strip.Children.Add(MakeGlyph("▾", TagBtnCollapse, s.TitleColor));
            titleBar.Children.Add(strip);
            titleBarBg.Child = titleBar;
            grid.Children.Add(titleBarBg);
            Register(title, TagTitle, -1);
            Register(strip.Children[0], TagBtnMenu, -1);
            Register(strip.Children[1], TagBtnCollapse, -1);

            // 条目区：用 Canvas 精确定位（图标网格 / 列表行），滚动用 TranslateTransform
            double areaW = width - SurfaceMetrics.BodyPad * 2;
            double areaH = Math.Max(height - barH - SurfaceMetrics.BodyPad * 2, 1);
            var area = new C.Grid { Clip = new RectangleGeometry(new Rect(0, 0, areaW, areaH)) };
            Grid.SetRow(area, 1);
            var canvas = new C.Canvas { Width = areaW, Height = areaH };
            canvas.RenderTransform = new TranslateTransform(0, -_state.ScrollY);
            double cellW = SurfaceMetrics.CellW(s, width);
            double cellH = SurfaceMetrics.CellH(s);
            int cols = SurfaceMetrics.Cols(s, width);
            // 条目从标题栏下方一段间距处开始排（此前 top=0 直接贴着标题栏底）
            double top0 = SurfaceMetrics.ItemTopPad;

            // 插入指示线：先画在条目下层，避免盖住图标（列表=水平线，图标=竖线）
            if (_state.InsertIndex >= 0 && !_fence.Collapsed)
            {
                var line = _state.InsertInList
                    ? new C.Border { Height = 3, Width = Math.Max(areaW - SurfaceMetrics.ItemGapX * 2, 40),
                        Background = new SolidColorBrush(M.Color.FromArgb(0xFF, 0x4C, 0xAF, 0xFF)), CornerRadius = new CornerRadius(1) }
                    : new C.Border { Width = 3, Height = Math.Max(cellH - 2, 4),
                        Background = new SolidColorBrush(M.Color.FromArgb(0xFF, 0x4C, 0xAF, 0xFF)), CornerRadius = new CornerRadius(1) };
                int idx = Math.Min(_state.InsertIndex, Math.Max(items.Count, 0));
                int row = idx / cols, col = idx % cols;
                if (_state.InsertInList)
                {
                    C.Canvas.SetLeft(line, SurfaceMetrics.ItemGapX);
                    C.Canvas.SetTop(line, Math.Max(0, top0 + row * cellH - 2));
                }
                else
                {
                    C.Canvas.SetLeft(line, Math.Max(0, SurfaceMetrics.ItemGapX + col * cellW - 2));
                    C.Canvas.SetTop(line, top0 + row * cellH);
                }
                line.Tag = TagInsertLine;
                canvas.Children.Add(line);
            }

            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                var cell = BuildItem(it, cellW, cellH, list, s, i == _state.HoverIndex);
                C.Canvas.SetLeft(cell, list ? SurfaceMetrics.ItemGapX
                                            : SurfaceMetrics.ItemGapX + (i % cols) * cellW);
                C.Canvas.SetTop(cell, top0 + (i / cols) * cellH);
                canvas.Children.Add(cell);
                Register(cell, TagItem, i);
                // 整个格子及其子元素都映射到该条目索引
                foreach (var d in Descendants(cell)) Register(d, TagItem, i);
            }
            area.Children.Add(canvas);
            grid.Children.Add(area);

            // 右下角截断计数角标（「┘」折线 + 数字）：省略/滚动两种模式、图标/列表两种布局都显示，
            // 与旧 WPF 版（TruncBadge）同款；单击数字把围栏撑大到装得下全部条目。
            if (!_fence.Collapsed && truncated > 0)
            {
                var badge = new C.Grid
                {
                    Width = SurfaceMetrics.BadgeSize, Height = SurfaceMetrics.BadgeSize, Tag = TagBadge,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, SurfaceMetrics.BadgeMargin, SurfaceMetrics.BadgeMargin),
                    Background = new SolidColorBrush(M.Color.FromArgb(0x01, 0, 0, 0)),   // 可命中
                };
                badge.Children.Add(new System.Windows.Shapes.Path
                {
                    Data = M.Geometry.Parse("M3,23 L23,23 L23,3"),
                    Stroke = Brush(s.TitleColor),
                    StrokeThickness = 2,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Opacity = 0.9,
                    Stretch = Stretch.None,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                badge.Children.Add(new C.TextBlock
                {
                    Text = truncated.ToString(), Foreground = Brush(s.TitleColor), FontSize = 11, FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 5, 3),
                });
                Grid.SetRow(badge, 1);
                grid.Children.Add(badge);
                Register(badge, TagBadge, -1);
                foreach (var d in Descendants(badge)) Register(d, TagBadge, -1);
            }

            body.Child = grid;
            root.Children.Add(body);

            // 右下角缩放手柄：不再画三条斜纹（用户只要光标变化），命中由 FenceSurface.HitTest 的几何判定负责。

            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();
            return root;
        }

        private C.Grid BuildItem(FenceItem it, double cellW, double cellH, bool list, FenceStyle s, bool hovered)
        {
            var cell = new C.Grid { Width = cellW, Height = cellH };
            if (it.IsSelected)
                cell.Background = new SolidColorBrush(M.Color.FromArgb(0x66, 0x5A, 0x8A, 0xDE));
            else if (hovered && !it.IsEllipsis)
                cell.Background = new SolidColorBrush(M.Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));

            double iconSize = list ? 16 : 40;
            var icon = new C.Image
            {
                Source = it.IconSource,
                Width = iconSize, Height = iconSize, Stretch = Stretch.Uniform,
                VerticalAlignment = list ? VerticalAlignment.Center : VerticalAlignment.Top,
                HorizontalAlignment = list ? HorizontalAlignment.Left : HorizontalAlignment.Center,
                Margin = list ? new Thickness(2, 0, 6, 0) : new Thickness(0),
            };
            cell.Children.Add(icon);

            C.TextBlock? name = null;
            if (s.ShowItemName)
            {
                name = new TextBlock
                {
                    Text = it.DisplayName,
                    Foreground = Brush(s.ItemColor),
                    FontFamily = new FontFamily(s.ItemFontFamily),
                    FontSize = s.ItemFontSize,
                    TextTrimming = list ? TextTrimming.CharacterEllipsis : TextTrimming.None,
                    TextWrapping = list ? TextWrapping.NoWrap : TextWrapping.Wrap,
                    HorizontalAlignment = list ? HorizontalAlignment.Left : HorizontalAlignment.Center,
                    TextAlignment = list ? TextAlignment.Left : TextAlignment.Center,
                    VerticalAlignment = list ? VerticalAlignment.Center : VerticalAlignment.Top,
                    // 列表：图标列已由 Grid 列分隔，这里只留 2px 呼吸；原来再叠 24px 导致中间一大段空白
                    Margin = list ? new Thickness(2, 0, 4, 0) : new Thickness(2, 4, 2, 0),
                };
                cell.Children.Add(name);
            }

            if (list)
            {
                // 列表行：图标列 Auto + 文字列 *（顺序必须在设置 Column 之前建好，否则附加属性无列可落）
                cell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                C.Grid.SetColumn(icon, 0);
                if (name != null) C.Grid.SetColumn(name, 1);
            }
            else
            {
                // 图标格：上行放图标、下行放文字。此前用 Canvas.SetTop 给 Grid 子元素定位（无效），
                // 文字被垂直居中到 74px 格子的中间，正好压在 40px 图标上 —— 就是"图标与文字往上挤"。
                cell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(iconSize) });
                cell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                C.Grid.SetRow(icon, 0);
                if (name != null)
                {
                    C.Grid.SetRow(name, 1);
                    name.MaxHeight = Math.Max(0, cellH - iconSize - 4);
                }
            }
            return cell;
        }

        private static TextBlock MakeGlyph(string glyph, string tag, string color)
            => new TextBlock
            {
                Text = glyph, Width = 24, Height = 24, TextAlignment = TextAlignment.Center,
                Foreground = Brush(color), Tag = tag,
                VerticalAlignment = VerticalAlignment.Center,
            };

        static IEnumerable<DependencyObject> Descendants(DependencyObject root)
        {
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                var c = VisualTreeHelper.GetChild(root, i);
                yield return c;
                foreach (var d in Descendants(c)) yield return d;
            }
        }

        private void Register(DependencyObject el, string tag, int index) => _hitMap[el] = (tag, index);

        // 命中：返回 tag 与条目索引（未命中返回 null）。坐标是 DIP（与内容视觉树同系）。
        public (string tag, int index)? HitTest(double x, double y)
        {
            var result = VisualTreeHelper.HitTest(_content, new Point(x, y));
            if (result == null) return null;
            var d = (DependencyObject)result.VisualHit;
            while (d != null)
            {
                if (_hitMap.TryGetValue(d, out var info)) return info;
                d = VisualTreeHelper.GetParent(d);
            }
            return null;
        }
    }
}
