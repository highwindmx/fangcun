using System;
using System.IO;
using System.Text.Json;
using Fangcun;

// 验证 IconService.EnsureIconFile 能否为真实条目导出合法 .ico（任务栏跳转列表用）
var cfg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Fangcun", "config.json");
using var doc = JsonDocument.Parse(File.ReadAllText(cfg));
var fenceTitle = args.Length > 0 ? args[0] : "自制软件";

int ok = 0, fail = 0;
foreach (var f in doc.RootElement.GetProperty("Fences").EnumerateArray())
{
    if (f.GetProperty("Title").GetString() != fenceTitle) continue;
    foreach (var it in f.GetProperty("Items").EnumerateArray())
    {
        string name = it.TryGetProperty("DisplayName", out var dn) ? dn.GetString() ?? "" : "";
        string path = it.TryGetProperty("Path", out var p) ? p.GetString() ?? "" : "";
        string target = it.TryGetProperty("TargetPath", out var tp) ? tp.GetString() ?? "" : "";
        string iconPath = it.TryGetProperty("IconPath", out var ip) ? ip.GetString() ?? "" : "";
        int iconIndex = it.TryGetProperty("IconIndex", out var ii) ? ii.GetInt32() : 0;

        string src = path;
        int idx = -1;
        if (!string.IsNullOrEmpty(iconPath) && File.Exists(iconPath)) { src = iconPath; idx = iconIndex; }
        else if (!string.IsNullOrEmpty(target) && (File.Exists(target) || Directory.Exists(target))) src = target;

        string? ico = IconService.EnsureIconFile(src, idx);
        if (ico != null && File.Exists(ico))
        {
            var head = new byte[8];
            using (var fs = File.OpenRead(ico)) fs.ReadExactly(head, 0, 8);
            bool validIco = head[0] == 0 && head[1] == 0 && head[2] == 1 && head[3] == 0;
            var size = new FileInfo(ico).Length;
            // 反解：能被 System.Drawing.Icon 正常加载 = Windows 图标解码器认可这个文件
            string decode;
            try
            {
                using var back = new System.Drawing.Icon(ico);
                using var bmp = back.ToBitmap();
                decode = $"{back.Width}x{back.Height}/{bmp.Width}x{bmp.Height}";
                var png = Path.Combine(AppContext.BaseDirectory, "preview_" + Path.GetFileNameWithoutExtension(ico) + ".png");
                bmp.Save(png, System.Drawing.Imaging.ImageFormat.Png);
            }
            catch (Exception ex) { decode = "FAIL:" + ex.GetType().Name; }

            Console.WriteLine($"OK   {name,-10} src={Path.GetFileName(src),-24} idx={idx,-2} size={size,6} ico={validIco} decode={decode}  {ico}");
            if (validIco && !decode.StartsWith("FAIL")) ok++; else fail++;
        }
        else
        {
            Console.WriteLine($"FAIL {name,-10} src={src}");
            fail++;
        }
    }
}
Console.WriteLine($"---- ok={ok} fail={fail}");
return fail == 0 ? 0 : 1;
