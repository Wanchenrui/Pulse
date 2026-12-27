# 本地视频播放对照

这项测试能验证浏览器能否持续解码并提交固定的 1080p60 文件。无界面模式无法还原真实屏幕上的叠加层、DWM 合成路径、横竖双屏刷新率、直播网络或音频调度。即使结果为零丢帧，也不能据此判断用户的播放卡顿已解决。

## 准备

需要 Windows x64、Microsoft Edge、Node.js、Playwright 的 Node 模块，以及包含 libx264 的 FFmpeg。脚本使用系统 Edge，无需下载 Playwright 的浏览器。请让 `require('playwright')` 能在本目录加载模块，或设置 `NODE_PATH`。如果 FFmpeg 或 Edge 位于其他路径，可通过 `-FFmpeg`、`-Edge` 指定。每个目录仅首次创建视频时调用 FFmpeg。

在本目录用 PowerShell 运行，软件状态切换由测试者另行安排。脚本不会启动、切换或关闭 Pulse。

```powershell
.\Run-Video.ps1 -Label before
.\Run-Video.ps1 -Label after
```

默认在仓库的 `.build\graphics\video` 下缓存素材，结果按标签和日期分别保存。两次必须使用相同的 `-WorkRoot`，并核对 `summary.json` 中的 SHA-256。不同版本的编码器可能生成不同文件。需要自定义时可用 `-Rounds 3 -Seconds 15`，每轮预热固定 3 秒。

## 条件与输出

- `testsrc2` 生成 24 秒动态图案。视频为 1920×1080、60 FPS、H.264 High 4.2、YUV420p，视频目标码率 8 Mbit/s，无音轨。每轮启动独立无界面 Edge，使用临时配置和离线页面，仅播放本地文件。测量窗口避开了片尾回绕。
- `environment` 记录浏览器、Playwright、显卡与驱动、视频解码能力、GPU 合成开关，以及 CDP 报告的实际解码器。若缺少实际解码器，不应只根据能力声明判断硬解正在工作。
- `total` 和 `dropped` 是测量窗口前后两次 `getVideoPlaybackQuality()` 的差值。`estimatedPresentedFps` 按总帧减去丢帧估算，不等于物理屏幕的实际显示帧率。
- `run-N.json` 保留每个 `requestVideoFrameCallback` 的间隔、提交间隔、预计显示时间差、媒体时间差、处理耗时与累计提交帧数的差。按 `columns` 对应 `rows`。分位数按最近秩统计。回调遗漏和媒体丢帧需要分开观察。
- `foregroundSame` 只表示每轮开始和结束两次读取的前台窗口句柄相同，不能保证中途未切换。脚本不读取标题、其他应用页面或浏览器用户配置。汇总中包含 Pulse 进程号、版本及 CPU 累计时间，若要公开原始结果，请先检查这些字段。
- 测试期间若发生等待、跳转、可见性变化，或新旧实例同时运行，请在结果中单独说明。比较时也要尽量保持其他负载相近。

## 模拟直播分段与复缓冲

先按上面的步骤生成 `pattern.mp4`。在相同环境中运行以下命令，`$folder` 指向存放原文件的目录。

```powershell
$edge = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft\Edge\Application\msedge.exe'
$ffmpeg = (Get-Command ffmpeg -CommandType Application).Source
$folder = Join-Path $PWD '..\..\..\.build\graphics\video'
node .\stream.cjs $edge $ffmpeg $folder candidate 3
```

脚本用 FFmpeg 直接封装原有 H.264 流，再用 Media Source Extensions 喂入 12 个约两秒的片段。Playwright 在内存中提供所有页面和片段，浏览器上下文离线。不会启动对外服务。每轮重新启动无界面 Edge，统计视频时间 3 到 21 秒的提交间隔与丢帧。

先做三次连续播放，然后在对照轮延迟提供第六段。缓冲耗尽后应出现 `waiting` 事件、明显变长的提交间隔和恢复播放的 `playing` 事件。`state` 数组各项为事件、测试经过的毫秒数、媒体时间毫秒数。`segments` 包含序号、完成追加时刻、播放位置和缓存末端。`submission.over100` 记录超过 100 毫秒的回调所见提交间隔次数。浏览器漏回调也可能增大间隔。

`PASS` 核验素材、播放完成与人为断供均可观测，连续播放的丢帧、等待和帧间隔需要独立检查。这项测试不包含实际网络、直播转码、音频或桌面叠加层，不用于宣称直播零卡顿。
