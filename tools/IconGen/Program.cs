// 方寸多尺寸 ico 生成器（零第三方依赖，System.Drawing 即可）。
// 用法：dotnet run --project tools/IconGen/IconGen.csproj -- <输出路径>
// 设计：灰圆角方 + 白色"寸"字；字号比例与 App.MakeTrayIcon 保持一致（缩到 16px 不顶边）。
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

internal static class Program
{
    private static readonly int[] Sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
    private static readonly double[] Pads = { 0.04, 0.06, 0.08, 0.10, 0.10, 0.10, 0.10, 0.10, 0.10 };
    private static readonly double[] Radii = { 0.28, 0.26, 0.24, 0.22, 0.22, 0.22, 0.22, 0.22, 0.22 };
    private static readonly double[] Fonts = { 0.44, 0.46, 0.48, 0.49, 0.51, 0.53, 0.53, 0.53, 0.53 };

    private static void Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("usage: IconGen <output.ico>");
            Environment.Exit(1);
        }
        Generate(args[0]);
        Console.WriteLine($"已写入 {args[0]} ({new FileInfo(args[0]).Length} bytes)");
    }

    private static void Generate(string path)
    {
        var pngs = new byte[Sizes.Length][];
        for (int i = 0; i < Sizes.Length; i++)
            pngs[i] = Render(Sizes[i], Pads[i], Radii[i], Fonts[i]);

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var w = new BinaryWriter(fs);
        w.Write((ushort)0);   // ICONDIR.reserved
        w.Write((ushort)1);   // type: icon
        w.Write((ushort)Sizes.Length);
        int off = 6 + 16 * Sizes.Length;
        for (int i = 0; i < Sizes.Length; i++)
        {
            byte dim = Sizes[i] >= 256 ? (byte)0 : (byte)Sizes[i];
            w.Write(dim); w.Write(dim);
            w.Write((byte)0); w.Write((byte)0);
            w.Write((ushort)1); w.Write((ushort)32);
            w.Write((uint)pngs[i].Length); w.Write((uint)off);
            off += pngs[i].Length;
        }
        foreach (var p in pngs) w.Write(p);
    }

    private static byte[] Render(int size, double padR, double radiusR, double fontR)
    {
        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            int pad = Math.Max(1, (int)Math.Round(size * padR));
            int rad = Math.Max(2, (int)Math.Round(size * radiusR));
            int side = size - 1 - 2 * pad;
            if (side < 3) { pad = 0; side = size; }

            using var path = new GraphicsPath();
            int d = Math.Min(2 * rad, side);
            path.AddArc(pad, pad, d, d, 180, 90);
            path.AddArc(pad + side - d, pad, d, d, 270, 90);
            path.AddArc(pad + side - d, pad + side - d, d, d, 0, 90);
            path.AddArc(pad, pad + side - d, d, d, 90, 90);
            path.CloseFigure();
            using var brush = new SolidBrush(Color.FromArgb(0x66, 0x66, 0x66));
            g.FillPath(brush, path);

            float fontSize = (float)Math.Max(6, Math.Round(size * fontR));
            using var font = new Font("Microsoft YaHei", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("寸", font, Brushes.White, new RectangleF(0, 0, size, size), sf);
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }
}
