using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace GlassLite;

public sealed class DockWindow : Window
{
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT pt);
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

    // 置底用：Dock 永远不抢激活、永远压在普通窗口下面，不遮任何应用界面
    [StructLayout(LayoutKind.Sequential)]
    struct WINDOWPOS { public IntPtr hwnd, insertAfter; public int x, y, cx, cy; public int flags; }
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, int flags);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string win);
    [DllImport("user32.dll")] static extern IntPtr GetShellWindow();

    const int GWL_EXSTYLE = -20;
    const int WS_EX_NOACTIVATE = 0x08000000;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WM_WINDOWPOSCHANGING = 0x0046;
    const int SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010;
    const int SWP_NOZORDER = 0x0004;
    static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
    sealed class Tile
    {
        public string Path;
        public Border Host;
        public ScaleTransform Scale;
        public double Cur = 1, Target = 1, Center, Base;
    }

    const double Pad = 8;

    readonly Prefs p;
    readonly Grid root = new Grid();
    readonly Border glass = new Border();
    readonly Border tint = new Border();
    readonly Canvas canvas = new Canvas();
    // 分层窗口默认按像素 alpha 做命中测试：完全透明的间隙会漏给桌面，
    // 导致「拖到图标之间的缝里拖不进来 / 右键漏到桌面」。这里铺一层 alpha=1 的透明底板兜住整个 Dock 条。
    readonly Border hitLayer = new Border
    {
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Bottom
    };
    readonly List<Tile> tiles = new List<Tile>();

    bool animating;
    ImageBrush cachedGlass;
    double cachedForH = -1;

    // 桌面会话断开时截不到画面（例如锁屏/远程刚登录），隔几秒补一次，不重启也能恢复玻璃
    readonly System.Windows.Threading.DispatcherTimer glassTimer =
        new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
    int glassTries;

    // 只用光标坐标驱动放大：不依赖 MouseEnter/MouseLeave，避免鼠标在窗口边缘来回触发导致闪烁
    readonly System.Windows.Threading.DispatcherTimer cursorTimer =
        new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };

    double ReflH => p.DockReflect ? p.IconSize * 0.42 : 0;
    double BarH => p.IconSize + ReflH + 2 * Pad;

    public DockWindow(Prefs prefs)
    {
        p = prefs;
        Title = "CDL-GlassDock";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = false;   // 永远置底：不盖任何应用界面（面板那边仍按配置置顶）

        // 不抢激活 + 拒绝被提到前面：插到桌面窗口之上、所有应用窗口之下
        SourceInitialized += (_, __) =>
        {
            IntPtr h = new WindowInteropHelper(this).Handle;
            SetWindowLong(h, GWL_EXSTYLE, GetWindowLong(h, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
            HwndSource.FromHwnd(h)?.AddHook(DockProc);
            SendToBottom();
        };
        UseLayoutRounding = true;

        glass.HorizontalAlignment = HorizontalAlignment.Center;
        glass.VerticalAlignment = VerticalAlignment.Bottom;

        tint.HorizontalAlignment = HorizontalAlignment.Center;
        tint.VerticalAlignment = VerticalAlignment.Bottom;
        tint.IsHitTestVisible = false;

        root.Background = Brushes.Transparent;
        root.Children.Add(glass);
        root.Children.Add(tint);
        root.Children.Add(hitLayer);
        root.Children.Add(canvas);
        Content = root;

        Loaded += (_, __) =>
        {
            Apply();
            Dispatcher.BeginInvoke(new Action(Paint), System.Windows.Threading.DispatcherPriority.Loaded);
            if (Host.DebugHover != null) Animate();
            cursorTimer.Start();
        };
        MouseDown += (_, e) => { if (e.ChangedButton == MouseButton.Middle) Hide(); };

        // 从资源管理器拖快捷方式/程序/文件夹进来即可加入 Dock
        AllowDrop = true;
        DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        Drop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                AddToDock(files, e.GetPosition(canvas).X);
            e.Handled = true;
        };

        cursorTimer.Tick += (_, __) =>
        {
            if (CursorX(out double cx)) { _ = cx; Animate(); }
        };

        glassTimer.Tick += (_, __) =>
        {
            if (++glassTries > 40) glassTimer.Stop();
            Paint();
        };
    }

    public void Apply()
    {
        Build();
        Place();
        Paint();
    }

    // 桌面窗口（Progman / shell 窗口）：Dock 固定插在它上面一档，任何应用窗口都在它之上
    static IntPtr DesktopHandle()
    {
        IntPtr shell = GetShellWindow();
        if (shell != IntPtr.Zero) return shell;
        IntPtr prog = FindWindow("Progman", null);
        return prog != IntPtr.Zero ? prog : HWND_BOTTOM;
    }

    void SendToBottom() =>
        SetWindowPos(new WindowInteropHelper(this).Handle, DesktopHandle(), 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

    IntPtr DockProc(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == WM_WINDOWPOSCHANGING && l != IntPtr.Zero)
        {
            var wp = (WINDOWPOS)Marshal.PtrToStructure(l, typeof(WINDOWPOS));
            wp.insertAfter = DesktopHandle();   // 谁想把它提上来都按回去
            wp.flags &= ~SWP_NOZORDER;
            Marshal.StructureToPtr(wp, l, false);
        }
        return IntPtr.Zero;
    }

    void Build()
    {
        tiles.Clear();
        canvas.Children.Clear();

        double size = p.IconSize;
        var apps = p.DockList;
        int n = apps.Count + 1;   // 首位是启动台

        double baseW = n * size + (n - 1) * p.Gap + 2 * Pad;
        Width = baseW + size * (p.Zoom - 1) + 16;
        Height = BarH + size * (p.Zoom - 1) + 8;

        var radius = new CornerRadius(p.DockRadius);
        glass.CornerRadius = radius;
        tint.CornerRadius = radius;
        glass.Width = baseW;
        glass.Height = BarH;
        tint.Width = baseW;
        tint.Height = BarH;
        hitLayer.Width = baseW;
        hitLayer.Height = BarH;
        hitLayer.CornerRadius = radius;
        canvas.Width = Width;
        canvas.Height = Height;

        tiles.Add(MakeTile(null, "启动台", size));
        foreach (var app in apps) tiles.Add(MakeTile(app.Path, app.Name, size, app.IconSource));
        Layout();
    }

    Tile MakeTile(string path, string name, double size, string iconSource = null)
    {
        var box = new Canvas { Width = size, Height = size, ClipToBounds = false };
        bool placed = false;

        if (path != null)
        {
            var src = Shell.Icon(iconSource ?? path, (int)Math.Round(size * 1.6));
            if (src != null)
            {
                var image = new Image { Source = src, Width = size, Height = size, Stretch = Stretch.Uniform };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                box.Children.Add(image);

                if (p.DockReflect)
                {
                    var mirror = Glass.Mirror(src, size);
                    Canvas.SetLeft(mirror, (size - mirror.Width) / 2);
                    Canvas.SetTop(mirror, size + 1);
                    box.Children.Add(mirror);
                }
                placed = true;
            }
        }

        if (!placed)
        {
            // 启动台方块，或图标取不到时的首字兜底
            var glyph = new TextBlock
            {
                Text = path == null ? "\u25A6" : (string.IsNullOrEmpty(name) ? "?" : name.Substring(0, 1)),
                FontSize = size * (path == null ? 0.55 : 0.5),
                // 启动台 ▦ 略灰一点，不跟图标抢眼（亮度 -15%）
                Foreground = new SolidColorBrush(Color.FromArgb(235, 217, 217, 217)),
                Width = size,
                Height = size,
                TextAlignment = TextAlignment.Center
            };
            box.Children.Add(glyph);
        }

        var host = new Border
        {
            Width = size,
            Height = size,
            Background = Brushes.Transparent,
            Child = box,
            RenderTransformOrigin = new Point(0.5, 1)
        };
        var scale = new ScaleTransform(1, 1);
        host.RenderTransform = scale;
        host.MouseLeftButtonUp += (_, __) =>
        {
            if (path == null) Host.TogglePanel();
            else if (path == DesktopIcons.Scheme) DesktopIcons.Toggle();
            else
            {
                Shell.Toggle(path);
                Host.RefreshIconSoon(path, iconSource ?? path);   // 点了会换图标的程序，回头再读一次
            }
        };
        if (path != null)
        {
            host.MouseRightButtonUp += (_, e) =>
            {
                e.Handled = true;
                var menu = new ContextMenu { Placement = PlacementMode.MousePoint, FontSize = 12 };
                // 菜单弹在光标上方，别盖住图标行
                menu.Opened += (_, __) => menu.VerticalOffset = -(menu.ActualHeight + 12);
                var remove = new MenuItem { Header = "从 Dock 移除" };
                remove.Click += (_, __) => RemoveFromDock(path);
                menu.Items.Add(remove);
                menu.IsOpen = true;
            };
        }

        canvas.Children.Add(host);
        return new Tile { Path = path, Host = host, Scale = scale };
    }

    // Dock 用的是独立列表（DockItems）；原来为空时是直接借用 Apps
    List<Item> DockListForEdit()
    {
        if (p.DockItems == null) p.DockItems = new List<Item>();
        if (p.DockItems.Count == 0 && p.Apps.Count > 0)
            foreach (var a in p.Apps)
                p.DockItems.Add(new Item { Path = a.Path, Name = a.Name, Group = a.Group, Icon = a.Icon });
        return p.DockItems;
    }

    // x = 落点在 canvas 内的坐标，按图标中心判断插入位置（0 号是启动台，不参与）
    public void AddToDock(IEnumerable<string> files, double x)
    {
        var list = DockListForEdit();
        int at = 1;
        for (int i = 1; i < tiles.Count; i++) if (x > tiles[i].Center) at = i + 1;

        foreach (var f in files)
        {
            if (string.IsNullOrWhiteSpace(f) || !(File.Exists(f) || Directory.Exists(f))) continue;
            if (list.Any(d => string.Equals(d.Path, f, StringComparison.OrdinalIgnoreCase))) continue;

            string name = Directory.Exists(f)
                ? Path.GetFileName(f.TrimEnd('\\', '/'))
                : Path.GetFileNameWithoutExtension(f);
            if (string.IsNullOrEmpty(name)) name = f;

            list.Insert(Math.Min(Math.Max(at - 1, 0), list.Count), new Item { Path = f, Name = name });
            at++;
            Prefs.Log("dock add " + f);
        }

        p.Save();
        Apply();
    }

    void RemoveFromDock(string path)
    {
        var list = DockListForEdit();
        list.RemoveAll(d => string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase));
        Prefs.Log("dock remove " + path);
        p.Save();
        Apply();
    }

    void Layout()
    {
        double size = p.IconSize;

        // 命中判定一律用「没放大时」的基准中心，避免放大→中心漂移→再放大的反馈抖动
        double baseTotal = tiles.Count * size + (tiles.Count - 1) * p.Gap;
        double bx = (Width - baseTotal) / 2;
        foreach (var t in tiles) { t.Base = bx + size / 2; bx += size + p.Gap; }

        double total = (tiles.Count - 1) * p.Gap;
        foreach (var t in tiles) total += size * t.Cur;

        double x = (Width - total) / 2;
        double bottom = Height - Pad - ReflH;

        foreach (var t in tiles)
        {
            double w = size * t.Cur;
            Canvas.SetLeft(t.Host, x + (w - size) / 2);
            Canvas.SetTop(t.Host, bottom - size);
            t.Scale.ScaleX = t.Scale.ScaleY = t.Cur;
            t.Center = x + w / 2;
            x += w + p.Gap;
        }
    }

    void Animate()
    {
        if (animating) return;
        animating = true;
        CompositionTarget.Rendering += Frame;
    }

    void Frame(object sender, EventArgs e)
    {
        UpdateTargets();
        bool settled = true;
        foreach (var t in tiles)
        {
            t.Cur += (t.Target - t.Cur) * 0.3;
            if (Math.Abs(t.Target - t.Cur) > 0.003) settled = false;
            else t.Cur = t.Target;
        }
        Layout();
        if (settled)
        {
            animating = false;
            CompositionTarget.Rendering -= Frame;
        }
    }

    void UpdateTargets()
    {
        if (!CursorX(out double mx))
        {
            foreach (var t in tiles) t.Target = 1;
            return;
        }
        double radius = p.IconSize * 1.8;
        foreach (var t in tiles)
        {
            double f = Math.Max(0, 1 - Math.Abs(mx - t.Base) / radius);
            f = f * f * (3 - 2 * f);
            t.Target = 1 + (p.Zoom - 1) * f;
        }
    }

    // 是否在 Dock 上：用真实光标坐标判断，命中区比可见窗口放宽 6px，
    // 不依赖 MouseEnter/MouseLeave（图标放大后鼠标可能落到窗口外，一进一出会闪）
    bool CursorX(out double x)
    {
        x = 0;
        if (Host.DebugHover is double hx) { x = hx; return true; }
        if (!GetCursorPos(out POINT pt)) return false;

        Point local;
        try { local = PointFromScreen(new Point(pt.X, pt.Y)); }
        catch { return false; }

        if (local.X < -6 || local.X > Width + 6 || local.Y < -6 || local.Y > Height + 6) return false;
        x = local.X;
        return true;
    }

    void Place()
    {
        Rect wa = SystemParameters.WorkArea;
        Left = p.DockLeft >= 0 ? wa.Left + p.DockLeft : wa.Left + (wa.Width - Width) / 2;
        Top = wa.Bottom - Height - 4;
    }

    void Paint()
    {
        bool bare = p.DockClear >= 99.5;   // 100% = 只有图标，没有任何底板

        if (bare)
        {
            glass.Visibility = Visibility.Collapsed;
            tint.Visibility = Visibility.Collapsed;
            if (glassTimer.IsEnabled) glassTimer.Stop();
            return;
        }

        glass.Visibility = Visibility.Visible;
        tint.Visibility = Visibility.Visible;

        if (glass.Width > 0 && glass.Height > 0 && (cachedGlass == null || Math.Abs(cachedForH - glass.Height) > 0.5))
        {
            cachedGlass = Glass.Capture(Left + (Width - glass.Width) / 2, Top + Height - glass.Height,
                glass.Width, glass.Height, 20);
            cachedForH = glass.Height;
        }

        if (cachedGlass != null)
        {
            glass.Background = cachedGlass;
            if (glassTimer.IsEnabled) glassTimer.Stop();
        }
        else if (glassTries <= 40 && !glassTimer.IsEnabled) glassTimer.Start();

        byte a = (byte)(255 * (100 - p.DockClear) / 100);
        tint.Background = new SolidColorBrush(Color.FromArgb(a, 18, 20, 26));
    }
}
