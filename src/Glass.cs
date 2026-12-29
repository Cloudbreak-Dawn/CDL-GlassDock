using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using D = System.Drawing;

namespace GlassLite;

// 玻璃 = 截一次桌面底色 + 缩小模糊 + 回贴。一次成型，之后零开销。
public static class Glass
{
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr h);

    // 断开的桌面会话（RDP/远程）里 CopyFromScreen 会抛"句柄无效"，只记一次，别刷日志
    static bool captureWarned;

    public static ImageBrush Capture(double left, double top, double width, double height, double blur)
    {
        try
        {
            double dpi = 1.0;
            using (var g = D.Graphics.FromHwnd(IntPtr.Zero)) dpi = g.DpiX / 96.0;

            int w = (int)Math.Round(width * dpi), h = (int)Math.Round(height * dpi);
            if (w < 8 || h < 8) return null;

            using var shot = new D.Bitmap(w, h, D.Imaging.PixelFormat.Format32bppArgb);
            using (var g = D.Graphics.FromImage(shot))
                g.CopyFromScreen((int)Math.Round(left * dpi), (int)Math.Round(top * dpi), 0, 0,
                    new D.Size(w, h), D.CopyPixelOperation.SourceCopy);

            int sw = Math.Max(2, w / 4), sh = Math.Max(2, h / 4);
            using var small = new D.Bitmap(sw, sh, D.Imaging.PixelFormat.Format32bppArgb);
            using (var g = D.Graphics.FromImage(small))
            {
                g.InterpolationMode = D.Drawing2D.InterpolationMode.HighQualityBilinear;
                g.DrawImage(shot, 0, 0, sw, sh);
            }

            Box3(small, Math.Max(1, (int)(blur / 4.0)));

            var brush = new ImageBrush(ToSource(small)) { Stretch = Stretch.Fill };
            brush.Freeze();
            return brush;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // 桌面会话断开（远程/锁屏）时没有可截的画面，不算错误
            return null;
        }
        catch (Exception ex)
        {
            if (!captureWarned) { captureWarned = true; Prefs.Log(ex); }
            return null;
        }
    }

    // 缩小图上的三次方框模糊，够用即可
    static void Box3(D.Bitmap bmp, int r)
    {
        int w = bmp.Width, h = bmp.Height;
        var src = new D.Color[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                src[y * w + x] = bmp.GetPixel(x, y);

        var tmp = new D.Color[w * h];
        for (int pass = 0; pass < 3; pass++)
        {
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++) tmp[y * w + x] = Avg(src, w, h, x, y, r, true);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++) src[y * w + x] = Avg(tmp, w, h, x, y, r, false);
        }
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                bmp.SetPixel(x, y, src[y * w + x]);
    }

    static D.Color Avg(D.Color[] px, int w, int h, int x, int y, int r, bool horizontal)
    {
        int a = 0, rr = 0, gg = 0, bb = 0, n = 0;
        for (int k = -r; k <= r; k++)
        {
            int xx = horizontal ? x + k : x, yy = horizontal ? y : y + k;
            if (xx < 0 || xx >= w || yy < 0 || yy >= h) continue;
            var c = px[yy * w + xx];
            a += c.A; rr += c.R; gg += c.G; bb += c.B; n++;
        }
        if (n == 0) return D.Color.Transparent;
        return D.Color.FromArgb(a / n, rr / n, gg / n, bb / n);
    }

    // 图标倒影：就是同一张图压扁 + 垂直翻转 + 向下渐隐，不需要额外的渲染管线
    public static Image Mirror(ImageSource src, double size)
    {
        var img = new Image
        {
            Source = src,
            Width = size * 0.94,
            Height = Math.Max(4, size * 0.42),
            Stretch = Stretch.Fill,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(1, -1),
            Opacity = 0.5,
            IsHitTestVisible = false
        };
        var fade = new LinearGradientBrush(
            Color.FromArgb(210, 255, 255, 255), Color.FromArgb(0, 255, 255, 255),
            new Point(0, 0), new Point(0, 1));
        fade.Freeze();
        img.OpacityMask = fade;
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        return img;
    }

    static BitmapSource ToSource(D.Bitmap bmp)
    {
        IntPtr hb = bmp.GetHbitmap();
        try
        {
            var s = Imaging.CreateBitmapSourceFromHBitmap(hb, IntPtr.Zero, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            s.Freeze();
            return s;
        }
        finally { DeleteObject(hb); }
    }
}