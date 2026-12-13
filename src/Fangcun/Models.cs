using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace Fangcun
{
    // 溢出模式：滚动（默认，可纵向滚动） / 省略（不塞占位格：隐藏滚动条，超出部分由右下角折线角标显示被裁数量，点击角标向下撑大显示全部）
    public enum OverflowMode { Scroll, Ellipsis }

    // 层叠模式（围栏相对其他窗口的层级）：
    // 置底 Bottom = 贴桌面（owner=桌面 SHELLDLL_DefView，Win+D 不隐藏，且沉到普通窗口之下；默认，等同当前行为）
    // 置顶 Top    = 在置底基础上叠加 WS_EX_TOPMOST，始终置于所有非置顶窗口之上，同时仍 Win+D 免疫
    // 窗口 Window = 解除桌面 owner，去掉不激活/置顶，成为独立顶层窗口：随普通窗口 z 序、可聚焦、Win+D 会最小化、可 Alt+Tab
    public enum LayerMode { Bottom, Top, Window }

    // 同步模式（围栏内容来源）：
    // 手动 Manual = 当前默认状态，条目由用户自由增删/拖拽管理。
    // 监视 Watch  = 监视某文件夹，按后缀筛选后把该文件夹内的文件（新增/删除/重命名）实时同步进围栏，
    //               围栏成为该文件夹的“活镜像”（双击打开仍指向真实文件/快捷方式）。
    public enum SyncMode { Manual, Watch }

    public abstract class ViewModelBase : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name!));
    }

    public class FenceItem : ViewModelBase
    {
        private string _path = "";
        public string Path
        {
            get => _path;
            set
            {
                if (_path == value) return;
                _path = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IconSource));   // 重命名换路径后图标按新路径重取
            }
        }

        private string? _targetPath;

        /// <summary>快捷方式(.lnk)解析出的真实目标。仅 .lnk 条目有值，随配置持久化。
        /// 条目仍以 .lnk 路径为准（保留参数/工作目录/提权语义），该字段用于：
        /// 取目标自身图标（不带快捷方式小箭头）、右键定位到目标、快捷方式被删后仍能打开目标。</summary>
        public string? TargetPath
        {
            get => _targetPath;
            set
            {
                if (_targetPath == value) return;
                _targetPath = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IconSource));   // 监视模式重命名换成别的目标时，图标随之刷新
            }
        }

        // .lnk 里指定的自定义图标（如 pythonw.exe 快捷方式指向一个 app_icon.ico）。
        // 目标本身没有像样图标时，必须用它，否则图标会“消失”。随配置持久化。
        private string? _iconPath;
        public string? IconPath
        {
            get => _iconPath;
            set
            {
                if (_iconPath == value) return;
                _iconPath = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IconSource));
            }
        }
        private int _iconIndex;
        public int IconIndex
        {
            get => _iconIndex;
            set
            {
                if (_iconIndex == value) return;
                _iconIndex = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IconSource));
            }
        }

        [JsonIgnore]
        public ImageSource? IconSource
        {
            get
            {
                // 1) 快捷方式自定义图标优先（取指定索引，能拿到 .ico / DLL 资源里的那一个）
                if (!string.IsNullOrEmpty(IconPath) && File.Exists(IconPath!))
                    return IconService.GetIcon(IconPath!, IconIndex);
                // 2) 目标自身图标（无快捷方式小箭头）
                var p = !string.IsNullOrEmpty(TargetPath)
                        && (File.Exists(TargetPath) || Directory.Exists(TargetPath))
                    ? TargetPath!
                    : Path;
                return IconService.GetIcon(p);
            }
        }

        private string _displayName = "";
        public string DisplayName
        {
            get => _displayName;
            set
            {
                if (_displayName == value) return;
                _displayName = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HoverTip));   // 监视模式重命名后提示内容随之刷新
            }
        }

        /// <summary>悬停提示：完整文件名（条目文字在图标/列表模式下会被裁剪或省略）。
        /// 用系统 ToolTip 样式，不跟随围栏自定义字色，保证浅色/深色主题下都可读。
        /// 省略占位格不弹提示；返回 null 时 WPF 不显示 ToolTip。</summary>
        [JsonIgnore]
        public string? HoverTip => IsEllipsis || string.IsNullOrEmpty(_displayName) ? null : _displayName;

        public int Order { get; set; }
        private bool _isSelected;
        [JsonIgnore]
        public bool IsSelected { get => _isSelected; set { if (_isSelected == value) return; _isSelected = value; OnPropertyChanged(); } }
        public bool IsEllipsis { get; set; }
        [JsonIgnore] public int EllipsisCount { get; set; }
    }

    public class FenceStyle : ViewModelBase
    {
        private string _titleFontFamily = "Microsoft YaHei";
        public string TitleFontFamily { get => _titleFontFamily; set { _titleFontFamily = value; OnPropertyChanged(); } }

        private double _titleFontSize = 14;
        public double TitleFontSize { get => _titleFontSize; set { _titleFontSize = value; OnPropertyChanged(); } }

        private string _titleColor = "#FFFFFF";
        public string TitleColor { get => _titleColor; set { _titleColor = value; OnPropertyChanged(); } }

        // 标题栏底色（#AARRGGBB）。默认半透明深色横条，与围栏主体区分
        private string _titleBarColor = "#33000000";
        public string TitleBarColor { get => _titleBarColor; set { _titleBarColor = value; OnPropertyChanged(); } }

        // Left / Center / Right
        private string _titleAlign = "Left";
        public string TitleAlign { get => _titleAlign; set { _titleAlign = value; OnPropertyChanged(); } }

        private string _itemFontFamily = "Microsoft YaHei";
        public string ItemFontFamily { get => _itemFontFamily; set { _itemFontFamily = value; OnPropertyChanged(); } }

        private double _itemFontSize = 11;
        public double ItemFontSize { get => _itemFontSize; set { _itemFontSize = value; OnPropertyChanged(); } }

        private string _itemColor = "#FFFFFF";
        public string ItemColor { get => _itemColor; set { _itemColor = value; OnPropertyChanged(); } }

        private bool _showItemName = true;
        public bool ShowItemName { get => _showItemName; set { _showItemName = value; OnPropertyChanged(); } }

        // Icon / List
        private string _itemLayout = "Icon";
        public string ItemLayout { get => _itemLayout; set { _itemLayout = value; OnPropertyChanged(); } }

        // 围栏背景色（#AARRGGBB），手动模式使用
        private string _bgColor = "#80000000";
        public string BgColor { get => _bgColor; set { _bgColor = value; OnPropertyChanged(); } }

        // 背景随桌面壁纸自适应（采样壁纸在围栏区域的平均色作半透明背景）
        private bool _useWallpaperTint;
        public bool UseWallpaperTint { get => _useWallpaperTint; set { _useWallpaperTint = value; OnPropertyChanged(); } }
    }

    // 一块屏上的相对位置（DIP，相对该屏工作区左上角）
    public sealed class FencePlacement
    {
        public double X { get; set; }
        public double Y { get; set; }
    }

    public class Fence : ViewModelBase
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();

        private string _title = "新围栏";
        public string Title { get => _title; set { _title = value; OnPropertyChanged(); } }

        private double _x = 200;
        public double X { get => _x; set { _x = value; OnPropertyChanged(); } }

        private double _y = 200;
        public double Y { get => _y; set { _y = value; OnPropertyChanged(); } }

        private double _width = 240;
        public double Width { get => _width; set { _width = value; OnPropertyChanged(); } }

        // 展开态高度（DIP），高度的唯一权威。折叠只把窗口缩到 40，不动这个值。
        private double _expandedHeight = 320;
        public double ExpandedHeight { get => _expandedHeight; set { _expandedHeight = value; OnPropertyChanged(); } }

        // 运行时高度：折叠 = 40，展开 = ExpandedHeight。不落盘，避免与 ExpandedHeight 形成第二个真相源。
        [JsonIgnore]
        public double Height
        {
            get => _collapsed ? 40 : _expandedHeight;
            set { if (!_collapsed) ExpandedHeight = value; }
        }

        // 旧配置字段：仅供启动迁移读取（Height / NormalHeight 两份高度曾互相打架），迁移后置空、不再写出。
        [JsonPropertyName("Height"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? LegacyHeight { get; set; }

        [JsonPropertyName("NormalHeight"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? LegacyNormalHeight { get; set; }

        private bool _collapsed;
        public bool Collapsed { get => _collapsed; set { _collapsed = value; OnPropertyChanged(); } }

        private OverflowMode _overflow = OverflowMode.Ellipsis;
        public OverflowMode Overflow { get => _overflow; set { _overflow = value; OnPropertyChanged(); } }

        private LayerMode _layer = LayerMode.Bottom;
        public LayerMode LayerMode { get => _layer; set { if (_layer != value) { _layer = value; OnPropertyChanged(); } } }

        private SyncMode _sync = SyncMode.Manual;
        public SyncMode SyncMode { get => _sync; set { if (_sync != value) { _sync = value; OnPropertyChanged(); } } }

        // 监视模式：被监视的文件夹路径（地址）
        public string WatchPath { get; set; } = "";
        // 监视模式：后缀筛选（如 "txt" / "*.txt;*.png" / 留空=全部），分号或逗号分隔，忽略大小写与前后空白
        public string WatchFilter { get; set; } = "";

        // 每屏位置记忆：键 = Screen.DeviceName（如 \\.\DISPLAY2），值 = 相对该屏工作区左上角的 DIP 偏移。
        // 一块屏一份、互不覆盖：围栏拖到哪块屏就记哪块，拖回去仍是原位置；三块以上的屏也能各记一份。
        public Dictionary<string, FencePlacement> Placements { get; set; } = new();

        // 归属屏：用户最后一次把围栏放在哪块屏。该屏不在场时只借用别的屏显示，绝不改写它，
        // 所以副屏拔掉→插回能回原位。空 = 尚未记录（启动时按 X/Y 所在屏补记）。
        public string? HomeScreenId { get; set; }

        // 旧版「主记忆 + 兜底记忆」两套槽位：仅供迁移读取，迁移后置空、不再写出。
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ScreenId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? RelX { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? RelY { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? FallbackScreenId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? FallbackRelX { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? FallbackRelY { get; set; }

        private FenceStyle _style = new();
        public FenceStyle Style { get => _style; set { _style = value; OnPropertyChanged(); } }

        private ObservableCollection<FenceItem> _items = new();
        public ObservableCollection<FenceItem> Items { get => _items; set { _items = value; OnPropertyChanged(); } }
    }

    // 双击空白处弹出的收藏条目：文件夹路径或 .lnk 快捷方式、显示名、可选自定义图标；
    // 另支持 IsSeparator 占位项，用于在快收菜单里分组。
    public class FavoriteFolder : ViewModelBase
    {
        private string _path = "";
        public string Path
        {
            get => _path;
            set
            {
                if (_path == value) return;
                _path = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IconSource));
            }
        }

        private string? _name;
        public string? Name
        {
            get => _name;
            set { if (_name == value) return; _name = value; OnPropertyChanged(); }
        }

        // 分割线占位项：菜单里渲染成一条横线，不参与打开。旧配置无此字段时默认 false，自动兼容。
        public bool IsSeparator { get; set; }

        // 快捷方式(.lnk)解析出的真实目标，仅 .lnk 项有值，随配置持久化。
        // Path 仍保留 .lnk 本身（带参数/工作目录/提权语义），此字段只用于取目标自身图标（无小箭头）。
        private string? _targetPath;
        public string? TargetPath
        {
            get => _targetPath;
            set
            {
                if (_targetPath == value) return;
                _targetPath = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IconSource));
            }
        }

        // 自定义图标来源（.ico/.exe/.dll）与资源索引；为空时使用目标/文件夹默认图标。
        private string? _iconPath;
        public string? IconPath
        {
            get => _iconPath;
            set
            {
                if (_iconPath == value) return;
                _iconPath = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IconSource));
            }
        }

        private int _iconIndex = -1;
        public int IconIndex
        {
            get => _iconIndex;
            set
            {
                if (_iconIndex == value) return;
                _iconIndex = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IconSource));
            }
        }

        // 设置窗直接绑定这个计算属性；IconPath/IconIndex/Path/TargetPath 变化时会重新取图。
        // 与围栏 FenceItem 同一套顺序：自定义图标 → 目标自身图标（无快捷方式小箭头）→ 兜底路径。
        [JsonIgnore]
        public ImageSource? IconSource
        {
            get
            {
                if (!string.IsNullOrEmpty(_iconPath))
                {
                    var custom = IconService.GetIcon(_iconPath!, Math.Max(0, _iconIndex), small: false);
                    if (custom != null) return custom;
                }
                var p = !string.IsNullOrEmpty(_targetPath)
                        && (File.Exists(_targetPath) || Directory.Exists(_targetPath))
                    ? _targetPath!
                    : _path;
                return IconService.GetIcon(p, -1, small: false);
            }
        }
    }

    // 快收唤起方式：三种“空白处双击”，区别在于是否要求按住 Ctrl / Shift
    public enum FavoritesTriggerMode
    {
        DoubleClick = 0,
        CtrlDoubleClick = 1,
        ShiftDoubleClick = 2,
    }

    public class AppConfig
    {
        public ObservableCollection<Fence> Fences { get; set; } = new();

        // 收藏夹（桌面/资源管理器空白处双击弹出）。用 ObservableCollection：
        // 快收设置窗直接绑定同一份集合，拖拽/排序/增删即时生效，也不会覆盖其它入口（如“添加当前文件夹”）新增的项。
        public ObservableCollection<FavoriteFolder> FavoriteFolders { get; set; } = new();

        // 是否启用快收。旧配置无此字段时默认开启。
        public bool FavoritesDoubleClickEnabled { get; set; } = true;

        // 快收唤起方式。旧配置无此字段时默认双击空白处。
        public FavoritesTriggerMode FavoritesTrigger { get; set; } = FavoritesTriggerMode.DoubleClick;
        // 任务栏抽屉包含哪些围栏（按加入顺序），空集合 = 抽屉里没有任何条目。
        // 首次使用默认为空——不再"至少回退到第一个围栏"，否则取消加入后条目仍然在。
        public List<string> TaskbarDrawerFenceIds { get; set; } = new();

        // 任务栏图标是否显示（托盘「显示/隐藏任务栏抽屉」）。默认关闭：
        // 只有用户主动给某个围栏勾上「加入抽屉」时才自动打开，避免首启就挂一个空图标。
        public bool TaskbarDrawerEnabled { get; set; }

        // Bottom 围栏使用自绘分层桌面子窗（FenceSurface），摆脱 owner 重挂与键盘钩子。
        // 默认开启：Bottom 围栏走分层方案；Top/Window 模式仍用原 FenceWindow。
        // 若要临时回退到旧的 Bottom 实现，可在 config.json 里显式设为 false。
        public bool UseLayeredBottomFence { get; set; } = true;

        // 旧版单值抽屉源，仅供读取老配置时迁移一次；迁移后置空，防止"取消全部加入"后被复活。
        public string? TaskbarDrawerFenceId { get; set; }
    }
}
