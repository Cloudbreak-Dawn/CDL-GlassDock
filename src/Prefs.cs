using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace GlassLite;

[DataContract]
public sealed class Item
{
    [DataMember] public string Path;
    [DataMember] public string Name;
    [DataMember] public string Group;   // 空 = 未分组
    [DataMember] public string Icon;    // 可选：单独指定图标来源（.ico/.exe/.dll），空则按 Path 取

    public string IconSource => string.IsNullOrEmpty(Icon) ? Path : Icon;
}

[DataContract]
public sealed class Prefs
{
    [DataMember] public List<Item> Apps = new List<Item>();        // 大面板
    [DataMember] public List<Item> DockItems = new List<Item>();   // Dock（为空则用 Apps）
    [DataMember] public string PanelDefaultGroup = "";             // 打开面板时默认显示的分类，"" = 全部
    [DataMember] public List<string> Groups = new List<string>();  // 分类顺序（不含"全部"）

    [DataMember] public double IconSize = 48;        // Dock 图标（旧配置 48）
    [DataMember] public double Gap = 8;              // Dock 间距（旧配置 Spacing 8）
    [DataMember] public double Zoom = 1.4;           // 悬停放大（旧配置 1.4）
    [DataMember] public double DockRadius = 28;      // Dock 圆角（旧配置 28）
    [DataMember] public bool DockReflect = true;     // Dock 图标倒影（旧配置 Reflections true）
    [DataMember] public double DockClear = 45;       // 0-100 Dock 透明度：100 = 只见图标
    [DataMember] public double DockLeft = -1;        // >=0 用绝对左坐标，否则居中

    [DataMember] public double PanelIconSize = 40;   // 面板图标（旧配置 BoardIconSize 40）
    [DataMember] public double PanelGap = 5;         // 面板间距（旧配置 BoardIconGap 5）
    [DataMember] public bool PanelReflect = false;   // 面板图标倒影
    [DataMember] public double PanelClear = 28;      // 0-100 面板透明度：100 = 只见图标
    [DataMember] public double PanelWidth = 860;
    [DataMember] public double PanelHeight = 560;
    [DataMember] public double PanelLeft = -1;       // >=0 用拖动后的坐标，否则居中
    [DataMember] public double PanelTop = -1;

    [DataMember] public bool Topmost = true;

    public List<Item> DockList =>
        DockItems != null && DockItems.Count > 0 ? DockItems : Apps;

    public static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CDL-GlassDock");

    static string File_ => Path.Combine(Dir, "layout.json");

    public static Prefs Load()
    {
        try
        {
            if (File.Exists(File_))
            {
                using var s = System.IO.File.OpenRead(File_);
                if (new DataContractJsonSerializer(typeof(Prefs)).ReadObject(s) is Prefs p) return p;
            }
        }
        catch (Exception ex) { Log(ex); }
        return new Prefs();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            using var s = System.IO.File.Create(File_);
            new DataContractJsonSerializer(typeof(Prefs)).WriteObject(s, this);
        }
        catch (Exception ex) { Log(ex); }
    }

    // 首次启动：桌面快捷方式直接当作应用列表，不写扫描器
    public void ImportDesktop()
    {
        var dirs = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
        };
        foreach (var dir in dirs.Where(Directory.Exists))
            foreach (var f in Directory.GetFiles(dir, "*.lnk"))
            {
                var name = Path.GetFileNameWithoutExtension(f);
                if (Apps.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
                Apps.Add(new Item { Path = f, Name = name });
            }
    }

    public static void Log(Exception ex) => Log(ex.ToString());

    public static void Log(string msg)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            System.IO.File.AppendAllText(Path.Combine(Dir, "session.log"),
                DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss ") + msg + Environment.NewLine);
        }
        catch { }
    }
}
