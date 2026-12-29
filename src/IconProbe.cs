using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GlassLite;

// 自测：把 Dock / 面板用到的图标按真实取法导成 PNG，并报出 alpha 包围盒，
// 用来判断"图标偏小/有外框"是取图问题还是绘制问题。用法：CDL-GlassDock.exe --iconprobe
static class IconProbe
{
    public static void Run(Prefs p)
    {
        // 输出到程序旁边的 _verify\icons，跟着程序走，不写死本机路径
        string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "_verify", "icons");
        dir = Path.GetFullPath(dir);
        Directory.CreateDirectory(dir);

        foreach (var item in p.DockList)
        {
            try
            {
                var src = Shell.Icon(item.IconSource, 77);
                if (src == null) { Prefs.Log($"probe {item.Name}: 取不到图标"); continue; }
                var bbox = BBox(src);
                Prefs.Log($"probe {item.Name}: {src.PixelWidth}x{src.PixelHeight} " +
                          $"bbox=({bbox.X},{bbox.Y})-({bbox.X + bbox.Width - 1},{bbox.Y + bbox.Height - 1}) " +
                          $"有效 {bbox.Width}x{bbox.Height}");
                Save(src, Path.Combine(dir, Safe(item.Name) + ".png"));
            }
            catch (Exception ex) { Prefs.Log(ex); }
        }
        Prefs.Log("probe done");
    }

    static Int32Rect BBox(BitmapSource src)
    {
        int w = src.PixelWidth, h = src.PixelHeight;
        int stride = w * 4;
        var buf = new byte[stride * h];
        src.CopyPixels(buf, stride, 0);

        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                byte a = buf[y * stride + x * 4 + 3];
                if (a <= 20) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }
        if (maxX < 0) return new Int32Rect(0, 0, 0, 0);
        return new Int32Rect(minX, minY, maxX - minX + 1, maxY - minY + 1);
    }

    static void Save(BitmapSource src, string file)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using var fs = File.Create(file);
        enc.Save(fs);
    }

    static string Safe(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name;
    }
}
