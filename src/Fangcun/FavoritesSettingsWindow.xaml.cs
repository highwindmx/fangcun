using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace Fangcun
{
    /// <summary>
    /// 快收设置：启用开关 + 收藏文件夹的添加/删除/手动排序/重命名/自定义图标。
    /// 直接绑定 App.Config.FavoriteFolders（ObservableCollection），与快收菜单共享同一份数据，
    /// 因此不会覆盖「添加当前文件夹到收藏」等其它入口刚新增的项。
    /// </summary>
    public partial class FavoritesSettingsWindow : Window, INotifyPropertyChanged
    {
        private static FavoritesSettingsWindow? _instance;

        public FavoritesSettingsWindow()
        {
            InitializeComponent();
            DataContext = this;
            Closed += (_, _) =>
            {
                App.Save();
                _instance = null;
            };
        }

        public static void ShowSingle()
        {
            if (_instance != null)
            {
                if (_instance.WindowState == WindowState.Minimized)
                    _instance.WindowState = WindowState.Normal;
                _instance.Activate();
                return;
            }
            _instance = new FavoritesSettingsWindow();
            _instance.Show();
        }

        public ObservableCollection<FavoriteFolder> Favorites => App.Config.FavoriteFolders;

        // 快收总开关：与配置文件保持同一来源
        public bool Enabled
        {
            get => App.Config.FavoritesDoubleClickEnabled;
            set
            {
                if (App.Config.FavoritesDoubleClickEnabled == value) return;
                App.Config.FavoritesDoubleClickEnabled = value;
                App.Save();
                FavoritesMenu.SetEnabled(value);
                OnPropertyChanged();
            }
        }

        // 唤起方式下拉：0=双击空白处，1=Ctrl+双击，2=Shift+双击
        public int TriggerIndex
        {
            get => (int)App.Config.FavoritesTrigger;
            set
            {
                if (value < 0) return;   // ComboBox 尚未选中时的 -1，忽略
                var mode = (FavoritesTriggerMode)value;
                if (App.Config.FavoritesTrigger == mode) return;
                App.Config.FavoritesTrigger = mode;
                App.Save();
                FavoritesMenu.ResetPendingState();
                OnPropertyChanged();
            }
        }

        private FavoriteFolder? Selected => ListFavorites.SelectedItem as FavoriteFolder;

        // 点行内名称输入框时 TextBox 可能先吃掉鼠标事件，导致 ListBox 不换选中项；
        // 在隧道阶段先把当前行选中，保证「上移/下移/删除/图标」始终作用于用户点的那一行。
        private void Row_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.DataContext is FavoriteFolder fav)
                ListFavorites.SelectedItem = fav;
        }

        private void Add_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog { Title = "选择要加入快收的文件夹", Multiselect = false };
            if (dlg.ShowDialog(this) != true) return;

            string path = dlg.FolderName;
            if (string.IsNullOrWhiteSpace(path)) return;

            var existing = Favorites.FirstOrDefault(f =>
                string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                ListFavorites.SelectedItem = existing;
                ListFavorites.ScrollIntoView(existing);
                return;
            }

            var fav = new FavoriteFolder { Path = path, Name = FavoritesMenu.FriendlyName(path) };
            Favorites.Insert(0, fav);
            ListFavorites.SelectedItem = fav;
            ListFavorites.ScrollIntoView(fav);
            App.Save();
        }

        // 手动添加 Windows 快捷方式（.lnk），可多选。
        // 复用围栏那套 ShellOpen.ResolveShortcut：解析真实目标取无箭头图标，Path 仍保留 .lnk 本身
        // （参数 / 工作目录 / 提权语义都在 .lnk 里，打开时由 ShellOpen.Open 统一处理）。
        private void AddShortcut_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "选择要加入快收的快捷方式（可多选）",
                Filter = "快捷方式 (*.lnk)|*.lnk",
                CheckFileExists = true,
                Multiselect = true
            };
            if (dlg.ShowDialog(this) != true) return;

            FavoriteFolder? first = null;
            foreach (string path in dlg.FileNames)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;

                var existing = Favorites.FirstOrDefault(f =>
                    !f.IsSeparator &&
                    string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    first ??= existing;
                    continue;
                }

                var t = Fangcun.Xichuang.ShellOpen.ResolveShortcut(path);
                string name = System.IO.Path.GetFileNameWithoutExtension(path); // 去掉 .lnk 后缀
                var fav = new FavoriteFolder
                {
                    Path = path,
                    Name = name,
                    TargetPath = t?.TargetPath,
                    // .lnk 自定义图标（IconLocation）可能是通用 exe 里的真图标，保留它，否则图标会"消失"。
                    // IconIndex 用解析值；围栏那边默认 0，这里保持一致。
                    IconPath = string.IsNullOrEmpty(t?.IconLocation) ? null : t!.IconLocation,
                    IconIndex = t?.IconIndex ?? 0
                };
                Favorites.Insert(0, fav);
                first ??= fav;
            }

            if (first != null)
            {
                ListFavorites.SelectedItem = first;
                ListFavorites.ScrollIntoView(first);
                App.Save();
            }
        }

        // 插入分割线占位项，用于把快收菜单分组；可上移/下移/删除，不可改名。
        private void AddSeparator_Click(object sender, RoutedEventArgs e)
        {
            var sep = new FavoriteFolder { IsSeparator = true };
            int i = ListFavorites.SelectedIndex;
            int insertAt = i >= 0 ? i + 1 : 0;   // 有选中项就插在它下面，方便按当前顺序分组
            Favorites.Insert(insertAt, sep);
            ListFavorites.SelectedItem = sep;
            ListFavorites.ScrollIntoView(sep);
            App.Save();
        }

        private void MoveUp_Click(object sender, RoutedEventArgs e) => MoveSelected(-1);

        private void MoveDown_Click(object sender, RoutedEventArgs e) => MoveSelected(1);

        private void MoveSelected(int delta)
        {
            int i = ListFavorites.SelectedIndex;
            int j = i + delta;
            if (i < 0 || j < 0 || j >= Favorites.Count) return;

            Favorites.Move(i, j);
            ListFavorites.SelectedIndex = j;
            App.Save();
        }

        private void Remove_Click(object sender, RoutedEventArgs e)
        {
            var fav = Selected;
            if (fav == null) return;

            int i = ListFavorites.SelectedIndex;
            Favorites.Remove(fav);
            if (Favorites.Count > 0)
                ListFavorites.SelectedIndex = Math.Min(i, Favorites.Count - 1);
            App.Save();
        }

        private void SetIcon_Click(object sender, RoutedEventArgs e)
        {
            var fav = Selected;
            if (fav == null || fav.IsSeparator) return;   // 分割线没有图标

            var dlg = new OpenFileDialog
            {
                Title = "选择图标来源（.ico / .exe / .dll）",
                Filter = "图标与程序 (*.ico;*.exe;*.dll)|*.ico;*.exe;*.dll|所有文件 (*.*)|*.*",
                CheckFileExists = true,
                Multiselect = false
            };
            if (dlg.ShowDialog(this) != true) return;

            fav.IconPath = dlg.FileName;
            fav.IconIndex = 0;   // 取资源中的第一个图标
            App.Save();
        }

        private void ResetIcon_Click(object sender, RoutedEventArgs e)
        {
            var fav = Selected;
            if (fav == null || fav.IsSeparator) return;   // 分割线没有图标

            fav.IconPath = null;
            fav.IconIndex = -1;
            App.Save();
        }

        private void Done_Click(object sender, RoutedEventArgs e) => Close();

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
