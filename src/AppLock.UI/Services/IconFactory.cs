using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;

namespace AppLock.UI.Services;

/// <summary>
/// 运行时生成托盘图标（盾牌 + 锁），避免依赖外部 ico 资源文件。
/// </summary>
public static class IconFactory
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    /// <summary>生成托盘图标。</summary>
    public static Icon CreateTrayIcon()
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            // 盾牌轮廓
            using var shieldPath = new GraphicsPath();
            shieldPath.AddLines(new[]
            {
                new PointF(16, 2),
                new PointF(28, 7),
                new PointF(28, 16),
                new PointF(16, 30),
                new PointF(4, 16),
                new PointF(4, 7)
            });
            shieldPath.CloseFigure();

            using var shieldBrush = new LinearGradientBrush(
                new Point(0, 0), new Point(0, 32),
                Color.FromArgb(79, 107, 237),
                Color.FromArgb(58, 82, 200));
            g.FillPath(shieldBrush, shieldPath);

            // 锁体
            using var lockBrush = new SolidBrush(Color.White);
            g.FillRectangle(lockBrush, 11, 15, 10, 8);

            // 锁梁
            using var pen = new Pen(Color.White, 2.2f);
            g.DrawArc(pen, 12.5f, 9.5f, 7, 8, 180, 180);
        }

        IntPtr hIcon = bitmap.GetHicon();
        try
        {
            // 克隆后释放原始句柄，避免句柄泄漏
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    /// <summary>从 exe 提取图标；失败返回 null。</summary>
    public static Icon? ExtractAppIcon(string exePath)
    {
        try
        {
            if (!File.Exists(exePath)) return null;
            return Icon.ExtractAssociatedIcon(exePath);
        }
        catch
        {
            return null;
        }
    }
}
