using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace GlassLite;

public sealed class PanelWindow : Window
{
    readonly Prefs p;
    readonly Grid root = new Grid();
    readonly Border surface = new Border();
    readonly StackPanel chips = new StackPanel { Orientation = Orientation.Horizontal };
    readonly UniformGrid grid = new UniformGrid();
    readonly Border gear = new Border();
    readonly StackPanel settings = new StackPanel();
    readonly WrapPanel defaultRow = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
    readonly Canvas preview = new Canvas { Width = 348, Height = 150, Margin = new Thickness(0, 10, 0, 0) };
    readonly TextBlock previewText = new TextBlock
    {
        FontSize = 11,
        Foreground = new SolidColorBrush(Color.FromArgb(160, 255, 255, 255)),
        Margin = new Thickness(0, 4, 0, 0)
    };

    const double ChipH = 24;
    const double ChipBand = ChipH + 10;

    int page;
    bool isSettings;
    bool built;             // 面板内容是否已建好（启动时预热建一次，之后打开只 Show）
    string groupKey = "";   // "" = 全部
    Item pendingFocus;      // 刚加进来的一项：重排时翻到它所在的那一页
    bool suppressHide;      // 文件选择框弹着的时候别因为失焦把面板收起来
    System.Windows.Threading.DispatcherTimer idleTrim;   // 收起后延时回收内存

    double CellW => p.PanelIconSize + 18 + p.PanelGap;
    double CellH => p.PanelIconSize + (p.PanelReflect ? p.PanelIconSize * 0.42 : 0) + 22 + p.PanelGap;

    public PanelWindow(Prefs prefs)
    {
        p = prefs;
        groupKey = p.PanelDefaultGroup ?? "";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        Topmost = p.Topmost;

        // 面板是盖在别的窗口上的，截屏玻璃只会拍到那一刻的死图；半透明底色 + 细边反而干净
        surface.CornerRadius = new CornerRadius(22);
        surface.BorderThickness = new Thickness(1);
        surface.BorderBrush = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255));

        chips.HorizontalAlignment = HorizontalAlignment.Left;
        chips.VerticalAlignment = VerticalAlignment.Top;
        chips.Margin = new Thickness(28, 22, 104, 0);

        grid.Margin = new Thickness(30, 24 + ChipBand, 30, 30);

        gear.Width = 26;
        gear.Height = 26;
        gear.CornerRadius = new CornerRadius(13);
        gear.Background = Brushes.Transparent;
        gear.HorizontalAlignment = HorizontalAlignment.Right;
        gear.VerticalAlignment = VerticalAlignment.Top;
        gear.Margin = new Thickness(0, 16, 14, 0);
        gear.Tag = "chip";   // 齿轮也属于"可点"，不触发拖动
        gear.Child = new TextBlock
        {
            Text = "\u2699",
            FontFamily = new FontFamily("Segoe UI Symbol"),
            FontSize = 14,
            Foreground = new SolidColorBrush(Color.FromArgb(190, 255, 255, 255)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        gear.MouseEnter += (_, __) => gear.Background = new SolidColorBrush(Color.FromArgb(32, 255, 255, 255));
        gear.MouseLeave += (_, __) => gear.Background = Brushes.Transparent;
        gear.MouseLeftButtonUp += (_, __) => ShowSettings(true);

        // 齿轮左边的「+」：选快捷方式/程序加进面板（文件选择框会抢焦点，靠 suppressHide 兜住不收面板）
        var add = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(13),
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 16, 48, 0),
            Tag = "chip",
            ToolTip = "添加快捷方式到当前分类",
            Cursor = Cursors.Hand,
            Child = new TextBlock
            {
                Text = "+",
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = 17,
                Foreground = new SolidColorBrush(Color.FromArgb(190, 255, 255, 255)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -2, 0, 0)
            }
        };
        add.MouseEnter += (_, __) => add.Background = new SolidColorBrush(Color.FromArgb(32, 255, 255, 255));
        add.MouseLeave += (_, __) => add.Background = Brushes.Transparent;
        add.MouseLeftButtonUp += (_, __) => PickAdd();

        BuildSettings();
        settings.Visibility = Visibility.Collapsed;

        root.Children.Add(surface);
        root.Children.Add(chips);
        root.Children.Add(grid);
        root.Children.Add(add);
        root.Children.Add(gear);
        root.Children.Add(settings);
        Content = root;

        // 资源管理器里把快捷方式/程序拖进面板也能加（落到当前分类）
        AllowDrop = true;
        DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        Drop += (_, e) =>
        {
            if (!isSettings && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0) AddToPanel(files);
            e.Handled = true;
        };

        // 拖空白处移动面板，松手就记住位置（点图标/标签/滑块不算拖动）
        root.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (isSettings) return;
            if (Clickable(e.OriginalSource as DependencyObject)) return;
            try { DragMove(); } catch { return; }
            p.PanelLeft = Left;
            p.PanelTop = Top;
            p.Save();
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                if (isSettings) ShowSettings(false); else Hide();
                e.Handled = true;
            }
            else if (isSettings) return;
            else if (e.Key == Key.Right || e.Key == Key.Down || e.Key == Key.PageDown) { Flip(1); e.Handled = true; }
            else if (e.Key == Key.Left || e.Key == Key.Up || e.Key == Key.PageUp) { Flip(-1); e.Handled = true; }
        };
        MouseWheel += (_, e) => { if (!isSettings) Flip(e.Delta < 0 ? 1 : -1); };
        Deactivated += (_, __) => { if (IsVisible && !suppressHide) { Hide(); ShowSettings(false); } };

        // 收起 8 秒后（确认不会再立刻打开）回收堆并把闲置页还给系统
        IsVisibleChanged += (_, __) =>
        {
            if (idleTrim != null) { idleTrim.Stop(); idleTrim = null; }
            if (IsVisible) return;
            idleTrim = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            idleTrim.Tick += (s, e) =>
            {
                idleTrim.Stop();
                idleTrim = null;
                Shell.TrimMemory();
            };
            idleTrim.Start();
        };
    }

    public void Toggle()
    {
        if (IsVisible) { Hide(); ShowSettings(false); return; }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        string want = p.PanelDefaultGroup ?? "";
        if (!built || groupKey != want)
        {
            groupKey = want;
            page = 0;
            Apply();
        }
        long tApply = sw.ElapsedMilliseconds;
        Show();
        long tShow = sw.ElapsedMilliseconds;
        Activate();
        Prefs.Log($"panel.open apply={tApply}ms show={tShow - tApply}ms total={sw.ElapsedMilliseconds}ms");
    }

    public void OpenSettings()
    {
        if (!IsVisible) { Apply(); Show(); }
        Activate();
        ShowSettings(true);
    }

    // 点到这些元素上就别拖窗口
    static bool Clickable(DependencyObject d)
    {
        while (d != null)
        {
            if (d is Border b && b.Tag is string t && (t == "tile" || t == "chip")) return true;
            if (d is Slider || d is System.Windows.Controls.Primitives.ButtonBase || d is CheckBox) return true;
            try { d = VisualTreeHelper.GetParent(d); } catch { return false; }
        }
        return false;
    }

    // 自测用：直接切到某个分类
    public void SetGroup(string g)
    {
        groupKey = g ?? "";
        page = 0;
        if (IsVisible) Apply();
    }

    // ---------- 分类（全部 / 办公 / 游戏 …，数据来自配置里的 Group） ----------

    static string GroupOf(Item i) => string.IsNullOrEmpty(i.Group) ? "未分组" : i.Group;

    List<Item> Visible() => string.IsNullOrEmpty(groupKey)
        ? p.Apps
        : p.Apps.Where(i => GroupOf(i) == groupKey).ToList();

    List<string> GroupOrder()
    {
        var counts = p.Apps.Where(a => !string.IsNullOrEmpty(a.Group))
            .GroupBy(a => a.Group)
            .ToDictionary(g => g.Key, g => g.Count());
        var order = new List<string>();
        foreach (var g in (p.Groups ?? new List<string>()).Where(g => !string.IsNullOrWhiteSpace(g)))
            if (counts.ContainsKey(g) && !order.Contains(g)) order.Add(g);
        foreach (var g in counts.Keys)
            if (!order.Contains(g)) order.Add(g);
        return order;
    }

    void BuildChips()
    {
        chips.Children.Clear();
        chips.Children.Add(Chip("全部", ""));
        foreach (var g in GroupOrder()) chips.Children.Add(Chip(g, g));
        if (p.Apps.Any(a => string.IsNullOrEmpty(a.Group))) chips.Children.Add(Chip("未分组", "未分组"));
    }

    FrameworkElement Chip(string label, string key)
    {
        bool on = groupKey == key;
        bool bare = p.PanelClear >= 99.5;   // 100% = 连标签的胶囊底也不画
        var pill = new Border
        {
            Height = ChipH,
            CornerRadius = new CornerRadius(ChipH / 2),
            Padding = new Thickness(bare ? 6 : 12, 0, bare ? 6 : 12, 0),
            Margin = new Thickness(0, 0, bare ? 12 : 7, 0),
            Background = bare ? Brushes.Transparent
                              : on ? new SolidColorBrush(Color.FromArgb(64, 255, 255, 255)) : Brushes.Transparent,
            BorderThickness = new Thickness(bare ? 0 : 1),
            BorderBrush = on ? new SolidColorBrush(Color.FromArgb(0, 255, 255, 255))
                             : new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)),
            Child = new TextBlock
            {
                Text = label,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = on && bare ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = on ? Brushes.White : new SolidColorBrush(Color.FromArgb((byte)(bare ? 200 : 170), 255, 255, 255))
            },
            Cursor = Cursors.Hand,
            Tag = "chip"
        };
        if (!bare)
        {
            pill.MouseEnter += (_, __) => { if (!on) pill.Background = new SolidColorBrush(Color.FromArgb(22, 255, 255, 255)); };
            pill.MouseLeave += (_, __) => { if (!on) pill.Background = Brushes.Transparent; };
        }
        pill.MouseLeftButtonUp += (_, __) =>
        {
            if (groupKey == key) return;
            groupKey = key;
            page = 0;
            Apply();
        };
        return pill;
    }

    public void Apply()
    {
        if (isSettings) { Repaint(); return; }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        BuildChips();
        var list = Visible();

        // 宽/高就是面板实际的尺寸（不再按图标数收缩），格子由 UniformGrid 撑满
        Rect wa = SystemParameters.WorkArea;
        double wantW = Math.Min(p.PanelWidth, Math.Max(320, wa.Width - 40));
        double wantH = Math.Min(p.PanelHeight, Math.Max(220, wa.Height - 60));

        int cols = Math.Max(1, (int)((wantW - 60) / CellW));
        int rowsCap = Math.Max(1, (int)((wantH - 60 - ChipBand) / CellH));
        // 窗口用你设的尺寸；网格只占用得到的行数，格子拉伸填满，图标居中
        int rows = Math.Max(1, Math.Min(rowsCap, (int)Math.Ceiling(Math.Max(1, list.Count) / (double)cols)));

        chips.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double chipsW = chips.DesiredSize.Width;

        Width = Math.Max(wantW, chipsW + 100);
        Height = Math.Max(wantH, ChipBand + 60 + CellH);
        grid.Columns = cols;
        grid.Rows = rows;
        // 图标按自身大小排布、整块居中：面板尺寸变化时图标不变形，只是外框变大变小
        grid.Width = cols * CellW;
        grid.Height = rows * CellH;
        grid.HorizontalAlignment = HorizontalAlignment.Left;
        grid.VerticalAlignment = VerticalAlignment.Top;

        Place();
        long tSize = sw.ElapsedMilliseconds;
        // 刚加进来的那一项：翻到它所在的那一页，让用户马上看到
        if (pendingFocus != null)
        {
            int idx = list.FindIndex(x => ReferenceEquals(x, pendingFocus));
            if (idx >= 0) page = idx / Math.Max(1, cols * rows);
            pendingFocus = null;
        }
        Rebuild(cols, rows);
        // 滑块改过图标尺寸后，把不再使用的尺寸桶整批丢掉（否则每个尺寸都留一份 72 张位图）
        Shell.Trim((int)Math.Round(p.PanelIconSize * 1.6), (int)Math.Round(p.IconSize * 1.6));
        long tRebuild = sw.ElapsedMilliseconds;
        Repaint();
        built = true;

        Prefs.Log($"panel.apply {Width}x{Height} cols={cols} rows={rows} n={list.Count} | pw={p.PanelWidth} ph={p.PanelHeight} icon={p.PanelIconSize} size={tSize}ms tiles={tRebuild - tSize}ms total={sw.ElapsedMilliseconds}ms");
    }

    void Repaint()
    {
        // 不透明度 = 透明度：100 → 只剩图标，连外框都不要；设置页兜底压到几乎实心
        double clear = isSettings ? Math.Min(p.PanelClear, 4) : p.PanelClear;
        double solid = (100 - clear) / 100.0;
        if (solid <= 0.005)
        {
            surface.Background = Brushes.Transparent;
            surface.BorderThickness = new Thickness(0);
            return;
        }
        surface.Background = new SolidColorBrush(Color.FromArgb((byte)(255 * solid), 18, 20, 26));
        surface.BorderThickness = new Thickness(1);
        surface.BorderBrush = new SolidColorBrush(Color.FromArgb((byte)(30 * Math.Max(0.35, solid)), 255, 255, 255));
    }

    void Place()
    {
        Rect wa = SystemParameters.WorkArea;
        double left = p.PanelLeft >= 0 ? p.PanelLeft : wa.Left + (wa.Width - Width) / 2;
        double top = p.PanelTop >= 0 ? p.PanelTop : wa.Top + (wa.Height - Height) / 2;

        // 记住的位置可能因为分辨率/缩放变化跑到屏幕外，夹回工作区
        left = Math.Min(Math.Max(left, wa.Left), Math.Max(wa.Left, wa.Right - Width));
        top = Math.Min(Math.Max(top, wa.Top), Math.Max(wa.Top, wa.Bottom - Height));

        Left = left;
        Top = top;
    }

    void Rebuild(int cols, int rows)
    {
        var list = Visible();
        int per = Math.Max(1, cols * rows);
        int pages = Math.Max(1, (int)Math.Ceiling(list.Count / (double)per));
        page = Math.Min(Math.Max(0, page), pages - 1);

        grid.Children.Clear();
        for (int i = page * per; i < Math.Min(list.Count, (page + 1) * per); i++)
            grid.Children.Add(Tile(list[i], p.PanelIconSize));
    }

    FrameworkElement Tile(Item item, double size)
    {
        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var src = Shell.Icon(item.IconSource, (int)Math.Round(size * 1.6));

        // 图标框：固定 size×size，右上角挂一个悬停才出现的 ✕（从面板移除）
        var box = new Grid { Width = size, Height = size };
        if (src != null)
        {
            var image = new Image { Source = src, Width = size, Height = size, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            box.Children.Add(image);
        }
        var del = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Color.FromArgb(215, 26, 28, 36)),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -6, -6, 0),
            Visibility = Visibility.Collapsed,
            Cursor = Cursors.Hand,
            Tag = "tile",
            ToolTip = "从面板移除",
            Child = new TextBlock
            {
                Text = "\u2715",
                FontFamily = new FontFamily("Segoe UI Symbol"),
                FontSize = 9,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        del.MouseEnter += (_, __) => del.Background = new SolidColorBrush(Color.FromArgb(245, 205, 60, 60));
        del.MouseLeave += (_, __) => del.Background = new SolidColorBrush(Color.FromArgb(215, 26, 28, 36));
        del.MouseLeftButtonUp += (_, e) => { e.Handled = true; RemoveFromPanel(item); };
        box.Children.Add(del);
        stack.Children.Add(box);

        if (src != null && p.PanelReflect)
        {
            var mirror = Glass.Mirror(src, size);
            mirror.HorizontalAlignment = HorizontalAlignment.Center;
            stack.Children.Add(mirror);
        }

        stack.Children.Add(new TextBlock
        {
            Text = item.Name,
            FontSize = 10.5,
            Margin = new Thickness(0, 3, 0, 0),
            Height = 15,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = new SolidColorBrush(Color.FromArgb(225, 255, 255, 255))
        });

        var host = new Border
        {
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(4),
            Child = stack,
            ToolTip = item.Name,
            Tag = "tile"
        };
        host.MouseEnter += (_, __) =>
        {
            host.Background = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255));
            del.Visibility = Visibility.Visible;
        };
        host.MouseLeave += (_, __) =>
        {
            host.Background = Brushes.Transparent;
            del.Visibility = Visibility.Collapsed;
        };
        host.MouseLeftButtonUp += (_, __) =>
        {
            Hide();
            Shell.Toggle(item.Path);
            // 点了会换图标的程序：盯到快捷方式图标真改了就清缓存重排，下次打开就是新图标
            Host.RefreshIconSoon(item.Path, item.Icon ?? item.Path);
        };
        return host;
    }

    // ---------- 加入 / 移除快捷方式 ----------

    // 「+」按钮：开文件选择框挑快捷方式或程序（多选），默认从桌面开始找
    void PickAdd()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "添加到面板",
            Multiselect = true,
            Filter = "快捷方式、程序|*.lnk;*.exe;*.url;*.bat;*.cmd|所有文件|*.*"
        };
        try
        {
            string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (Directory.Exists(desk)) dlg.InitialDirectory = desk;
        }
        catch { }

        suppressHide = true;
        bool? ok = null;
        try { ok = dlg.ShowDialog(this); }
        catch (Exception ex) { Prefs.Log(ex); }
        finally { suppressHide = false; }

        if (ok == true && dlg.FileNames.Length > 0) AddToPanel(dlg.FileNames);
        if (IsVisible) { try { Activate(); } catch { } }
    }

    // 新条目归到当前分类（「全部」下就归未分组），已在面板里的路径跳过
    public void AddToPanel(IEnumerable<string> files)
    {
        if (files == null) return;
        string grp = groupKey == "未分组" ? "" : groupKey;
        Item last = null;
        foreach (var f in files)
        {
            if (string.IsNullOrWhiteSpace(f) || !(File.Exists(f) || Directory.Exists(f))) continue;
            if (p.Apps.Any(a => string.Equals(a.Path, f, StringComparison.OrdinalIgnoreCase))) continue;

            string name = Directory.Exists(f)
                ? Path.GetFileName(f.TrimEnd('\\', '/'))
                : Path.GetFileNameWithoutExtension(f);
            if (string.IsNullOrEmpty(name)) name = f;

            last = new Item { Path = f, Name = name, Group = string.IsNullOrEmpty(grp) ? "" : grp };
            p.Apps.Add(last);
            Prefs.Log("panel add " + f);
        }
        if (last == null) return;
        pendingFocus = last;
        p.Save();
        Apply();
    }

    public void RemoveFromPanel(Item item)
    {
        if (item == null || p.Apps == null) return;
        if (p.Apps.RemoveAll(x => ReferenceEquals(x, item)) == 0) return;
        Prefs.Log("panel remove " + item.Path);
        p.Save();
        Apply();
    }

    // 自测用：按路径移除
    public void RemoveFromPanel(string path)
    {
        if (string.IsNullOrEmpty(path) || p.Apps == null) return;
        var hit = p.Apps.FirstOrDefault(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
        if (hit != null) RemoveFromPanel(hit);
    }

    void Flip(int direction)
    {
        int per = Math.Max(1, grid.Columns * grid.Rows);
        int pages = Math.Max(1, (int)Math.Ceiling(Visible().Count / (double)per));
        if (pages <= 1) return;
        page = (page + direction + pages) % pages;
        Rebuild(grid.Columns, grid.Rows);
    }

    // ---------- 设置页（住在面板里，不再另开窗口，所以不存在"点了看不见"） ----------

    void BuildSettings()
    {
        settings.Orientation = Orientation.Vertical;
        settings.Margin = new Thickness(26, 20, 26, 20);
        settings.VerticalAlignment = VerticalAlignment.Top;

        settings.Children.Add(new TextBlock
        {
            Text = "外观设置",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 0, 4)
        });

        settings.Children.Add(new TextBlock
        {
            Text = "不透明度拉到 100% 就只剩图标，底板和外框全部去掉",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)),
            Margin = new Thickness(0, 2, 0, 0)
        });

        Header("大面板");
        settings.Children.Add(SliderRow("不透明度", 0, 100, p.PanelClear, v => { p.PanelClear = v; Repaint(); Save(); }));
        settings.Children.Add(SliderRow("图标大小", 24, 72, p.PanelIconSize, v => { p.PanelIconSize = v; Save(); DrawPreview(); }));
        settings.Children.Add(SliderRow("面板宽度", 640, 1600, p.PanelWidth, v => { p.PanelWidth = v; Save(); DrawPreview(); }));
        settings.Children.Add(SliderRow("面板高度", 400, 1000, p.PanelHeight, v => { p.PanelHeight = v; Save(); DrawPreview(); }));
        settings.Children.Add(CheckRow("显示倒影", p.PanelReflect, v => { p.PanelReflect = v; Save(); DrawPreview(); }));
        settings.Children.Add(preview);
        settings.Children.Add(previewText);
        DrawPreview();
        settings.Children.Add(new TextBlock
        {
            Text = "宽度/高度就是面板的实际大小，图标越大一页放得越少；点「完成」立即按此尺寸重排",
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)),
            Margin = new Thickness(0, 6, 0, 0)
        });
        settings.Children.Add(new TextBlock
        {
            Text = "打开时显示",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromArgb(230, 255, 255, 255)),
            Margin = new Thickness(0, 10, 0, 0)
        });
        settings.Children.Add(defaultRow);
        BuildDefaultRow();

        Header("Dock");
        settings.Children.Add(SliderRow("不透明度", 0, 100, p.DockClear, v => { p.DockClear = v; Save(); Host.Reload(); }));
        settings.Children.Add(SliderRow("图标大小", 28, 80, p.IconSize, v => { p.IconSize = v; Save(); Host.Reload(); }));
        settings.Children.Add(SliderRow("图标间距", 0, 24, p.Gap, v => { p.Gap = v; Save(); Host.Reload(); }));
        settings.Children.Add(CheckRow("显示倒影", p.DockReflect, v => { p.DockReflect = v; Save(); Host.Reload(); }));

        var done = new Border
        {
            Margin = new Thickness(0, 16, 0, 0),
            Padding = new Thickness(14, 7, 14, 7),
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(38, 255, 255, 255)),
            HorizontalAlignment = HorizontalAlignment.Right,
            Child = new TextBlock { Text = "完成", FontSize = 12, Foreground = Brushes.White }
        };
        done.MouseLeftButtonUp += (_, __) => ShowSettings(false);
        settings.Children.Add(done);
    }

    void Header(string text) => settings.Children.Add(new TextBlock
    {
        Text = text,
        FontSize = 11,
        Foreground = new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)),
        Margin = new Thickness(0, 16, 0, 2)
    });

    // 「打开时显示」的小胶囊：全部 / 各分类 / 未分组
    void BuildDefaultRow()
    {
        defaultRow.Children.Clear();
        var keys = new List<string> { "" };
        keys.AddRange(GroupOrder());
        if (p.Apps.Any(a => string.IsNullOrEmpty(a.Group))) keys.Add("未分组");

        string current = p.PanelDefaultGroup ?? "";
        foreach (var key in keys)
        {
            bool on = current == key;
            var pill = new Border
            {
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(10, 0, 10, 0),
                Margin = new Thickness(0, 0, 6, 4),
                Background = on ? new SolidColorBrush(Color.FromArgb(64, 255, 255, 255)) : Brushes.Transparent,
                BorderThickness = new Thickness(1),
                BorderBrush = on ? new SolidColorBrush(Color.FromArgb(0, 255, 255, 255))
                                 : new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)),
                Cursor = Cursors.Hand,
                Tag = "chip",
                Child = new TextBlock
                {
                    Text = key == "" ? "全部" : key,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = on ? Brushes.White : new SolidColorBrush(Color.FromArgb(180, 255, 255, 255))
                }
            };
            var captured = key;
            pill.MouseLeftButtonUp += (_, __) =>
            {
                p.PanelDefaultGroup = captured;
                Save();
                BuildDefaultRow();
            };
            defaultRow.Children.Add(pill);
        }
    }

    void Save()
    {
        p.Save();
    }

    // 设置里的大面板实时预览：按当前分类的图标数 + 图标大小 + 宽高上限，画出真实列数/行数
    void DrawPreview()
    {
        preview.Children.Clear();
        string key = p.PanelDefaultGroup ?? "";
        int n = key == "" ? p.Apps.Count
            : key == "未分组" ? p.Apps.Count(a => string.IsNullOrEmpty(a.Group))
            : p.Apps.Count(a => a.Group == key);
        if (n == 0) n = p.Apps.Count;

        double size = p.PanelIconSize;
        double cellW = size + 18 + p.PanelGap;
        double cellH = size + (p.PanelReflect ? size * 0.42 : 0) + 22 + p.PanelGap;

        // 与 Apply() 完全一致：宽/高就是面板实际大小，格子撑满
        Rect wa = SystemParameters.WorkArea;
        double w = Math.Min(p.PanelWidth, Math.Max(320, wa.Width - 40));
        double h = Math.Min(p.PanelHeight, Math.Max(220, wa.Height - 60));
        int cols = Math.Max(1, (int)((w - 60) / cellW));
        int rowsCap = Math.Max(1, (int)((h - 60 - 34) / cellH));
        int rows = Math.Max(1, Math.Min(rowsCap, (int)Math.Ceiling(n / (double)cols)));
        int cap = cols * rows;
        int pages = Math.Max(1, (int)Math.Ceiling(n / (double)cap));

        double sc = Math.Min((preview.Width - 10) / Math.Max(w, 320), (preview.Height - 10) / Math.Max(h, 120));
        double dw = w * sc, dh = h * sc;
        double ox = (preview.Width - dw) / 2, oy = (preview.Height - dh) / 2;

        var frame = new System.Windows.Shapes.Rectangle
        {
            Width = dw,
            Height = dh,
            RadiusX = 6,
            RadiusY = 6,
            Stroke = new SolidColorBrush(Color.FromArgb(110, 255, 255, 255)),
            StrokeThickness = 1,
            Fill = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255))
        };
        Canvas.SetLeft(frame, ox);
        Canvas.SetTop(frame, oy);
        preview.Children.Add(frame);

        var band = new System.Windows.Shapes.Rectangle
        {
            Width = Math.Max(2, dw - 16 * sc * 2),
            Height = Math.Max(2, 8),
            RadiusX = 4,
            RadiusY = 4,
            Fill = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255))
        };
        Canvas.SetLeft(band, ox + 16 * sc);
        Canvas.SetTop(band, oy + 12 * sc);
        preview.Children.Add(band);

        // 图标块从左上角开始排，格距就是图标大小 + 留白 + 间距
        double s = Math.Min(size, Math.Min(cellW, cellH) * 0.72) * sc;
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (r * cols + c >= Math.Min(n, cap)) break;
                var cell = new System.Windows.Shapes.Rectangle
                {
                    Width = Math.Max(1.5, s),
                    Height = Math.Max(1.5, s),
                    RadiusX = 2,
                    RadiusY = 2,
                    Fill = new SolidColorBrush(Color.FromArgb(150, 255, 255, 255))
                };
                Canvas.SetLeft(cell, ox + (30 + c * cellW + (cellW - size) / 2) * sc + (size * sc - s) / 2);
                Canvas.SetTop(cell, oy + (34 + 24 + r * cellH + (cellH - size) / 2) * sc + (size * sc - s) / 2);
                preview.Children.Add(cell);
            }
        }

        previewText.Text = $"{Math.Round(w)} × {Math.Round(h)} · {cols} 列 × {rows} 行 · 一页 {cap} 个 · 共 {pages} 页";
    }

    FrameworkElement SliderRow(string label, double min, double max, double value, Action<double> apply)
    {
        var row = new Grid { Margin = new Thickness(0, 6, 0, 0), Height = 24 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });

        var text = new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromArgb(230, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center
        };
        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            Value = Math.Max(min, Math.Min(max, value)),
            VerticalAlignment = VerticalAlignment.Center,
            IsSnapToTickEnabled = true,
            TickFrequency = 1
        };
        var number = new TextBlock
        {
            Text = ((int)slider.Value).ToString(),
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)),
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };

        slider.ValueChanged += (_, e) =>
        {
            number.Text = ((int)e.NewValue).ToString();
            Prefs.Log($"setting {label}={(int)e.NewValue}");
            apply(e.NewValue);
        };

        Grid.SetColumn(slider, 1);
        Grid.SetColumn(number, 2);
        row.Children.Add(text);
        row.Children.Add(slider);
        row.Children.Add(number);
        return row;
    }

    FrameworkElement CheckRow(string label, bool value, Action<bool> apply)
    {
        var box = new CheckBox
        {
            Content = label,
            IsChecked = value,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromArgb(230, 255, 255, 255)),
            Margin = new Thickness(0, 10, 0, 0),
            Height = 20
        };
        box.Checked += (_, __) => apply(true);
        box.Unchecked += (_, __) => apply(false);
        return box;
    }

    void ShowSettings(bool on)
    {
        isSettings = on;
        settings.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        grid.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        chips.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        gear.Visibility = on ? Visibility.Collapsed : Visibility.Visible;

        if (on)
        {
            Width = 400;
            settings.Measure(new Size(348, double.PositiveInfinity));
            Height = Math.Max(200, settings.DesiredSize.Height + 38);
            Place();
            Repaint();
        }
        else
        {
            groupKey = p.PanelDefaultGroup ?? "";
            page = 0;
            Apply();
        }
    }
}