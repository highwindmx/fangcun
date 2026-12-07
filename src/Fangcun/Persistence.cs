using System;
using System.IO;
using System.Text.Json;

namespace Fangcun
{
    /// <summary>
    /// 布局/条目持久化到 %LocalAppData%/Fangcun/config.json
    /// </summary>
    internal static class Persistence
    {
        private static readonly string FilePath =
            Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "Fangcun", "config.json");
        private static readonly string LogPath =
            Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "Fangcun", "fangcun.log");
        private static readonly object _logLock = new();

        public static AppConfig Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var json = File.ReadAllText(FilePath);
                    var cfg = JsonSerializer.Deserialize<AppConfig>(json);
                    if (cfg != null) return cfg;
                }
            }
            catch (Exception ex)
            {
                LogError($"Load 失败: {ex.Message}（将使用空配置，原文件保留以便排查）");
            }
            return new AppConfig();
        }

        public static void Save(AppConfig cfg)
        {
            try
            {
                var dir = Path.GetDirectoryName(FilePath)!;
                Directory.CreateDirectory(dir);
                var json = JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true });

                // 原子写：先写同目录临时文件再原子替换。直接 File.WriteAllText 覆盖时若断电/崩溃，
                // config.json 会写坏成半截 JSON，下次 Load 静默返回空配置 → 所有围栏/位置/抽屉配置丢失。
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, FilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                LogError($"Save 失败: {ex}");
            }
        }

        private static void LogError(string msg)
        {
            try
            {
                var dir = Path.GetDirectoryName(LogPath)!;
                Directory.CreateDirectory(dir);
                lock (_logLock)
                    File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}{Environment.NewLine}");
            }
            catch { }
        }
    }
}
