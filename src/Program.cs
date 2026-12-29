using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Forms;
using Microsoft.Win32;

namespace GlassLite;

internal static class Host
{
    public static Prefs Prefs;
    public static DockWindow Dock;
    public static PanelWindow Panel;
    public static double? DebugHover;   // --hover=NN：自测放大效果用的假光标位置

    public static void TogglePanel() => Panel?.Toggle();

    public static void Reload()
    {
        Dock?.Apply();
        Panel?.Apply();
    }

    // 点完图标后盯一会儿快捷方式：很多脚本（例如「切换电源模式」）要跑一两秒才改写图标。
    // 固定延时 1.3 秒会读到旧图标，显示就跟实际状态反着来；这里轮询图标指纹，一变就清缓存重排，
    // 8 秒还没变也兜底刷一次（图标文件被原地覆盖、快捷方式时间没变的情况）。
    // 注意两边（Dock 和面板）都要重排：从面板点的，Dock 上的图标视图也要换，反之亦然。
    public static void RefreshIconSoon(string path, string iconKey)
    {
        string stamp = Shell.Stamp(path);
        int ticks = 0;
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        t.Tick += (_, __) =>
        {
            ticks++;
            bool changed = Shell.Stamp(path) != stamp;
            if (!changed && ticks < 32) return;
            t.Stop();
            Shell.Invalidate(iconKey, path);
            Reload();
        };
        t.Start();
    }

    // 面板第一次打开要 600ms+，全花在 72 个图标走 shell 管线（尺寸跟 Dock 不同，缓存不通用）。
    // 启动后先在后台线程按面板尺寸把图标烘一遍，再回 UI 线程把面板内容建好，之后打开就只是 Show()。
    public static void Prewarm()
    {
        var t = new System.Threading.Thread(() =>
        {
            try
            {
                int size = (int)Math.Round(Prefs.PanelIconSize * 1.6);
                // 拷一份再遍历：预热是后台线程，用户这时加/删快捷方式会改 Prefs.Apps，直接 foreach 会抛「集合已修改」
                foreach (var a in new List<Item>(Prefs.Apps)) Shell.Icon(a.Path, size);
            }
            catch (Exception ex) { Prefs.Log(ex); }

            try
            {
                var d = Panel?.Dispatcher;
                if (d != null) d.BeginInvoke(new Action(() => { try { Panel.Apply(); } catch (Exception ex) { Prefs.Log(ex); } }),
                    System.Windows.Threading.DispatcherPriority.Background);
            }
            catch (Exception ex) { Prefs.Log(ex); }
        })
        { IsBackground = true };
        t.SetApartmentState(System.Threading.ApartmentState.STA);
        t.Start();
    }
}

internal static class AutoStart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "CDL-GlassDock";
    const string WatchdogValue = "CDL-GlassDock-Watchdog";

    public static bool Enabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                return key?.GetValue(ValueName) != null;
            }
            catch { return false; }
        }
    }

    public static void Set(bool on)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (key == null) return;
            string exe = "\"" + Assembly.GetExecutingAssembly().Location + "\"";
            if (on)
            {
                key.SetValue(ValueName, exe + " --startup");
                key.SetValue(WatchdogValue, exe + " --watchdog");   // 自启就带守护，被杀会自动回来
            }
            else
            {
                key.DeleteValue(ValueName, false);
                key.DeleteValue(WatchdogValue, false);
            }
        }
        catch (Exception ex) { Prefs.Log(ex); }
    }
}

internal static class Program
{
    static Mutex mutex;
    static NotifyIcon tray;

    [STAThread]
    static void Main(string[] args)
    {
        // 守护进程：主程序被关掉（崩溃/任务管理器结束）就把它拉起来
        if (Array.IndexOf(args, "--watchdog") >= 0) { RunWatchdog(); return; }

        mutex = new Mutex(true, "CDL-GlassDock.SingleInstance", out bool created);
        if (!created) return;

        // 正常启动说明是用户要它跑：清掉"主动退出"标记，守护进程才会继续管
        try { if (File.Exists(StopFlag)) File.Delete(StopFlag); } catch { }

        // 默认走 WPF 软件渲染：这套界面是两层分层窗口（Dock + 面板），本来就由软件合成，
        // 走 D3D 反而要多映射一百多 MB 显卡驱动模块。设 CDL_GPU=1 可切回硬件渲染。
        if (Environment.GetEnvironmentVariable("CDL_GPU") != "1" &&
            Environment.GetEnvironmentVariable("CDL_SOFT_RENDER") != "0")
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        var prefs = Prefs.Load();
        if (prefs.Apps.Count == 0)
        {
            prefs.ImportDesktop();
            prefs.Save();
        }
        Host.Prefs = prefs;

        if (Array.IndexOf(args, "--iconprobe") >= 0) { IconProbe.Run(prefs); return; }

        double hoverX = double.NaN;
        foreach (var arg in args)
            if (arg.StartsWith("--hover=") && double.TryParse(arg.Substring(8), out double hx)) hoverX = hx;
        if (!double.IsNaN(hoverX)) Host.DebugHover = hoverX;

        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        Host.Dock = new DockWindow(prefs);
        Host.Panel = new PanelWindow(prefs);
        Host.Dock.Show();

        if (Array.IndexOf(args, "--panel") >= 0) Host.Panel.Toggle();
        if (Array.IndexOf(args, "--settings") >= 0) Host.Panel.OpenSettings();
        foreach (var arg in args)
            if (arg.StartsWith("--group="))
            {
                if (!Host.Panel.IsVisible) Host.Panel.Toggle();
                Host.Panel.SetGroup(arg.Substring(8));
            }

        if (Array.IndexOf(args, "--no-warm") < 0) Host.Prewarm();

        // 自测：模拟拖入（--dockadd=<路径>，追加到末尾）与右键移除（--dockremove=<路径>）
        foreach (var arg in args)
        {
            if (arg.StartsWith("--dockadd=")) Host.Dock.AddToDock(new[] { arg.Substring(10) }, double.MaxValue);
            if (arg.StartsWith("--dockremove="))
            {
                var hit = Host.Dock == null ? null : new[] { arg.Substring(13) };
                if (hit != null) { var t = typeof(DockWindow).GetMethod("RemoveFromDock", BindingFlags.NonPublic | BindingFlags.Instance); t.Invoke(Host.Dock, new object[] { hit[0] }); }
            }
            // 自测：面板加入/移除快捷方式
            if (arg.StartsWith("--paneladd=")) Host.Panel.AddToPanel(new[] { arg.Substring(11) });
            if (arg.StartsWith("--panelremove=")) Host.Panel.RemoveFromPanel(arg.Substring(14));
        }

        foreach (var arg in args)
            if (arg.StartsWith("--panel-after=") && int.TryParse(arg.Substring(14), out int delayMs) && delayMs > 0)
                System.Threading.Tasks.Task.Delay(delayMs).ContinueWith(_ =>
                    Host.Panel.Dispatcher.BeginInvoke(new Action(() => Host.Panel.Toggle())));

        tray = new NotifyIcon { Text = "CDL-GlassDock（右键：面板/透明/自启/退出）", Visible = true, Icon = AppIcon() };
        tray.ContextMenuStrip = BuildMenu(app, prefs);
        tray.DoubleClick += (_, __) => Host.TogglePanel();

        EnsureWatchdog();

        try { app.Run(); }
        catch (Exception ex) { Prefs.Log(ex); }

        tray.Visible = false;
        tray.Dispose();
    }

    static Icon AppIcon()
    {
        try { return Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location); }
        catch { return SystemIcons.Application; }
    }

    // ---- 守护进程 ----
    // 一个不带界面的同名进程，每 2 秒看一眼主程序还在不在；不在就拉起来。
    // 托盘里"退出"会先写 stop.flag，守护进程看到标记就自己退场，不会把主程序又拉回来。
    static string StopFlag => Path.Combine(Prefs.Dir, "stop.flag");

    // 守护进程刻意不碰 Prefs/WPF 类型：不加载界面程序集，常驻内存少一半
    static string WdLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CDL-GlassDock", "session.log");

    static void WdLog(string msg)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(WdLogPath));
            File.AppendAllText(WdLogPath, DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss ") + msg + Environment.NewLine);
        }
        catch { }
    }

    static void RunWatchdog()
    {
        using var guard = new Mutex(true, "CDL-GlassDock.Watchdog", out bool first);
        if (!first) return;

        WdLog("watchdog start");
        string exe = Assembly.GetExecutingAssembly().Location;
        string dir = Path.GetDirectoryName(exe);
        string stopFlag = Path.Combine(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CDL-GlassDock"), "stop.flag");
        int self = Process.GetCurrentProcess().Id;
        int attempts = 0;

        while (true)
        {
            Thread.Sleep(2000);
            try
            {
                if (File.Exists(stopFlag))
                {
                    File.Delete(stopFlag);
                    WdLog("watchdog stop（用户主动退出）");
                    return;
                }

                bool alive = false;
                foreach (var proc in Process.GetProcessesByName("CDL-GlassDock"))
                {
                    try { if (proc.Id != self) alive = true; }
                    finally { proc.Dispose(); }
                }

                if (alive) { attempts = 0; continue; }

                WdLog("watchdog restart");
                Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = dir, UseShellExecute = true });

                // 连续拉不起来时逐步放慢，避免疯狂重启刷屏
                attempts++;
                Thread.Sleep(Math.Min(30000, 3000 * attempts));
            }
            catch (Exception ex) { WdLog("watchdog error: " + ex.Message); }
        }
    }

    // 主程序启动时确认守护进程在跑（自己被杀掉后才有东西把它拉起来）
    static void EnsureWatchdog()
    {
        try
        {
            if (Mutex.TryOpenExisting("CDL-GlassDock.Watchdog", out var m)) { m.Dispose(); return; }
        }
        catch (Exception ex) { Prefs.Log(ex); }

        try
        {
            string exe = Assembly.GetExecutingAssembly().Location;
            Process.Start(new ProcessStartInfo(exe, "--watchdog")
            {
                WorkingDirectory = Path.GetDirectoryName(exe),
                UseShellExecute = true
            });
        }
        catch (Exception ex) { Prefs.Log(ex); }
    }

    // 托盘"退出"：先留标记，守护进程就知道这是主动退出，不再重启
    static void Stop()
    {
        try { File.WriteAllText(StopFlag, DateTime.Now.ToString("s")); }
        catch (Exception ex) { Prefs.Log(ex); }
    }

    static ContextMenuStrip BuildMenu(System.Windows.Application app, Prefs prefs)
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("大面板", null, (_, __) => Host.TogglePanel());
        menu.Items.Add("设置…", null, (_, __) => Host.Panel?.OpenSettings());
        menu.Items.Add("面板回到中央", null, (_, __) => { prefs.PanelLeft = -1; prefs.PanelTop = -1; Change(() => { }); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Dock 更透", null, (_, __) => Change(() => prefs.DockClear = Math.Min(100, prefs.DockClear + 8)));
        menu.Items.Add("Dock 更实", null, (_, __) => Change(() => prefs.DockClear = Math.Max(0, prefs.DockClear - 8)));
        menu.Items.Add("面板更透", null, (_, __) => Change(() => prefs.PanelClear = Math.Min(100, prefs.PanelClear + 8)));
        menu.Items.Add("面板更实", null, (_, __) => Change(() => prefs.PanelClear = Math.Max(0, prefs.PanelClear - 8)));
        menu.Items.Add("图标变大", null, (_, __) => Change(() => prefs.IconSize = Math.Min(72, prefs.IconSize + 4)));
        menu.Items.Add("图标变小", null, (_, __) => Change(() => prefs.IconSize = Math.Max(28, prefs.IconSize - 4)));
        menu.Items.Add(new ToolStripSeparator());
        var auto = new ToolStripMenuItem("开机自启") { CheckOnClick = true, Checked = AutoStart.Enabled };
        auto.Click += (_, __) => AutoStart.Set(auto.Checked);
        menu.Items.Add(auto);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (_, __) => { Stop(); app.Shutdown(); });
        return menu;
    }

    static void Change(Action mutate)
    {
        mutate();
        Host.Prefs.Save();
        Host.Reload();
    }
}
