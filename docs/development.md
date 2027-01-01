# 构建、验证与发布

## 本地生成

在 Windows 11 x64 的交互式桌面上使用 PowerShell 7.4 或更高版本。安装 .NET 8 SDK、Visual Studio 2022 的「使用 C++ 的桌面开发」工作负载和 Windows SDK，确认 `dotnet --list-sdks` 能列出 SDK。首次还原会使用 NuGet。原生工具配置参考 [Microsoft Native AOT 部署说明](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)。

```powershell
$native = Join-Path $PWD ('.build\review-' + [guid]::NewGuid().ToString('N'))
.\build.ps1 -OutDir $native
$check = Join-Path $PWD ('.build\check-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $check | Out-Null
Copy-Item -LiteralPath "$native\Pulse.exe" -Destination "$check\Pulse.SelfCheck.exe"
Copy-Item -LiteralPath "$native\themes" -Destination $check -Recurse
$p = Start-Process "$check\Pulse.SelfCheck.exe" -WindowStyle Hidden -WorkingDirectory $check -ArgumentList '--test --offscreen --selftest' -PassThru -Wait
if ($p.ExitCode -ne 0) { throw "自检失败 $($p.ExitCode)" }
Get-Content "$check\test-data\selftest.txt" -Tail 5
```

默认构建 Windows x64 NativeAOT 版本。`-Jit` 用于快速验证，`-OutDir` 可指定独立输出目录。请勿直接构建到正在运行的安装目录。离线工具包可以用 `-ToolRoot` 或 `PULSE_TOOL_ROOT` 指定，需同时提供 `dotnet`、`feed`、`packages`、`vc\Contents\VC\Tools\MSVC`、`winlib\c\um\x64` 和 `winlib\c\ucrt\x64`，具体约定见 [build.ps1](../build.ps1)。

4.1.0 起原生链接使用 `/Brepro`。Release 保留运行时堆栈信息，关闭单独的链接调试数据库，避免已有 PDB 的链接次数改变成品。版本号直接取自项目文件，构建不需要 Git 历史。复核发行物时可将同一标签导出到不同目录，用相同的 SDK、NuGet 包、Windows SDK 和 C++ 工具链重新构建后对比 `Get-FileHash`。工具链或依赖版本不同时请单独验证。

`--test --selftest` 会执行内置回归并退出，通常无需管理员权限。生产守护进程会检查同名程序，直接运行另一个 `Pulse.exe` 可能触发只读保护。示例只在全新的测试目录中给 NativeAOT 副本改名。自检在该副本旁创建 `test-data`。请保留原安装目录和用户数据。

## 分项回归

在仓库根目录运行。调度与采集测试有独立项目。图形与界面测试需要可用的交互式桌面。

```powershell
.\tests\brain\run.ps1
.\tests\sensors\run.ps1
.\tests\graphics\Run.ps1 -Suite shell
.\tests\graphics\Run.ps1 -Suite shell -Idle
.\tests\graphics\Run.ps1 -Suite shell -Previews
.\tests\graphics\Run.ps1 -Suite shell -Residency
.\tests\graphics\Run.ps1 -Suite render
dotnet run --project .\tests\win11\Regression.csproj -c Release
node .\tests\win11\StudioChecks.cjs
node .\tests\win11\ResearchChecks.cjs
```

- [调度回归](../tests/brain/README.md)包含真实帧间隔公式、自动撤回、温控与学习存档。`-IdleRestore` 只对一个等待输入的自建子进程验证优先级写入与两种恢复记录。可选 `-Batch` 需要满足测试目录中的温度、CPU 和辅助进程条件，会对自建进程产生短时 CPU 负载。
- [逐帧对照](../tests/frame-replay/README.md)把合成呈现时间戳送入生产帧统计公式，以保留相邻采样的重叠。[提交量预测](../tests/forecast/README.md)单独比较提前量、未兑现的预测和越线送达时间。
- [采集回归](../tests/sensors/README.md)包含前后台交换链、PID 重用、桌面合成事件、共享温度数据和回环测试。`-Live -Seconds 40` 额外采集本机数据。ETW 不可用时相关项可能跳过。
- [图形回归](../tests/graphics/README.md)使用离屏窗口。交互自测会发消息给测试窗口。时间数据受显示配置、驱动和系统负载影响。[本地视频对照](../tests/graphics/video/README.md)使用本地生成的测试片段，无法覆盖真实直播和桌面叠加层。
- [控制台回归](../tests/studio/README.md)需要本机 Edge、Node.js 和可由 `require('playwright')` 加载的模块。`-Fixture` 不读取个人样本。`-Candidate` 使用隔离实例和真实传感器，生成的截图和日志只保留在本机。

```powershell
.\tests\integration\VerifyStudio.ps1 -Fixture -MeasureSeconds 60
.\tests\integration\VerifyStudio.ps1 -Candidate "$native\Pulse.exe" -MeasureSeconds 60
.\tests\integration\Soak.ps1 -Candidate "$native\Pulse.exe"
```

最后一条命令在 `.build` 创建独立副本并进行约 30 分钟的双进程离屏测试。它强制 `Lite=false`、`dryRun=true`，会观察当前桌面的活动。请避免锁屏或睡眠。退出后检查快速采样原始 P99、采样间隔、样本数量、绘图模式、日志与待恢复计数。`summary.json` 提供汇总，`soak-data/fast.csv` 和 `resources.csv` 保留明细。硬件播放保护可使绘制次数为零，渲染路径须同时看离屏交互和渲染回归。标准用户测试不保证 ETW 可用。

[Studio 验收脚本](../tests/studio/README.md)在临时目录以 `Pulse.StudioTest.exe` 运行候选副本。确认可接受前台游戏期间的额外开销后，可为候选界面验收提供 `-AllowActiveGame`。长测脚本另用 `Pulse.Soak.exe`。若要交互体验且无需真实硬件，见[模拟体验版](../tests/studio/Demo.md)。`--test --offscreen --open` 写入临时启动地址供测试驱动使用，地址带有一次性令牌，不应公开或复制进报告。

长测完成后可复核 `soak-data/hardware-*.csv` 的让路、内存保护、待恢复和限速字段，以及 `DecisionTrace.jsonl` 的 dryRun。最后一条运行状态只能反映退出时刻，不能替代逐条记录。ETW 权限受限时，零丢失计数不能证明帧事件已采集。请把回放夹具和实机传感器结论分别报告。

同一会话最多运行一个 `.Test` 实例和一个 `.Soak` 实例。检测到其他同名控制程序时，自动调度会进入只读保护。建议分开进行测试和生产测量。所有测试进程正常退出后再执行下一轮升级测试。

## 测试应用内升级

以下命令会生成临时密钥和仅供测试的旧版客户端。每轮使用新的测试源目录。

```powershell
$dir = Join-Path $PWD ('.build\feed-' + [guid]::NewGuid().ToString('N'))
$client = Join-Path $PWD '.build\test-client'
.\tools\Package.ps1 -Build $native -Destination $dir -Notes '本地升级试验'
.\build.ps1 -UpdateTest -OutDir $client
.\tests\update\Verify.ps1 -Client $client -Package $dir
```

自动验证包括安装到新版本、启动后模拟失败并恢复、拒绝改动过的安装包、拒绝改动过的清单。成功条件包括进程身份、运行版本、备份哈希以及测试配置和保留文件未变化。测试客户端的 `3.99.0` 是测试用版本号。临时公钥、触发文件与故障注入分支只供测试客户端使用。请勿发布测试客户端或临时清单。

## 正式发布

1. 修改 `Pulse.csproj` 中的三段版本号。使用待发布的源码重新构建并完成上述验证。检查发布目录不含调试符号、用户配置、日志和学习数据。
2. 维护者在已配置发行密钥的 Windows 账户中执行 `.\tools\Package.ps1 -Build $native -Destination $newFolder -Notes '版本说明' -SignRelease`。`$newFolder` 必须指向未使用的新目录。脚本检查版本、原生程序、自检结果和签名公钥的一致性，再签名清单。普通构建和本地测试不需要该密钥。
3. 将通过校验的 `Pulse-vX.Y.Z-win-x64.zip`、`Pulse-update.json`、`SHA256SUMS.txt` 上传至同一提交对应的 GitHub Release 草稿。核对附件名称和摘要，选择正式版与最新发布，标签为 `vX.Y.Z`。发布后保持该版本附件不变。如有修正请发布更高版本。
4. 从独立目录运行 `Pulse.exe --check-update --verify-download`。检查 `test-data/update-check.json` 与 `verified-*` 下的解包内容。此命令只检查和解包，不切换实例。再运行 `.\tests\update\Verify.ps1 -Client $client -Cases public`，验证真实公开端点到隔离安装的整个链路。

客户端仅接受约定仓库、固定的正式版文件名和已签名元数据。清单格式见 [UpdateManifest.cs](../src/Runtime/UpdateManifest.cs)。签名使用 Windows CNG 管理的 ECDSA P-256 密钥、SHA-256 和 IEEE P1363 编码。签名范围为 `payload` 解码后的原始字节，内容绑定版本、文件名、大小、SHA-256 和说明。清单签名不提供 Windows Authenticode 发行者身份。首次安装仍应核对来源和摘要。

官方签名私钥不随源码分发。当前发布密钥为仅签名、不可导出。更换维护环境前，需提前安排使用旧密钥签发包含新公钥的过渡版。丢失原密钥将影响旧客户端验证后续版本，届时需手动核实并安装新版。

## 慢连接与取消

4.0.1 起，用户检查版本时先读取当前仓库的[公开正式版元数据](https://docs.github.com/en/rest/releases/releases#get-the-latest-release)，按固定仓库和数字附件编号请求[发布附件](https://docs.github.com/en/rest/releases/assets#get-a-release-asset)。远端说明和 URL 字段不会选择安装路径或命令。若公共接口连接失败或限流，检查会回到同一仓库的正式版链接。签名或清单内容不符合要求时停止。

支持 HTTP Range 的服务器使用 128 KiB 分段，最多并行三个请求。在同一次操作中，未完成的分段从短缺字节继续，断开后等待退避重试。首次响应直接返回完整文件时，按清单大小收取。收到错误的分段偏移、总大小或无法接受的重定向时停止。所有分段在内存中组装，进入安装前校验完整包。取消在下载阶段生效。开始切换后由安装助手负责完成或回退。

[下载回归](../tests/win11/ReleaseChecks.cs)使用可控响应验证状态码、乱序、截断续传、偏移、取消和来源。真实公网测试会受到所在网络和 GitHub 可用性的影响。
