using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Shell;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        string log = Path.Combine(Path.GetTempPath(), "jumplist_probe.txt");
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Windows\Recent\CustomDestinations");
        var lines = new List<string>();

        string Snapshot() => Directory.Exists(dir)
            ? string.Join(" | ", Directory.GetFiles(dir)
                .Select(f => new FileInfo(f))
                .OrderByDescending(f => f.LastWriteTime)
                .Take(4)
                .Select(f => $"{f.Name}:{f.Length}@{f.LastWriteTime:HH:mm:ss}"))
            : "no-dir";

        try
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var w = new Window
            {
                Width = 1,
                Height = 1,
                Left = -32000,
                Top = -32000,
                ShowInTaskbar = true,
                WindowStyle = WindowStyle.None,
                ShowActivated = false,
                Title = "JumpListProbe"
            };

            w.Loaded += (_, _) =>
            {
                try
                {
                    lines.Add("before=" + Snapshot());
                    var list = new JumpList();
                    list.JumpItemsRejected += (_, e) =>
                        lines.Add($"REJECTED {e.RejectedItems.Count}: {string.Join(",", e.RejectionReasons)}");

                    // 本轮要验证的是「多个围栏 + 分隔线 + 缓存 .ico」这套组合会不会被整批拒绝
                    list.JumpItems.Add(new JumpTask
                    {
                        Title = "PROBE_EXPLORER",
                        ApplicationPath = @"C:\Windows\explorer.exe",
                        Arguments = "\"C:\\Windows\""
                    });
                    list.JumpItems.Add(new JumpTask
                    {
                        Title = "PROBE_NOTEPAD",
                        ApplicationPath = @"C:\Windows\System32\notepad.exe"
                    });

                    // 空 JumpTask = 分隔线（WPF 打 AppUserModel_IsDestListSeparator，仅默认 Tasks 分类有效）
                    list.JumpItems.Add(new JumpTask());
                    lines.Add("separator-index=2");

                    // 带缓存 .ico 图标的条目：验证 IconResourcePath 指向自建 ico 是否被接受
                    var iconDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Fangcun", "icons");
                    var ico = Directory.Exists(iconDir) ? Directory.GetFiles(iconDir, "*.ico").FirstOrDefault() : null;
                    var withIcon = new JumpTask
                    {
                        Title = "PROBE_ICON",
                        ApplicationPath = @"C:\Windows\explorer.exe",
                        Arguments = "\"C:\\Windows\""
                    };
                    if (ico != null)
                    {
                        withIcon.IconResourcePath = ico;
                        withIcon.IconResourceIndex = 0;
                        lines.Add("icon=" + ico);
                    }
                    list.JumpItems.Add(withIcon);

                    int added = list.JumpItems.Count;
                    JumpList.SetJumpList(app, list);
                    lines.Add($"added={added} after={list.JumpItems.Count}");
                    Thread.Sleep(1200);
                    lines.Add("after=" + Snapshot());
                }
                catch (Exception ex)
                {
                    lines.Add("EX=" + ex);
                }
                finally
                {
                    File.WriteAllLines(log, lines);
                    app.Shutdown();
                }
            };

            app.Run(w);
        }
        catch (Exception ex)
        {
            lines.Add("FATAL=" + ex);
            File.WriteAllLines(log, lines);
        }
    }
}
