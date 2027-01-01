# Pulse Studio 集成复测

## 选择一次检查

在项目根目录使用 PowerShell 7.4 或以上版本。浏览器测试需要可执行的 `node.exe`、可由 `require('playwright')` 加载的 Playwright 和 Edge。必要时在当前终端指定 `NODE_PATH`。先看[构建与自检步骤](../../docs/development.md)。

| 想验证的范围 | 执行下面哪一段 |
| --- | --- |
| 日夜界面、研究工具、缺测、交互和增量传输 | 合成数据。可在没有本机传感器时运行 |
| 真实程序中的页面、关页退出和实机数据接入 | 候选版。指定单独编译的 NativeAOT 程序 |
| 采样线程、长时间运行和诊断记录 | 离屏长测。先为这台电脑留出约 31 分钟 |
| 演示程序的独立会话和跨端口偏好 | 见[模拟体验版](../studio/Demo.md) |
| 原生悬浮条命中、像素和稳态分配 | 见[原生图形回归](../graphics/README.md) |

## 合成数据

```powershell
.\tests\integration\VerifyStudio.ps1 -Fixture -MeasureSeconds 60
```

脚本用 .NET 8 构建 [StudioFixture](../studio/README.md)，在独立目录启动本地控制台。离线还原可加 `-OfflineFeed` 指向已有的包目录。Edge 使用临时浏览器上下文。除了 [Studio.cjs](Studio.cjs) 的采样、历史、回放、曲线、草稿和更新模拟，还执行[日常操作和研究视图](StudioExperience.cjs)、[散点图和配对导出](StudioPairs.cjs)以及[可读性抽查](Legibility.cjs)。覆盖键盘、窄屏、断采、来源切换、暂停与恢复。对比度检查只代表取样到的颜色组合。

## 候选版

```powershell
$bin = (Resolve-Path '.\.build\pulse-candidate\Pulse.exe').Path
.\tests\integration\VerifyStudio.ps1 -Candidate $bin -MeasureSeconds 60
```

若构建时指定了 `-OutDir`，把第一行路径改为自己的候选版。脚本复制程序及同级 themes，以 `Pulse.StudioTest.exe --test --offscreen --open` 启动。有另一组 .Test 实例时会退出。实际传感器按当前权限工作。昨天的 120 行游戏记录由脚本生成，仅用于验证回放。用于日常浏览的程序名、真实游戏和设备数据不应随测试截图对外分发。

实机运行前应解锁桌面。检测到前台游戏时脚本默认退出。用户同意测试产生额外负载时，可加 `-AllowActiveGame`。不要以此推断对游戏的影响。关闭页面后脚本等待本地控制台退出，并检查错误日志。

以上两种模式互斥。默认在 `.build/studio-…` 保存检查清单、截图和临时数据，可用 `-WorkRoot` 另选父目录。`MeasureSeconds` 取 6 至 180 秒，表示增量流量观察时间。省略 `-Candidate` 和 `-Fixture` 时会核验原发行目录，测试候选版时请显式指定。

## 离屏长测

```powershell
.\tests\integration\Soak.ps1 -Candidate $bin
```

长测使用另一份程序副本、独立互斥锁和 `soak-data`。只记录建议，约 30 分 10 秒后退出。采样期间保持桌面已解锁。前台负载、节能状态和帧采集权限会改变结果。输出目录默认为 `.build/soak-…`，也可指定 `-OutRoot`。

- `summary.json` 记录本轮程序摘要、总时长、采样数、快速循环耗时和间隔、稳态分配、调度状态与问题列表。`resources.csv` 分进程记录句柄和内存读数。
- `soak-data/fast.csv` 的 `work_ms` 和 `interval_ms` 分别排序后，取向上取整的第 99 百分位次。这里的耗时是采样循环工作耗时。判断游戏帧时间需要另查帧来源和有效帧数。
- 脚本默认门槛为运行至少 1,800 秒、采样至少 1,700 次、快速循环至少 17,000 次、工作耗时 P99 低于 1.5 毫秒、间隔 P99 低于 150 毫秒。同时检查绘制回退、只记录模式、待处理动作、租约和运行错误。
- 快速循环稳态分配只覆盖特定代码段。即使没有丢失事件，也需检查 `runtime.txt` 中的 `ETW` 和 `ValidFrameTicks`，并统计各列实际非空读数。权限受限或没有数据时，须注明哪些结论来自合成验收。
