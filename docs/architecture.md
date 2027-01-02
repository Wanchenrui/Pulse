# 运行结构与观测边界

## 从启动到第一帧

发行包使用一个 Windows x64 可执行文件。不同的命令入口承担不同角色。

| 角色 | 生命周期 | 负责的工作 |
| --- | --- | --- |
| 采集与调度 | 常驻 | 前台事件、ETW 呈帧、硬件、调度、恢复和历史记录 |
| 桌面 HUD | 常驻 | Win32 消息循环、托盘、快捷键、悬浮条、抽屉、配置和版本检查 |
| Studio | 控制台打开时 | 回环 HTTP、静态资源、历史、SSE 增量和交互请求 |
| 更新助手 | 确认安装后 | 复核清单与文件、备份、等待退出、替换、启动检查和失败回退 |

普通启动不请求提权。管理员启动时，采集进程通过当前登录桌面的 Explorer 启动 HUD。HUD 会拒绝在提权状态下运行。Studio 和更新助手由普通权限进程启动。没有交互式 Explorer 的环境不支持这种启动方式。[Windows 桌面启动示例](https://learn.microsoft.com/en-us/windows/win32/shell/samples-execinexplorer)

`src/Runtime/SharedTelemetry.cs` 定义 64 KiB 共享区，包含版本与启动身份、快速采样、硬件、前台、调度和 300 行历史。每个区域采用独立序号，读取中发生写入时放弃这一份。采集端负责写入，HUD 只读。命名管道运送变更通知、界面命令、配置和低频补充数据。双方检查对端进程、可执行文件路径和交互会话。部分每秒一次的消息仍使用序列化，快速循环和整个应用的分配量应分别测量。

## 控制台窗口与视图偏好

同一个本机会话至多保持 4 条页面数据流，给保存、重载和关闭请求留出连接。每个页面单独保留时间尺度、增量游标和可见性状态。刷新或切换采样尺度只替换自己的流，迟到的隐藏消息不能覆盖较新的恢复请求。隐藏页面保留心跳，恢复后按游标补齐。最后一页关闭时保留约 3 秒供刷新重连。超出上限的页面会提示先关闭一页，再重新连接。

`web/view.js` 通过现有回环接口把显示偏好交给 `src/Studio/ViewPreferences.cs`。控制台逐项合并这次修改，按指标顺序识别同一收藏，最近命令只接受预定义入口。应用前校验字段、数量、重复项和互斥选项，再用临时文件替换旧文件。旧版偏好没有收藏和最近入口时按空列表处理。保存失败保留上次确认的列表，普通外观变化仍可在当前页使用。

曲线定格、解读快照和数据表分别保留页面打开时的上下文。试算使用原有的单份规则快照。另一页重新取样后，旧页继续试算需要先刷新这份数据。上述视图操作不直接触发调度，也不推进布局配置的修订号。

## 采样和归因

- `ForegroundHook.cs` 只订阅前台切换和移动结束。切换立即发布窗口与 PID，再补齐进程创建时间、全屏状态和显示器。采集时重新核对焦点，身份不完整时不据此执行新调度。
- `Sampler.cs` 将 100 毫秒呈帧读取、分核心查询、约一秒一次的策略评估和记录写入分开。ETW 启停、驱动查询、事件日志不在快速路径上。系统没有及时返回核心数据时，过期值会失效。
- `Frames.cs` 按 PID 和交换链区分应用提交。前台和独立播放应用分别选链，排除测试提交、失败返回及前一代进程的迟到事件。辅助进程的进出不清空其他交换链的历史。已核验播放进程保持独立的帧时间线，切换前台时先清空旧前台证据。接收端只订阅过滤后的短事件，使用 4 KiB 缓冲和可扩展的缓冲池，避免等待大块填满。[ETW 缓冲与刷新机制](https://learn.microsoft.com/en-us/windows/win32/api/evntrace/ns-evntrace-event_trace_properties) Windows 的 ETW PID 过滤器每个提供程序至多使用八个 PID。[EnableTraceEx2](https://learn.microsoft.com/windows/win32/api/evntrace/nf-evntrace-enabletraceex2)
- 桌面合成使用独立的 Dwm-Core 时间线。优先使用可用输出的退役记录，缺失时读取唯一的 CurrentFrameId 事件。不同屏幕不相加。该速率无法直接度量某个播放器的丢帧、显示扫描或 MPO 是否工作。
- `Sensors/ActivityCollector.cs` 和 `Sensors/GpuEngine.cs` 使用 Windows GPU Engine 性能计数器按进程区分解码、编码、渲染和计算。优先通过 [PerfLib V2](https://learn.microsoft.com/en-us/windows/win32/perfctrs/using-the-perflib-functions-to-consume-counter-data) 核对计数器类型、时间单位、实例号和实例名，遇到不支持的注册信息或数据布局时关闭原查询，改用 PDH 并重新积累基线。`AudioCollector.cs` 读取会话归属与活动，不录制声音。支持的音频引擎异常另由 ETW 记录。信号可用性取决于 Windows 与驱动。[PDH 数组接口](https://learn.microsoft.com/en-us/windows/win32/api/pdh/nf-pdh-pdhgetformattedcounterarrayw) · [WASAPI 会话枚举](https://learn.microsoft.com/en-us/windows/win32/api/audiopolicy/nf-audiopolicy-iaudiosessionmanager2-getsessionenumerator)
- `MediaTracker.cs` 以可见窗口、进程关系和设备活动确定播放应用。窗口横跨两块屏幕时，两边均受保护，普通最大化边框不触发相邻屏幕。相同播放进程在不同屏幕上有多个窗口时，对象归属可能不明确。此时保护相关屏幕，单独的播放帧指标留空。
- 单路 Intel Raptor Lake-S 桌面处理器通过已有的 PawnIO 接口直读封装温度。后台线程核验处理器、接口和[只读模块](../third_party/PawnIO/NOTICE.md)，每次成对读取温度基准与当前封装状态。超过 2.5 秒未更新就撤下直读，独立评估已有的 HWiNFO 数据。不同来源的温度和热状态不会拼接，ACPI 热区不能代替 CPU。缺测不新触发限频。磁盘样本携带采集时刻，复用缓存不增加低负载连续计数。

### CPU 封装平均功耗

同一后台线程先发布 DTS 测温结果，再通过[原有只读模块](https://github.com/namazso/PawnIO.Modules/blob/0.2.3/IntelMSR.p#L25-L86)读取 RAPL 单位（0x606）和封装累计能耗（0x611）。处理器、接口库和模块摘要沿用测温检查。程序不接收外部指定的寄存器，也不写入功耗限制。

取单位寄存器第 12 至 8 位为 ESU。用两次能耗读取时刻的 QPC 中点之差计算间隔。瓦数为 32 位无符号计数差乘以 2 的负 ESU 次方，再除以实际秒数。具体定义见 [Intel SDM 卷 3B 第 16.10 节](https://cdrdv2-public.intel.com/843857/253669-sdm-vol-3b-dec-24.pdf#page=50)。

在当前机型范围内实现仅接受 ESU 8 到 19、间隔 250 至 3500 毫秒和大于零且不超过 1500 W 的结果。该上界用于识别异常计数。最小计数周期对应 8192 J，超过有效间隔内允许的 5250 J，故至多有一次正常回绕。计数不动、单位变化、时间跳跃、重启或超时会重新建立基线。直读功耗超过 2.5 秒未更新时失效，已有的 HWiNFO Gadget 封装功率须通过名称、单位、批次一致性和 3.5 秒时效检查。功耗和温控使用独立的来源及时间。调度仍只依据原来的温度和当前热状态判断温控。

## 卡顿反馈的时间范围

反馈回看在采集进程内复用已经配对的成功提交，另存最多 8,192 条链标识和 QPC 时间戳。不会启动额外的 ETW 会话。反馈时先执行撤回，随后读取最近的有界缓存，预留 64 条应对并发写入。只对同一个进程实例、角色、提交链计算时差。采样间断、归属不明、锁屏、事件丢失、乱序和记录被覆盖分别处理。超过容量时可能只覆盖窗口末段，界面会显示提示。ETW 迟送的事件可能在反馈时尚未收到。

回看与强度选择相互独立。只在用户反馈时将有效数值和可用性说明打包进决策记录。图中时间相对于反馈请求，无需查询应用路径、采集窗口标题或获取声音。查看 [提交间隔测试](../tests/win11/FeedbackFrames.cs) 和 [浏览器交互测试](../tests/integration/Studio.cjs)。

采集端与界面端分别在单一写循环中复用报文缓冲，写完成后才会覆盖。决策记录没有新增条目时不复制整个环。超过消息上限的历史只发送最新一段。

## 显示与交互

默认收起状态使用 Direct2D、DirectWrite 和 WIC 位图，通过独立的普通 Win32 窗口处理输入与重绘，无需常驻 D3D 设备。展开时先保留可交互画面。持续展开约 550 毫秒后可后台准备 DirectComposition，避开按压或已打开的抽屉，再完成交接。收回约 15 秒后可释放加速资源。固定悬浮条和自定义半透明外观保留合成路径，使用交换链等待对象控制提交节奏。静态材质和曲线由本机绘制，界面不读取桌面像素。收起的小条在读数发生有意义的变化后重绘。用户主动选择的轻量模式、设备不可用、冷恢复首帧和临时查看有独立绘制路径。[DXGI 帧等待对象](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_3/nf-dxgi1_3-idxgiswapchain2-getframelatencywaitableobject)

同屏保护时隐藏常驻窗口并暂停绘制，按住设置的速览键时可临时查看。播放证据消失后保留约九秒的保护，减少短暂切流造成的闪烁。长时间隐藏会释放图形资源，重新显示时先提供可交互画面。隐藏期间仍保留事件处理能力。屏幕保护无法修复外部播放器、网络、显卡或系统级故障。

## 记录与可用空间

控制台以独立递增的写入序号续接两条时间线。相同毫秒只取第一条完整记录。如果其后在同一毫秒内确认帧来源变化，则只清除对应的帧通道。系统校时导致时间戳倒退时，重置两条曲线和未完成的五秒均值。重连时即使墙上时钟恰好复用了原来的时刻，也不拼接校时前的记录。前台帧已失效、事件迟到、帧记录不全和加载分别占 `signalMask` 的第 22 至 25 位，从 0 开始编号。

控制台的秒级和五秒级图表都使用采样当时算出的提交余量。五秒级按有效值求均值。单独保留的状态带对场景和判断阶段取该格最后一次记录，对动作、预警和越线标记取该格内是否发生过。硬件 CSV 新增各类学习计数、竞争计时、提交上限、预测窗口、状态标记和实际提交余量。后者用 MiB。已有列名保持原意，旧格式的记录按列名读取。

游戏回放首先取当前会话内有连续记录的前台游戏片段。需要查盘时，比较本地游戏片段与按日期归档的硬件 CSV。较新的孤立读数不会遮住完整片段。程序继续按旧版 PLS1 的 29 项固定顺序写入 last-game.bin。启用本地历史时，另有一份不超过 8,440 字节的 last-game.extra，保存同批读数的物理可用量、提交余量、非分页池、预计时间和状态标记。校验同时覆盖主文件的摘要和补充内容。数量不符、主文件已更新、附加记录损坏或缺失时，只回放可核验的原记录。校验用于检测错配和损坏，不作为文件来源证明。

当前会话按程序聚合私有提交、私有驻留及正增长，各取五组，去重后最多十五组。列表只随受限桌面通信传送，控制台请求时才得到快照，不随常规页面增量、截图导出、游戏片段或硬件 CSV 保存。关闭弹窗即清空表格。常规调度和内存增长记录仍可能单独包含进程名。

Studio.Reply 接到本地核对请求时，才调用 CommitAccounts，在前后两次 [GetPerformanceInfo](https://learn.microsoft.com/windows/win32/api/psapi/ns-psapi-performance_information) 之间读取全机进程总量。原始缓冲立即清零并释放，数值缓存 1.5 秒。系统扩展结构没有稳定的公共布局保证，按系统版本、长度、对齐和公开读数交叉检查，无法确认的字段留空。此工作不进入采样或帧检测线程。

客户端只接收经处理的对局摘要。MatchMemory 按游戏进程的出生时间分隔，低余量时长以单调时钟累计。切出 30 分钟、锁屏或新游戏进程接替时清除。IdleHeap 使用 [HeapOptimizeResources](https://learn.microsoft.com/windows/win32/api/heapapi/nf-heapapi-heapsetinformation) 请求 Windows 归还本进程原生堆的空闲缓存。OwnHeap 与 HudHeap 分别写两边的请求次数、最近一次自身私有提交和驻留的有符号变化，变化可能包含进程此间的其他分配。

历史线程每 30 秒调用 [GetDiskFreeSpaceExW](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-getdiskfreespaceexw)，按当前账户在数据目录的可用空间判断。低于 256 MiB 时暂停硬件历史、游戏回放和决策历史的新增写入，低于 16 MiB 也会暂停运行状态快照。捕获到[卷已满的写入错误](https://learn.microsoft.com/en-us/windows/win32/debug/system-error-codes--0-499-)后，记录线程先退避 30 秒。当可用空间恢复到 512 MiB 及以上，继续写历史。`HistoryPaused`、`HistoryFreeMiB` 和 `HistoryDiskFull` 分别记录暂停状态、检查值和本次运行由写入失败触发的退避次数。没有可用读数时显示 -1。该机制不清理文件，不会延迟调度撤回所需的恢复日志。彻底无写入空间时，任何持久化都可能失败。

## 学习与回退

学习只在有效的本机观测中运行。每次升级调度强度仍需通过进程身份、活动状态、前台稳定性、系统健康与可撤回性检查。细节见[调度说明](scheduling.md)。学习记录、用户反馈、手动豁免和调度恢复日志各自承担不同职责，重置模型不会抹掉仍需执行的恢复记录。

## 验证时要分开看的数据

| 问题 | 可用证据 | 局限 |
| --- | --- | --- |
| 播放时悬浮条是否退场 | `runtime.txt` 中的 `Visible`、`OverlaySuppressed`、`Draws`、`PeekVisible` | 文件是定期快照，检查连续的绘制计数变化 |
| 帧率来自哪里 | `PresentPID`、`MediaPID`、`FrameEvidence`、`AppFPS`、`DesktopFPS`、`MediaFPS` | 提交节奏与最终播放质量可能不同 |
| 悬浮条与采样是否同步 | `HudSameSample`、`HudSampleAgeMs` | 采集和显示分进程。回报延迟时不将一次采样当作对应显示状态的证明 |
| 快速循环是否超时 | `FastP99Ms`、`FastPeakMs`、`FastLate` 和隔离测试的 `fast.csv` | 常驻 P99 是在线估计，离屏原始分位数另算 |
| 是否真的调整了进程 | `Leases`、`Shielded`、`Pending` 和决策记录 | 未发生竞争时零操作是正常结果 |
| 学习是否带来收益 | 有效样本、基线、具体调整与相近负载下的比较 | 计数增长只能说明模型收到数据，不能单独证明净收益 |

`FrameTicks` 统计前台采到至少 10 个帧间隔且速率不低于 18 FPS 的快速采样次数。`ValidFrameTicks` 统计其中帧证据有效的次数，`DelayedFrameTicks` 只统计其中事件交付延迟的次数。两者之和可能小于总数，另有加载、切换和丢事件等状态。三个计数器都不是实际呈帧总数。

4.1.0 在快速循环内只记录时间戳、阈值计数和最慢一次的分段耗时。`FastOver1_5Ms`、`FastOver16Ms`、`FastOver100Ms` 统计工作时间超限次数。`FastMaxIntervalMs` 独立记录相邻唤醒间隔。`FastWorstTick` 标定最慢一次，`FastWorstFocusMs`、`FastWorstFramesMs`、`FastWorstEvidenceMs`、`FastWorstCoreReadMs`、`FastWorstPublishMs`，分别覆盖前台核验与通知、呈帧读取、证据汇总、核心缓存读取与发布。线程被系统暂停的时间可能落入任意一段。

[开发与复测](development.md)提供构建、回归、长时间采样、签名发布和升级试验命令。
