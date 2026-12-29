using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GlassLite;

// 图标用系统自身的 shell 管线（IShellItemImageFactory），不自己画、不打包图标库
public static class Shell
{
    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int cx, cy; }

    [Flags]
    enum SIIGBF { RESIZETOFIT = 0, BIGGERSIZEOK = 1, ICONONLY = 4, THUMBNAILONLY = 8 }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, SIIGBF flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr pbc,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

    // 按"图标来源 + 序号"直接取出大图标：快捷方式自带的 IconLocation / .url 的 IconFile 往往比
    // shell 对 .lnk/.url 的合成图更好（合成图会套一圈白框，还会把图缩小）
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHDefExtractIcon(string file, int index, uint flags,
        out IntPtr large, out IntPtr small, uint size);

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

    static readonly Dictionary<string, BitmapSource> cache = new Dictionary<string, BitmapSource>(StringComparer.OrdinalIgnoreCase);
    static readonly List<string> order = new List<string>();   // cache 的插入顺序，超量时按最旧淘汰
    static readonly object gate = new object();

    // 图标请求尺寸按 8 像素对齐：滑块拖动时每差 1px 就会新开一个缓存桶，
    // 72 个图标 × 几十个尺寸 = 上百 MB。量化后相邻两档共用同一张位图。
    const int Quantum = 8;
    const int CacheCap = 260;

    public static int Q(int size) => Math.Max(Quantum, (int)(Math.Ceiling(size / (double)Quantum) * Quantum));

    // 只保留仍在使用的那几个尺寸桶（面板图标、Dock 图标），其余整批释放
    public static void Trim(params int[] keepSizes)
    {
        var keep = new HashSet<string>();
        foreach (var s in keepSizes) keep.Add(Q(s).ToString());

        lock (gate)
        {
            for (int i = order.Count - 1; i >= 0; i--)
            {
                string k = order[i];
                int bar = k.LastIndexOf('|');
                if (bar < 0) continue;
                if (keep.Contains(k.Substring(bar + 1))) continue;
                cache.Remove(k);
                order.RemoveAt(i);
            }
        }
    }

    // 丢掉某几项（快捷方式路径 / 图标来源）在所有尺寸下的缓存。
    // 用途：有的程序或脚本点一下会改自己的图标（例如切换电源模式重写快捷方式的 IconLocation），
    // 启动后重新读一次就能拿到新图。
    public static void Invalidate(params string[] keys)
    {
        lock (gate)
        {
            for (int i = order.Count - 1; i >= 0; i--)
            {
                string k = order[i];
                foreach (var key in keys)
                {
                    if (string.IsNullOrEmpty(key)) continue;
                    if (!k.StartsWith(key + "|", StringComparison.OrdinalIgnoreCase)) continue;
                    cache.Remove(k);
                    order.RemoveAt(i);
                    break;
                }
            }
        }
    }

    // 图标指纹：快捷方式文件时间 + 它声明的图标来源。
    // 像「切换电源模式」这种脚本，跑起来要一两秒才改写 IconLocation，靠指纹判断它改完没有。
    public static string Stamp(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "";
            long t = File.GetLastWriteTimeUtc(path).Ticks;
            if (TryIconSource(path, out string f, out int i)) return t + "|" + f + "|" + i;
            return t.ToString();
        }
        catch { return ""; }
    }

    static void Evict()
    {
        int half = Math.Max(1, order.Count / 2);
        for (int i = 0; i < half; i++) cache.Remove(order[i]);
        order.RemoveRange(0, half);
    }

    [System.Runtime.InteropServices.DllImport("psapi.dll")]
    static extern bool EmptyWorkingSet(IntPtr h);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentProcess();

    // 面板收起后调用：先回收托管堆，再把闲置页还给系统（任务管理器的数字会跟着降）
    public static void TrimMemory()
    {
        try
        {
            long before = System.Diagnostics.Process.GetCurrentProcess().WorkingSet64;
            GC.Collect(2, GCCollectionMode.Forced, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, true);
            EmptyWorkingSet(GetCurrentProcess());
            long after = System.Diagnostics.Process.GetCurrentProcess().WorkingSet64;
            Prefs.Log($"trim ws {before / 1048576}MB -> {after / 1048576}MB");
        }
        catch (Exception ex) { Prefs.Log(ex); }
    }

    public static BitmapSource Icon(string path, int size)
    {
        size = Q(size);
        string key = path + "|" + size;
        lock (gate) { if (cache.TryGetValue(key, out var hit)) return hit; }

        BitmapSource src = null;
        try
        {
            // 0) 直接给了图片文件（png/jpg/bmp）就当图标用
            if (IsImageFile(path)) src = LoadImage(path, size);

            // 1) 优先用快捷方式自己声明的图标（.lnk 的 IconLocation、.url 的 IconFile）
            if (src == null && TryIconSource(path, out string iconFile, out int iconIndex))
            {
                src = IsImageFile(iconFile) ? LoadImage(iconFile, size) : Extract(iconFile, iconIndex, size);
                if (src != null) Prefs.Log($"icon {Path.GetFileName(path)} <- {iconFile},{iconIndex}");
            }

            // 2) 退回 shell 管线
            if (src == null)
            {
                var iid = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");
                SHCreateItemFromParsingName(path, IntPtr.Zero, iid, out var factory);
                if (factory != null && factory.GetImage(new SIZE { cx = size, cy = size },
                        SIIGBF.ICONONLY | SIIGBF.BIGGERSIZEOK, out IntPtr hbm) == 0 && hbm != IntPtr.Zero)
                {
                    src = Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    src.Freeze();
                    DeleteObject(hbm);
                }
            }
        }
        catch (Exception ex) { Prefs.Log(ex); }

        if (src == null)
        {
            try
            {
                using var ico = System.Drawing.Icon.ExtractAssociatedIcon(path);
                if (ico != null)
                {
                    src = Imaging.CreateBitmapSourceFromHIcon(ico.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    src.Freeze();
                }
            }
            catch (Exception ex) { Prefs.Log(ex); }
        }

        src = Trim(src);
        lock (gate)
        {
            if (!cache.ContainsKey(key)) order.Add(key);
            cache[key] = src;
            if (order.Count > CacheCap) Evict();
        }
        return src;
    }

    static bool IsImageFile(string path)
    {
        string e = Path.GetExtension(path ?? "").ToLowerInvariant();
        return e == ".png" || e == ".jpg" || e == ".jpeg" || e == ".bmp" || e == ".gif";
    }

    static BitmapSource LoadImage(string file, int size)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(file);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = Math.Max(16, size);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex) { Prefs.Log(ex); return null; }
    }

    // 找出这个快捷方式真正的图标文件与序号
    static bool TryIconSource(string path, out string file, out int index)
    {
        file = null;
        index = 0;
        string ext = Path.GetExtension(path).ToLowerInvariant();

        if (ext == ".url")
        {
            try
            {
                string iconFile = null, iconIndex = null;
                foreach (var line in File.ReadAllLines(path))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim();
                    string v = line.Substring(eq + 1).Trim();
                    if (k.Equals("IconFile", StringComparison.OrdinalIgnoreCase)) iconFile = v;
                    else if (k.Equals("IconIndex", StringComparison.OrdinalIgnoreCase)) iconIndex = v;
                }
                if (!string.IsNullOrEmpty(iconFile) && File.Exists(iconFile))
                {
                    file = iconFile;
                    int.TryParse(iconIndex, out index);
                    return true;
                }
            }
            catch (Exception ex) { Prefs.Log(ex); }
            return false;
        }

        if (ext == ".lnk")
        {
            try
            {
                var t = Type.GetTypeFromProgID("WScript.Shell");
                object sh = Activator.CreateInstance(t);
                object lnk = t.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, sh, new object[] { path });
                string loc = (string)lnk.GetType().InvokeMember("IconLocation", System.Reflection.BindingFlags.GetProperty, null, lnk, null);
                string target = (string)lnk.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, lnk, null);

                if (!string.IsNullOrWhiteSpace(loc))
                {
                    loc = Environment.ExpandEnvironmentVariables(loc.Trim());
                    int comma = loc.LastIndexOf(',');
                    string f = comma > 0 ? loc.Substring(0, comma) : loc;
                    if (File.Exists(f))
                    {
                        file = f;
                        index = 0;
                        if (comma > 0) int.TryParse(loc.Substring(comma + 1).Trim(), out index);
                        return true;
                    }
                }
                if (!string.IsNullOrWhiteSpace(target) && File.Exists(target) && !target.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
                    && !target.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
                {
                    file = target;
                    index = 0;
                    return true;
                }
            }
            catch (Exception ex) { Prefs.Log(ex); }
            return false;
        }

        if (ext == ".exe" || ext == ".ico" || ext == ".dll")
        {
            if (File.Exists(path)) { file = path; index = 0; return true; }
        }
        return false;
    }

    static BitmapSource Extract(string file, int index, int size)
    {
        try
        {
            uint n = (uint)((size & 0xFFFF) | ((size & 0xFFFF) << 16));
            if (SHDefExtractIcon(file, index, 0, out IntPtr hi, out _, n) != 0 || hi == IntPtr.Zero) return null;
            try
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(hi, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            finally { DestroyIcon(hi); }
        }
        catch (Exception ex) { Prefs.Log(ex); return null; }
    }

    // 去掉四周空白：有些图标是"白底 + 中间小图"，不裁就会显得又小又带框
    static BitmapSource Trim(BitmapSource src)
    {
        if (src == null) return null;
        try
        {
            int w = src.PixelWidth, h = src.PixelHeight;
            if (w < 8 || h < 8) return src;

            var fmt = src.Format;
            if (fmt != PixelFormats.Bgra32 && fmt != PixelFormats.Pbgra32)
            {
                var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
                conv.Freeze();
                src = conv;
            }

            int stride = w * 4;
            var buf = new byte[stride * h];
            src.CopyPixels(buf, stride, 0);

            int minX = w, minY = h, maxX = -1, maxY = -1;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    if (buf[y * stride + x * 4 + 3] <= 20) continue;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
            if (maxX < 0) return src;

            int bw = maxX - minX + 1, bh = maxY - minY + 1;
            if (bw >= w * 0.94 && bh >= h * 0.94) return src;   // 本来就很满，别动

            // 裁完留一点安全边，避免贴边
            int padX = Math.Max(1, w / 40), padY = Math.Max(1, h / 40);
            int x0 = Math.Max(0, minX - padX), y0 = Math.Max(0, minY - padY);
            int x1 = Math.Min(w - 1, maxX + padX), y1 = Math.Min(h - 1, maxY + padY);

            var cropped = new CroppedBitmap(src, new Int32Rect(x0, y0, x1 - x0 + 1, y1 - y0 + 1));
            cropped.Freeze();
            return cropped;
        }
        catch (Exception ex) { Prefs.Log(ex); return src; }
    }

    // 点击语义：已运行则前台/最小化切换，未运行则启动
    public static void Toggle(string path)
    {
        try
        {
            string target = ResolveTarget(path);
            string exe = Path.GetFileNameWithoutExtension(target);
            if (!string.IsNullOrEmpty(exe))
            {
                try
                {
                    foreach (var proc in Process.GetProcessesByName(exe))
                    {
                        IntPtr h = proc.MainWindowHandle;
                        if (h == IntPtr.Zero) continue;
                        if (IsIconic(h)) { ShowWindow(h, 9); SetForegroundWindow(h); }
                        else if (GetForegroundWindow() == h) ShowWindow(h, 6);
                        else SetForegroundWindow(h);
                        return;
                    }
                }
                catch (Exception ex) { Prefs.Log(ex); }
            }
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { Prefs.Log(ex); }
    }

    static string ResolveTarget(string path)
    {
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return path;
        try
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            object sh = Activator.CreateInstance(t);
            object lnk = t.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, sh, new object[] { path });
            return (string)lnk.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, lnk, null);
        }
        catch { return path; }
    }
}

// 显示/隐藏桌面图标：桌面图标就是 Progman/WorkerW 下 SHELLDLL_DefView 里的 SysListView32，
// 直接 ShowWindow 它，等价于桌面右键「查看 → 显示桌面图标」
public static class DesktopIcons
{
    public const string Scheme = "cdl://desktop-icons";

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string win);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string win);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);

    static IntPtr View()
    {
        IntPtr def = FindWindowEx(FindWindow("Progman", null), IntPtr.Zero, "SHELLDLL_DefView", null);
        if (def == IntPtr.Zero)
        {
            // 壁纸被 WorkerW 接管时 DefView 挂在某个 WorkerW 下
            IntPtr owner = IntPtr.Zero;
            EnumWindows((h, _) =>
            {
                if (FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) { owner = h; return false; }
                return true;
            }, IntPtr.Zero);
            if (owner != IntPtr.Zero) def = FindWindowEx(owner, IntPtr.Zero, "SHELLDLL_DefView", null);
        }
        return def == IntPtr.Zero ? IntPtr.Zero : FindWindowEx(def, IntPtr.Zero, "SysListView32", "FolderView");
    }

    public static bool Visible
    {
        get { IntPtr h = View(); return h != IntPtr.Zero && IsWindowVisible(h); }
    }

    public static void Toggle()
    {
        IntPtr h = View();
        if (h == IntPtr.Zero) { Prefs.Log("deskicons: view not found"); return; }
        bool vis = IsWindowVisible(h);
        ShowWindow(h, vis ? 0 : 5);   // SW_HIDE : SW_SHOW
        Prefs.Log("deskicons " + (vis ? "hide" : "show"));
    }
}