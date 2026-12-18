# Endfield Steam Bridge

通过 Steam 启动已有的国服客户端，无需下载 Steam 国际服。支持 Steam 游玩时长、Shift+Tab 叠加层和 F12 截图。

## 下载 v0.3.0

标准版与双游戏版在同一个 [Release](https://github.com/SoledadAki/endfield-steam-bridge/releases/tag/v0.3.0) 中发布，按需下载一个即可。

| 版本 | 支持的游戏 | 下载 |
| --- | --- | --- |
| 标准版 | 终末地官服 / Bilibili 服 | [标准版](https://github.com/SoledadAki/endfield-steam-bridge/releases/download/v0.3.0/EndfieldSteamBridge_v0.3.0_standard.zip) |
| 双游戏版 | 终末地 + 明日方舟（各自可选官服 / Bilibili 服） | [双游戏版](https://github.com/SoledadAki/endfield-steam-bridge/releases/download/v0.3.0/EndfieldSteamBridge_v0.3.0_dual.zip) |

标准版运行 `EndfieldSteamBridge.exe`，双游戏版运行 `EndfieldArknightsBridge.exe`。两个版本均为 Windows x64 程序包。

## v0.3.0 更新内容

双游戏版在载入时为终末地和明日方舟分别选择官服或 B 服，支持四种组合。两款游戏各自指定 `Launcher.exe` 与客户端，Steam 选游戏时显示对应渠道。旧配置未指定明日方舟渠道时按官服处理。更换渠道请撤回后重新载入。

两个版本均借鉴 [endfield-silent-start](https://github.com/MagicAlexS/endfield-silent-start) 的启动后清理思路，保留可见启动器供登录与更新。确认本轮游戏主窗口持续存在至少 5 秒后，尝试关闭本轮启动器；无法确认归属时不自动关闭。Steam 计时桥接继续运行。

## 使用方法

1. 登录 Steam，将《明日方舟：终末地》加入游戏库；安装并登录对应国服客户端。
2. 退出游戏和鹰角启动器，解压程序包，以管理员身份运行工具。
3. 确认游戏路径并载入国服，之后从 Steam 开始游戏。
4. 双启动特别版会显示游戏选择界面，点击对应游戏即可启动。

双启动特别版中，两款游戏的游玩时长与截图均归入 Steam《明日方舟：终末地》。

国际服发布新版本后，Steam 会提示更新并尝试下载整个国际服。载入后会在登录 Windows 时运行一个后台辅助任务：发现 Steam 标记更新时，若没有运行游戏、启动器或本工具，它会自动重启一次 Steam 并同步版本号，Steam 便保持“开始游戏”，不会下载国际服。也可退出游戏和启动器后，在本工具中点击“同步游戏更新”手动同步。请不要在 Steam 中点击更新。国服本体请照常在鹰角启动器中更新：从 Steam 开始游戏后，若启动器显示需要下载或更新，本工具不会自动点击，请直接在启动器中更新，完成后手动点击开始游戏；游戏启动前关闭启动器即结束 Steam 本次运行。

升级、切换服务器或切换版本前，请退出游戏和启动器，在新版中点击“撤回载入国服”，再重新载入。新版支持恢复旧版载入记录及旧版曾修改的启动设置。

## 演示

### Steam 游戏内叠加层

![终末地国服内的 Steam 叠加层、游玩时长与好友状态](docs/images/steam-overlay.png)

### Steam 截图与游玩记录

![Steam 游戏库中的游戏截图、分享与游玩记录](docs/images/steam-screenshots.png)

### 双启动特别版游戏选择

![双启动特别版选择终末地官服或明日方舟官服](docs/images/dual-launcher.png)

## 环境与源码

Windows 10/11 x64，.NET Framework 4.8。MIT 开源协议。

- `EndfieldSteamBridge/`：标准版源码。
- `EndfieldArknightsBridge/`：双启动特别版源码。

源码可从仓库下载，或在 Release 中选择 GitHub 自动生成的 Source code。构建与测试分别运行对应项目目录中的 `build.ps1` 与 `test.ps1`。
