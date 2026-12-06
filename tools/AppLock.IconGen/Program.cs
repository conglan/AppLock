using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

// AppLock.IconGen —— 生成与托盘图标一致的盾牌 .ico
//
// 用法：dotnet run --project tools/AppLock.IconGen -- <输出路径.ico>
//
// 绘制参数与 src/AppLock.UI/Services/IconFactory.cs 完全一致（32 基准坐标缩放），
// 保证任务栏/窗口/exe 文件图标与托盘图标视觉统一。

if (args.Length < 1)
{
    Console.Error.WriteLine("用法：AppLock.IconGen <输出路径.ico>");
    return 1;
}

string outPath = args[0];

// 多尺寸帧：16/32/48 供任务栏与标题栏，256 供资源管理器大图
int[] sizes = { 16, 32, 48, 256 };
var frames = new List<byte[]>();
foreach (int size in sizes)
    frames.Add(DrawShieldPng(size));

using var ms = new MemoryStream();
using var bw = new BinaryWriter(ms);

// ICO 头：reserved=0, type=1(图标), count
bw.Write((short)0);
bw.Write((short)1);
bw.Write((short)sizes.Length);

int offset = 6 + 16 * sizes.Length;
for (int i = 0; i < sizes.Length; i++)
{
    int s = sizes[i];
    bw.Write((byte)(s >= 256 ? 0 : s));   // 宽（0 表示 256）
    bw.Write((byte)(s >= 256 ? 0 : s));   // 高
    bw.Write((byte)0);                    // 调色板
    bw.Write((byte)0);                    // 保留
    bw.Write((short)1);                   // 平面数
    bw.Write((short)32);                  // 位深
    bw.Write(frames[i].Length);           // 数据长度
    bw.Write(offset);                     // 偏移
    offset += frames[i].Length;
}

foreach (var frame in frames)
    bw.Write(frame);

string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
File.WriteAllBytes(outPath, ms.ToArray());

Console.WriteLine($"已生成：{outPath}（{ms.Length} 字节，{sizes.Length} 个尺寸）");
return 0;

// 与 IconFactory.CreateTrayIcon 相同的盾牌绘制，按 size/32 缩放
static byte[] DrawShieldPng(int size)
{
    using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
    using (var g = Graphics.FromImage(bmp))
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        float k = size / 32f;

        // 盾牌轮廓
        using var shieldPath = new GraphicsPath();
        shieldPath.AddLines(new[]
        {
            new PointF(16 * k, 2 * k),
            new PointF(28 * k, 7 * k),
            new PointF(28 * k, 16 * k),
            new PointF(16 * k, 30 * k),
            new PointF(4 * k, 16 * k),
            new PointF(4 * k, 7 * k)
        });
        shieldPath.CloseFigure();

        using var shieldBrush = new LinearGradientBrush(
            new PointF(0, 0), new PointF(0, size),
            Color.FromArgb(79, 107, 237),
            Color.FromArgb(58, 82, 200));
        g.FillPath(shieldBrush, shieldPath);

        // 锁体
        using var lockBrush = new SolidBrush(Color.White);
        g.FillRectangle(lockBrush, 11 * k, 15 * k, 10 * k, 8 * k);

        // 锁梁
        using var pen = new Pen(Color.White, 2.2f * k);
        g.DrawArc(pen, 12.5f * k, 9.5f * k, 7 * k, 8 * k, 180, 180);
    }

    using var png = new MemoryStream();
    bmp.Save(png, ImageFormat.Png);
    return png.ToArray();
}
