# 方寸 (Fangcun)

> 方寸之间，图标各安其位；一栏之内，窗口各归其位。

把桌面上的两类东西分别收起来：**围栏**收图标，**栖窗**收窗口，**抽屉**展底栏，**快收**添收藏。

-   **围栏模式**
    
    ![围栏模式](docs/demo-fence.png)
-   **栖窗模式**
    
    ![栖窗模式](docs/demo-sidebar.png)
-   **抽屉模式（任务栏右击）**
    
    ![抽屉模式](docs/demo-drawer.png)
-   **快收模式（资源管理器双击）**
    
    ![快收模式](docs/demo-quickcollect.png)

## 系统要求

-   Windows 10 / 11，x64
-   .NET 10 SDK（仅构建需要）
-   运行时依赖：自包含版无；框架依赖版需 .NET 10 桌面运行时（x64）
-   Visual Studio 2022（可选，命令行构建亦可）
-   小内存占用：
  <img width="1200" height="180" alt="SnowShot_2026-12-15_08-57-05" src="https://github.com/user-attachments/assets/662abbcd-6cf1-4b72-92b6-9280f299c083" />


## 构建

开发构建：

```bat
dotnet build Fangcun.sln -c Release
```

产物在 `src/Fangcun/bin/Release/net10.0-windows/Fangcun.exe`（栖窗模块以 `Fangcun.Xichuang.dll` 形式一并输出）。

发布：一条命令产出两个版本，也可分别构建。

```bat
tools\publish-release.bat          :: 两个都构建
tools\publish-release.bat full     :: 只要自包含版
tools\publish-release.bat lite     :: 只要框架依赖版
```

| 产物 | 体积 | 目标机要求 |
| --- | --- | --- |
| dist\Fangcun-win-x64-full.exe | 约 78 MB | 无，双击即跑 |
| dist\Fangcun-win-x64-lite.exe | 约 0.4 MB | 需装 .NET 10 桌面运行时（Desktop Runtime，x64） |

## 技术栈

-   C# / .NET 10（net10.0-windows）
-   WPF（围栏、侧栏、设置窗）
-   Windows Forms（仅托盘图标与上下文菜单）
-   Win32 P/Invoke（窗口枚举、移动缩放、DPI、多显示器、前台激活、图标提取）
-   Per-Monitor V2 DPI 感知

## 目录结构

```text
fangcun/
├── Fangcun.sln                 解决方案（方寸 + 栖窗）
├── README.md
├── CHANGELOG.md
├── LICENSE
├── docs/
│   ├── demo-fence.png          围栏模式演示图
│   ├── demo-sidebar.png        栖窗模式演示图
│   ├── demo-drawer.png         抽屉模式演示图
│   └── demo-quickcollect.png   快收模式演示图
├── tools/
│   ├── publish-release.bat     一键发布 full/lite 两个单文件 exe 到 dist/
│   └── regen_icon.py           重新生成应用图标
└── src/
    ├── Fangcun/                方寸：桌面图标围栏（程序入口，输出 Fangcun.exe）
    └── Fangcun.Xichuang/       栖窗模块：窗口归集（类库，输出 Fangcun.Xichuang.dll）
        ├── Native/             Win32 声明、窗口枚举
        ├── UI/                 侧栏、设置窗
        ├── Launcher.cs         统一入口（托盘/围栏调用）
        ├── WindowManager.cs    窗口集合、布局重排、聚焦
        ├── WindowSlot.cs       槽位模型（活窗口 / 已关闭 / 打开中）
        ├── LayoutEngine.cs     四种布局的矩形计算与落位
        └── XichuangConfig.cs   配置与持久化
```

## 设计取舍

-   **移动/缩放真实窗口，不做 SetParent 嵌入。** 嵌入（把别人的窗口塞进自己容器）在 IME、重绘、DWM 圆角、焦点上容易和目标程序打架；移动缩放则每个程序仍是它自己的窗口，覆盖 UAC、UWP、自绘标题栏程序都稳。
-   **只对活动栖窗排布。** 后台栖窗只记账不动窗口，切换时才登场，避免多组窗口在屏幕上互相压叠。
-   **不抢 z 序。** 归集时清除遗留的置顶属性，新打开的程序永远能正常盖在上面。
-   **同一进程，异常隔离。** 栖窗的异常由方寸的全局异常兜底捕获并提示，不静默崩溃。

## 已知限制

-   目标程序以管理员权限运行、而本程序以普通权限运行时，受 UIPI 限制无法把窗口提到前台（会退化为让窗口浮到最前，但不夺焦点）。解决办法是以相同权限运行。
-   手动「加窗」进来的窗口，重开只能精确到程序，不保证回到原来那份文档 —— Windows 没有通用接口反查"某窗口是哪个文件打开的"。从围栏归集的窗口记录了源路径，重开是精确的。
-   单个 exe 意味着方寸与栖窗同生共死；栖窗的异常已由全局兜底接管，不会拖垮围栏。

## 许可证

本项目基于 [GNU General Public License v3.0](LICENSE) 开源，版权 © 2026 highwindmx。

你可以自由使用、修改和分发本项目的代码，但任何衍生作品必须以相同的 GPL-3.0 许可证发布。

Powered by WorkBuddy/TRAE
