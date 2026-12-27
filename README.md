# Pulse 4

**Windows 11 x64 性能监控与自适应调度** · [下载正式版](https://github.com/Wanchenrui/Pulse/releases/latest) · [调度与学习](https://github.com/Wanchenrui/Pulse/blob/main/docs/scheduling.md) · [构建和验证](https://github.com/Wanchenrui/Pulse/blob/main/docs/development.md)

Pulse 把常看的指标放在一条可移动的悬浮条上。看直播时，识别到播放窗口的屏幕会自动收起悬浮条。游戏或视频遇到持续的后台竞争时，可以让经过筛选的后台工作暂时让路。每次操作都可以在本地查看原因和恢复记录。

![展开状态，示例数据](https://raw.githubusercontent.com/Wanchenrui/Pulse/main/docs/images/bar.png)

![实时诊断，使用模拟数据展示独立量纲曲线、核心负载与调度说明](https://raw.githubusercontent.com/Wanchenrui/Pulse/main/docs/images/overview.png)

**4.1.0** 支持按时间回看卡顿。感觉不顺畅时按 `Ctrl + Alt + B`，Pulse 会先撤回进程让路，再整理此前 15 秒的观测。收起的悬浮条无需常驻显卡绘制设备。[版本记录](https://github.com/Wanchenrui/Pulse/blob/main/CHANGELOG.md)

## 第一次启动

1. 在 [GitHub Releases](https://github.com/Wanchenrui/Pulse/releases/latest) 下载名称以 `win-x64.zip` 结尾的附件。解压到一个稳定、可写的本地目录。请保留同目录的 `themes` 文件夹。
2. 双击 `Pulse.exe`。需要设置时，右键系统托盘的 Pulse 图标，选择 **打开控制台**。也可以重新双击程序。控制台使用本机浏览器显示，关闭页面后后台监控会继续。
3. 新安装默认**仅观察**。可以先在「实时诊断」查看采集是否可用。要启用本机学习和自动让路，在「调度设置」关闭「全局模拟」，检查各项开关，点击「应用修改」。升级已有安装会保留原配置。首次迁移前请退出旧版本并备份整个目录。

普通权限可启动。部分帧事件、硬件信息和跨进程调整依赖系统权限、驱动、应用渲染方式。需要额外事件时，先在托盘完整退出，再用管理员权限启动可信的程序副本。桌面界面仍以普通用户身份运行。Pulse 不安装内核驱动，不会自动启动 HWiNFO。缺少可信温度时不因传感器离线升级限频。请保留系统和硬件自身的温度保护。

## 常用操作

![微胶囊](https://raw.githubusercontent.com/Wanchenrui/Pulse/main/docs/images/pill.png)

![调度详情和反馈入口，示例数据](https://raw.githubusercontent.com/Wanchenrui/Pulse/main/docs/images/drawer.png)

| 想做什么 | 操作 |
| --- | --- |
| 展开、移动、收起 | 单击微胶囊，或停留 260 毫秒。按住拖动可调整位置。托盘中可固定展开或关闭悬停。 |
| 看一项指标的详情 | 展开后单击指标。抽屉提供分组核心负载、帧时间和调度记录。 |
| 保持播放画面干净 | 同屏保护时隐藏监控窗。按住 `Scroll Lock` 可临时查看，松开收回。可在设置里切换到右 Alt 或关闭。 |
| 反馈刚才卡顿 | 按 `Ctrl + Alt + B`，或单击「刚才卡了」。撤回进程让路并暂停 30 分钟，在「决策记录 → 卡顿时段回看」选择反馈时间。只有能核实目标时才记录关联。 |
| 收起或展开 / 显示或隐藏 | `Ctrl + Alt + F9` / `Ctrl + Alt + F10`。若有冲突，以托盘菜单显示的组合键为准。 |
| 查看影响或恢复 | 「决策记录」列出实际操作、跳过原因和撤销情况。托盘提供暂停、恢复与目标豁免。 |
| 升级 | 右键托盘选「检查更新…」进入「版本更新」页，检查正式版，核对说明后确认安装。 |

![悬浮条和配色编辑器，使用模拟数据](https://raw.githubusercontent.com/Wanchenrui/Pulse/main/docs/images/design.png)

## 复盘一次卡顿

![模拟反馈的时间轴与并列的播放、前台最长提交间隔](https://raw.githubusercontent.com/Wanchenrui/Pulse/main/docs/images/feedback.png)

点击「播放最长提交间隔」或「前台最长提交间隔」，跳到这个间隔结束附近的采样。用滑块或方向键对照同一时刻的负载、音频中断、进程调整和悬浮条绘制。上图模拟了一次超过 1 秒的停顿，附近的 P99 仍只有约 17 毫秒。

应用提交界面与视频内容播放并不总是同步。暂停、缓冲和切换来源都可能拉长间隔。若缺少可归属的连续帧，回看会标明缺测。以上截图均为示例数据。

## 如何理解数据

- **前台提交帧**反映应用向图形系统提交画面的节奏。它可能来自浏览器 GPU 子进程。桌面合成、视频解码帧率、播放器报告的掉帧是不同的测量。没有证据的指标留空。
- **同屏避让**通过可见窗口、进程关系、GPU 解码和音频活动判断。单个窗口横跨两屏时同时保护两边。同一播放进程在不同屏幕上有多个窗口，无法确定哪条帧流是视频时，相关屏幕会一起避让，播放帧率留空。网络缓冲、硬件和驱动问题仍可能引起卡顿。
- **学习**只基于本机可比较的观测。工作负载、窗口或帧来源突然变化时，样本可能被舍弃。没有明显竞争时继续观察，记录次数不代表性能增益。详见[学习与保护边界](https://github.com/Wanchenrui/Pulse/blob/main/docs/scheduling.md)。

## 数据与升级

个人设置、采样记录、调度日志和本地模型保存在 `data`。记录可能包含进程名和设备信息，分享前请检查。复制程序到其他电脑时只复制发行包。可以关闭本地硬件历史记录。请勿在运行过程中删除恢复文件。若数据目录可用空间低于 256 MiB，会暂时停止写入历史，恢复到 512 MiB 后继续。请为升级包和回退备份预留至少 512 MiB。

控制台只在本机提供页面。检查更新由用户触发，读取本仓库的正式版清单。升级程序先在本机验证签名、大小和 SHA-256，再备份旧版文件，等调度解除后替换。新程序需要通过启动检查。若失败，会尝试恢复原版。备份位于 `.pulse-update/<本次编号>/previous`，保留 `data` 即可恢复设置。若当前目录不可写，先完整退出再手动解压新版本。手动以管理员权限启动的后台在升级后默认恢复为普通权限。若已有指向本安装的兼容登录任务，更新程序会尝试通过原任务重新启动。

从 4.0.1 起，更新器支持同一次下载内的分段重试。下载时可点击「取消下载」。关闭程序或取消下载后需要重新下载。若 4.0.0 在慢连接上超时，可从 [GitHub 正式版](https://github.com/Wanchenrui/Pulse/releases/latest) 手动下载安装包。确认调度解除并完整退出旧版，再备份并解压覆盖程序文件，保留原 `data` 目录。详情见[版本记录](https://github.com/Wanchenrui/Pulse/blob/main/CHANGELOG.md)。

更新清单的签名用于应用内升级。首次下载请核对发布来源和 `SHA256SUMS.txt`。本项目未提供 Windows Authenticode 发行者证书。正式版无需另装 .NET 运行时。

## 开发

项目使用 C#、.NET 8 NativeAOT、Win32、Direct2D / DirectComposition 与原生浏览器 API。Windows x64 环境安装 .NET 8 SDK、Visual Studio C++ 桌面工具和 Windows SDK 后，可在 PowerShell 运行 `.\build.ps1`。默认输出到 `.build\pulse-candidate`。查看[运行结构与观测边界](https://github.com/Wanchenrui/Pulse/blob/main/docs/architecture.md)和[开发说明](https://github.com/Wanchenrui/Pulse/blob/main/docs/development.md)了解隔离测试、发布包和更新验证。
