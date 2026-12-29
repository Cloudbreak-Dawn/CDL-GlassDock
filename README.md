# CDL-GlassDock

自用的极简桌面启动台：**一条 Dock + 一块大面板**，解决"常用程序散在桌面/开始菜单"这一件事，别的都不做。

| 指标 | 值 |
|---|---|
| 代码 | 约 1900 行 / 9 个源文件 |
| 发布 | 单个 exe，约 71 KB |
| 内存 | 101–124 MB |
| 依赖 | 无第三方库（只需系统自带 .NET Framework 4.8） |
| 窗口 | 2 个（Dock / 大面板） |
| 设计取向 | 能用系统 API 就不自己写：图标走 shell 管线、桌面图标开关就是 `ShowWindow`、玻璃是截屏模糊 |

## 文件

```
<项目目录>\
├─ src\
│  ├─ CDL-GlassDock.csproj   net48 / WPF，输出 CDL-GlassDock.exe
│  ├─ Program.cs            入口、单实例、托盘菜单、开机自启、--panel/--settings/--hover 自测口
│  ├─ Dock.cs               Dock 栏：悬停放大（帧驱动指数平滑）、倒影、拖入/右键移除、置底
│  ├─ Panel.cs             大面板：图标网格、分类、滚轮翻页、**设置页**
│  ├─ Shell.cs              图标（系统 IShellItemImageFactory）、启动/前台/最小化切换、桌面图标开关
│  ├─ Glass.cs              玻璃（截一次桌面底色 → 缩小 → 三次方框模糊）+ 图标倒影
│  ├─ IconProbe.cs          --iconprobe 自测：导出真实取到的图标与 alpha 包围盒
│  └─ Prefs.cs              配置读写（%LOCALAPPDATA%\CDL-GlassDock\layout.json）
├─ app\                     运行目录（icons\ 放自绘图标；exe 由脚本生成，不进版本库）
├─ assets\                  自绘图标源文件
├─ tools\                   推送脚本（git push 被重置时走 REST API）
├─ build-and-deploy.ps1     一键编译 + 替换 + 重启
└─ README.md
```

把整个目录放在任意位置都能跑，脚本里的路径都是相对工程目录算的（`$PSScriptRoot`）。

## 用法

- **点 Dock 图标**：没运行就启动；已运行则切到前台，再点最小化
- **鼠标划过 Dock**：附近图标放大；判定用真实光标坐标 + 6px 宽容区，不用 MouseEnter/Leave，所以贴边、放大后鼠标落到窗口外都不会闪
- **Dock 上的「桌面图标」按钮**（显示器小图标，紧贴启动台右侧）：一点隐藏桌面图标，再点恢复；等价于桌面右键「查看 → 显示桌面图标」（直接 `ShowWindow` 掉 Progman/WorkerW 下的 `SHELLDLL_DefView\SysListView32`），配置里是 `"Path": "cdl://desktop-icons"`
- **Dock 永远置底**：Dock 窗口不置顶、不抢激活（`WS_EX_NOACTIVATE`），并在 `WM_WINDOWPOSCHANGING` 里把自己按到「桌面窗口之上、所有应用之下」，任何应用窗口都会盖住它，不遮挡内容
- **拖入 Dock**：从资源管理器把快捷方式 / `.exe` / 文件夹拖到 Dock 上，松手就插进落点位置（按图标中心判断），自动存进配置；图标之间的缝隙也能接住（分层窗口默认按像素 alpha 穿透，这里铺了一层 alpha=1 的透明底板）
- **右键 Dock 图标**：弹出「从 Dock 移除」，菜单弹在图标上方不挡图标；只影响 Dock，不动大面板里的条目
- **Dock 最左侧的 ▦**：打开大面板（也可双击托盘图标）
- **大面板顶部标签**：`全部` / `办公` / `游戏` / `未分组`，点一下就筛，面板跟着收缩或展开（只有一个分类有内容时标签自动省略）
- **打开时显示哪个分类**：设置里「打开时显示」点一个胶囊（如 `游戏`），以后每次打开面板直接落在那一页；默认 `全部`
- **设置里的实时预览**：拖动「图标大小 / 面板宽度 / 面板高度」时，设置页中间的缩略图立刻按新参数重排，下方标出真实尺寸、列 × 行、一页容量与页数；点「完成」把真面板按这个尺寸重排（宽高就是窗口实际大小，不是上限）
- **图标排布**：从面板左上角开始，按列往右、满了换行；多出来的空位留在右下，不居中
- **图标来源**：优先用快捷方式自己声明的图标（`.lnk` 的 `IconLocation`、`.url` 的 `IconFile`），其次 shell 管线，最后取不到才用首字兜底；取回的图会自动裁掉四周空白，所以 32px 小图、白底网页图标不会显得又小又带框
- **`cdl://` 自定义动作**：Dock 条目 `Path` 写 `cdl://desktop-icons` 即变成开关类按钮，图标仍可用 `Icon` 指定 PNG
- **手动指定某个图标**：配置里给条目加 `"Icon": "D:\\CDL-GlassDock\\app\\icons\\aula.png"`（支持 `.ico/.exe/.dll/.png/.jpg`），比 Path 优先
- **拖动面板空白处**：移动大面板，松手即记住位置（点图标/标签/齿轮不会拖）；托盘右键「面板回到中央」可复位
- **面板里加 / 删快捷方式**：
  - **加**：点右上角齿轮左边的 `+`，在文件框里选 `.lnk / .exe / .url / .bat / .cmd`（可多选，默认从桌面开始找），松手就进**当前分类**（在 `全部` 页时进 `未分组`），加完自动翻到它所在的那一页。面板里已有的路径不会重复加
  - **删**：鼠标悬停图标，右上角出现小 `✕`，点它只从面板移除（不会启动程序），立即重排
  - 只动面板（`Apps`），不动 Dock（`DockItems`）
  - 面板失焦就收起，所以从资源管理器拖文件进面板走不通（一拖面板就没了），入口放在 `+` 按钮；文件选择框弹出时面板会暂停自动收起，选完面板还在原处
- **大面板右上角 ⚙**：打开设置（托盘右键「设置…」同一入口）
- **设置里能调**：
  - 大面板：不透明度、显示倒影
  - Dock：不透明度、图标大小（28–80）、图标间距（0–24）、显示倒影
  - 两组完全独立，互不影响；拖动即时生效并自动保存
  - **不透明度是"透明度"**：拉到 100% 就只剩图标，面板底板、1px 外框、Dock 玻璃全部去掉；拉到 0 是完全实心
- **面板里滚轮 / 方向键**：翻页；`Esc` 或点外面：关闭（在设置页按 `Esc` 回到图标）
- **右键托盘图标**：大面板 / 设置… / 各自更透更实 / 图标变大变小 / 开机自启 / 退出
- **点了会换图标的程序（如「切换电源模式」）**：点完会盯住该快捷方式的图标指纹（文件时间 + 声明的图标路径），脚本改完 `IconLocation` 就立刻清缓存并重排，Dock 和面板一起换；最多盯 8 秒，超时也兜底刷一次。不用重启程序，也不会出现"图标颜色跟实际模式反着"。之所以是轮询而不是固定延时：脚本跑完要一两秒，读早了拿到的是旧图标
- **常驻守护**：程序启动时会带一个同名的 `--watchdog` 进程，每 2 秒检查主程序在不在，被任务管理器结束或崩溃后会自动拉起（约 2~5 秒）。托盘「退出」会先写 `stop.flag`，守护进程看到就一起退场，不会把窗口又弹回来；它的内存约 26 MB（同样是 .NET Framework 的固定开销）

## 配置

`%LOCALAPPDATA%\CDL-GlassDock\layout.json`，替换程序不会丢：

| 字段 | 含义 | 现值（迁自旧版） |
|---|---|---|
| `Apps` | 大面板应用列表与顺序，每项含 `Group`（分类，空=未分组） | 72 个 |
| `Groups` | 分类顺序（不含「全部」） | 办公, 游戏 |
| `PanelDefaultGroup` | 打开面板时默认显示的分类（空 = 全部） | 空 |
| `DockItems` | Dock 项目与顺序（为空则用 `Apps`） | 12 项 + 启动台 |
| `IconSize` / `Gap` | Dock 图标大小 / 间距（设置里可调） | 48 / 8 |
| `Zoom` | Dock 悬停放大倍数 | 1.4 |
| `DockRadius` | Dock 圆角 | 28 |
| `DockReflect` | Dock 图标倒影 | 开 |
| `DockClear` | Dock 透明度 0–100（**100 = 只剩图标，底板和玻璃全去掉**） | 45 |
| `DockLeft` | Dock 左坐标（`-1` 居中） | -1 |
| `PanelIconSize` / `PanelGap` | 面板图标大小 / 间距（图标大小设置里可调） | 40 / 5 |
| `PanelReflect` | 面板图标倒影 | 关 |
| `PanelClear` | 面板透明度 0–100（100 = 只剩图标，连外框都不要；与 `DockClear` 无任何关联） | 28 |
| `PanelWidth` / `PanelHeight` | 面板实际尺寸（设置里可调，窗口就是这个大小） | 860 / 560 |
| `PanelLeft` / `PanelTop` | 面板拖动后的位置（`-1` = 居中） | -1 / -1 |
| `Topmost` | 大面板是否置顶（Dock 恒为置底，不受此字段影响） | 是 |

## 设计约束

- 完全独立：源码、配置（`%LOCALAPPDATA%\CDL-GlassDock\`）、运行目录、开机自启项各管各的，不读任何外部程序的配置或组件
- 单 exe：不打包资源、不落地 DLL，删掉目录即可卸载
- Dock 恒置底、不抢焦点，任何应用窗口都能盖住它

## 内存与渲染

WPF 应用在任务管理器里看到的数字，大头是**映射进来的模块**而不是自己的数据。本程序启动后常驻约 84 MB，其中显卡驱动（`nvgpucomp64` + `nvd3dumx`）与 .NET/WPF 的 NGEN 镜像占了一大半。

做了三件事把占用压住：

- **默认软件渲染**：Dock 和面板本来就是两层分层窗口，合成走软件路径，走 D3D 只是白映射一百多 MB 驱动模块。想切回硬件渲染设环境变量 `CDL_GPU=1` 再启动
- **图标缓存量化 + 上限**：缓存键是「路径|尺寸」，尺寸按 8 像素对齐，最多留 260 条，面板重排后只保留当前面板/Dock 用到的两个尺寸桶。否则拖动「图标大小」滑块，每差 1 像素就会多缓存 72 张位图
- **收起后归还内存**：面板收起 8 秒后强制一次 GC 并调用 `EmptyWorkingSet`，闲置时任务管理器里只剩几 MB，再打开时按需换回

日志里 `trim ws 94MB -> 1MB` 这行就是回收动作，`icon ` 开头的是图标来源解析记录。

## 改完怎么生效

```powershell
cd <项目目录>
.\build-and-deploy.ps1        # 编译 + 停进程 + 替换 + 启动 + 校验
```

只编译：`dotnet build src\CDL-GlassDock.csproj -c Release`
产物：`src\bin\Release\net48\CDL-GlassDock.exe`

环境：.NET SDK 10（`LangVersion 14`），net48 目标由 `Microsoft.NETFramework.ReferenceAssemblies` 提供，不需要 VS。程序本身只依赖系统自带的 .NET Framework，不需要装任何运行时。

## 卸载

```powershell
Get-Process CDL-GlassDock | Stop-Process -Force
Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'CDL-GlassDock'
Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'CDL-GlassDock-Watchdog'
```

先结束两个进程（主程序 + `--watchdog`）再删注册表项；只结束主程序的话守护进程会把它拉回来。托盘「退出」是最省事的关法。

配置在 `%LOCALAPPDATA%\CDL-GlassDock\`，删不删都不影响别的东西。

## 有意的取舍

| 砍掉的 | 为什么 |
|---|---|
| 搜索框 | 72 个图标一页多就翻完了，全盘搜索要 IO 和上千行 |
| 独立设置窗口 | 收进面板内部的一层视图；顺带从结构上消灭"设置点不开"这个 bug |
| 控制中心 / 音量亮度 | 键盘系统键更快 |
| 灵动岛 / 组件 / 分组 / 壁纸引擎 | 不用 |
| 全局热键 | 用 Dock 上的 ▦ 代替，省掉 `RegisterHotKey` 与冲突处理 |
| 窗口预览、系统右键菜单 | 暂时不做，需要再加 |（拖入 / 右键移除已做）

**已知限制**：玻璃底色是"窗口显示那一刻截的桌面"，之后不跟着实时变；换壁纸后重启程序即可。面板盖在别的窗口上时用的是半透明底色而不是截屏玻璃（截屏只会拍到死图）。Dock 居中于主显示器。倒影不是真实光线反射，就是同一张图压扁+翻转+渐隐。

## 自测入口

```
CDL-GlassDock.exe --panel          启动即打开大面板
CDL-GlassDock.exe --settings       启动即打开面板的设置页
CDL-GlassDock.exe --group=游戏     启动即打开面板并切到「游戏」分类
CDL-GlassDock.exe --panel-after=4000  启动 4 秒后再开面板（模拟用户冷启动后第一次点开）
CDL-GlassDock.exe --no-warm        关闭后台图标预热，用于对比首次打开耗时
CDL-GlassDock.exe --hover=560      把假光标钉在 Dock 的 x=560 处，用于验证放大曲线
CDL-GlassDock.exe --dockadd=<路径>   模拟拖入：把该路径追加到 Dock 末尾（验证加条目+存盘）
CDL-GlassDock.exe --dockremove=<路径> 模拟右键移除：从 Dock 删掉该路径
CDL-GlassDock.exe --paneladd=<路径>   模拟面板「+」：把该路径加进当前分类（验证加条目+存盘）
CDL-GlassDock.exe --panelremove=<路径> 模拟面板悬停 ✕：从面板删掉该路径

首次打开慢的原因与修法（实测）：面板图标尺寸 64px 和 Dock 的 77px 不共用缓存，
72 个图标全走一遍 shell 管线要 617ms，全压在 UI 线程上。现在启动后由后台 STA 线程
先把面板尺寸的图标烘一遍，再回 UI 线程把面板内容建好，第一次点开只剩 `show=58ms`。
日志里 `panel.open` / `panel.apply` 两行就是这两个数字。
```





