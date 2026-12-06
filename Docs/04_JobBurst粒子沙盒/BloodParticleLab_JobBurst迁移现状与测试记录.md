# BloodParticleLab Job Burst 迁移现状与测试记录

首轮记录日期：2026-11-28。阶段收尾更新：2026-11-29。范围：独立血粒子沙盒的 Native 容器、Job、Burst 迁移，以及 Player 功能验证与 CPU 性能对照。

当前五块逐粒子计算均已迁入 AOT 程序集中的 Burst Job，真实 IL2CPP Player 的功能回放已通过。当前测试规模下，同步 Burst `Run()` 的 `World.Step` 耗时低于现有五段 `Schedule()` 链；并行调度尚未获得净性能收益。阶段收尾已将普通沙盒和默认回放切换为同步 `Run()`，并保留显式并行对照。[最终验收记录](/D:/UnityProjects/_plus/Docs/BloodParticleLab_JobBurst阶段验收.md)记录了当前状态；下文首轮数据保留为历史基线。

最终更新：归位统计和过期识别也已迁入同步原生扫描，回收仍由 World 倒序执行；对应 Player 原始数据见 [ResolveScan](BloodParticleLab_Results/ResolveScan/)。分块计数因没有当前性能需求，已移出运行时并归档为教学实验。本阶段正式收尾，当前实现、最新证据与独立遗留统一见上述最终验收记录。

架构参考文档中的 ECS、正式游戏接入和 GPU 路线属于后续阶段，不列入本轮完成范围。

后续的 [Step 分段量化](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Step分段量化记录.md) 已完成，并保留了新的原始样本、计时开关配对结果和源码快照。下文原始样本缺失的说明只针对首轮性能与残留诊断记录，不适用于这批新增的分段样本。

## 记录来源与数据保存状态

架构和测试方法已在本次整理时与现有源码核对。下面的测试数值来自本会话上轮已经完成的实测输出，本次整理没有重新运行性能测试。

上轮二进制、原始报告、诊断日志和复跑脚本曾放在 `Temp/BloodParticleFollowup` 等临时目录；本次检查时这些目录已不存在。因此，本记录保留当次已报告的结论和统计量，不能替代逐 Tick 原始样本或完整原生调用栈，也不能从当前文件重新计算当次分位数。

[性能汇总 CSV](/D:/UnityProjects/_plus/Docs/BloodParticleLab_2026-11-28_性能汇总.csv) 从会话中最终的短窗口测试输出整理，保留六位小数及当次已算出的 P95。它是汇总归档，不是重新测量或恢复出的原始数据。

## 当前阶段验收状态

| 项目 | 当前状态 | 结论边界 |
|---|---|---|
| Job Burst 学习实操阶段 | 已验收 | 默认同步 Run，显式保留 Schedule；核心回放和 Player 对照通过，见最终验收记录 |
| Native 热数据与所有权 | 已完成 | World 创建并释放长期 NativeArray；管理数据仍由 World 持有 |
| 五块逐粒子计算迁移 | 已完成 | 弹道、环绕、剑形、捕获、寿命均使用 Burst Job |
| 原生结算扫描 | 已完成并作为默认 | 归位统计和过期行号识别由同步 IJob 完成；同一 Player 新旧扫描对照已归档 |
| Job 依赖与同步边界 | 已建立 | 主线程读取、回收及场景碰撞前，Step 完成相关 Job |
| 固定输入功能回放 | 上轮已通过 | Editor 与真实 Player 均运行过；每种模式内部重复一致 |
| IL2CPP 与 HybridCLR 调用链 | 上轮已通过 | 加载热更 DLL 后，热更 World 调用 AOT Job |
| Burst 实际执行 | 上轮已验证 | 原生编译清单包含 Job；测试切换模式时检查执行探针 |
| 并行方案的加速收益 | 当前数据不支持 | 本轮所有负载中 BurstRun 均快于 BurstJobs |
| Step 分段量化 | 后续已完成 | 大规模结算扫描占比较高；分段开关影响已单独记录，见后续报告 |
| JobTempAlloc 残留 | 已完成模块归因，资源层未修复 | 不创建粒子 World 也能复现同一批残留 |
| GC 分配字节数 | 未测量 | 当前 IL2CPP 的对应 API 未实现，最终测试移除了调用 |
| Physics 渲染及整帧成本 | 不在本轮 CPU 基准内 | 本轮只量 World.Step，不能据此推导游戏 FPS |

本阶段已经建立正确的计算入口、数据生命周期和可运行的 Player 对照。后续性能工作应根据分段量化决定，不以“更多循环进入 Job”作为完成标准。

## 当前代码架构

### 模拟与场景职责

| 文件 | 职责 |
|---|---|
| [BloodParticleWorld.cs](/D:/UnityProjects/_plus/Assets/_HotUpdate/Scripts/GameProcess/Player/Control/Tests/BloodParticleWorld.cs) | SoA 数据所有权、生成、句柄、Step 调度、寿命到期回收及释放 |
| [BloodParticleWorld.Sword.cs](/D:/UnityProjects/_plus/Assets/_HotUpdate/Scripts/GameProcess/Player/Control/Tests/BloodParticleWorld.Sword.cs) | 剑的整体阶段、位姿、目标点分配、命中后的状态结算 |
| [BloodParticleLab.cs](/D:/UnityProjects/_plus/Assets/_HotUpdate/Scripts/GameProcess/Player/Control/Tests/BloodParticleLab.cs) | 场景输入、固定步长补步、Unity Physics 查询、碰撞应用与实例渲染 |
| [BloodParticleReplay.cs](/D:/UnityProjects/_plus/Assets/_HotUpdate/Scripts/GameProcess/Player/Control/Tests/BloodParticleReplay.cs) | 固定输入回放、功能断言、校验值与 Player 命令行验收入口 |
| [BloodParticlePlayerBenchmark.cs](/D:/UnityProjects/_plus/Assets/_HotUpdate/Scripts/GameProcess/Player/Control/Tests/BloodParticlePlayerBenchmark.cs) | 四模式受控比较、测试负载准备、原始 Tick 耗时与报告生成，包含原热更扫描对照 |
| [HotFixEntry.cs](/D:/UnityProjects/_plus/Assets/_HotUpdate/Scripts/Entry/HotFixEntry.cs) | Bootstrap 加载 DLL 后，检查测试参数；普通启动继续大厅流程 |

五个逐粒子 Job、一个结算扫描 Job 与 `BloodParticleState` 位于 `Assets/_AOT/Scripts/Core/BloodParticles`，属于 `AOT_Core`。World、Lab、Replay 与基准控制位于热更侧。`HotFix.Gameplay` 引用 Burst 是为了测试时控制编译开关，Job 定义仍在 AOT 侧。

热数据包括位置、上一位置、速度、尺寸、剩余寿命、状态、Slot、剑形目标点及每 Tick 成型标记，使用长期 `Allocator.Persistent` NativeArray。`rowBySlot`、generation 和空闲 Slot 栈等管理数据保留为托管数组。

活跃行位于 `[0, Count)`。回收采用 swap-back，移动所有关联数据列并修正 Slot 映射；对外稳定身份仍由 Slot 与 Generation 组成。成型标记在每 Tick 重写，并在回收之前完成统计。

### 一轮模拟 Tick 的顺序

模拟固定步长为 `1 / 60` 秒，当前默认执行顺序如下。

```text
主线程 UpdateSwordPose，冻结本 Tick 的玩家与剑形参数
  → BallisticJob.Run(Count)
  → OrbitJob.Run(Count)
  → SwordJob.Run(Count)
  → CaptureJob.Run(Count)
  → LifetimeJob.Run(Count)
  → ResolveScanJob.Run()，统计归位总数和有序过期行号
  → 主线程倒序回收到期粒子、推进剑的阶段
  → Lab 根据完成后的结果处理场景碰撞
  → 渲染层读取结果并进行插值
```

| Job | 此时在算什么 |
|---|---|
| BloodParticleBallisticJob | 先保存所有活跃粒子的上一位置；对 Splash 与 Shattered 计算重力、阻力、位移和地面反弹 |
| BloodParticleOrbitJob | 对 Capturing 与 Orbiting 计算径向纠偏、切向环绕、垂直纠偏和玩家平移速度；满足条件时结束捕获过渡 |
| BloodParticleSwordJob | 跟随剑形目标点、计算成型弹簧或飞行运动，并写出每行成型标记 |
| BloodParticleCaptureJob | 检查 Splash 粒子的 XZ 运动线段是否经过吸取圆，命中时设置 Capturing 并重置寿命 |
| BloodParticleLifetimeJob | 对非剑粒子扣除寿命并衰减尺寸；剑粒子采用自身的尺寸保持规则 |
| BloodParticleResolveScanJob | 汇总成型标记，并记录寿命结束的非剑粒子行号；此时不搬行 |

捕获发生在环绕计算之后，因此本 Tick 新捕获的粒子从下一 Tick 开始接受引导。寿命计算位于捕获之后，因此捕获时重置的寿命会在同一 Tick 扣除一个固定步长。修改顺序会改变行为，不能作为纯调度调整处理。

显式 Schedule 对照保留五个阶段的依赖链；每个 IJobParallelFor 内部的不同粒子可以分给 worker，批次参数为 64，不是线程数。该路径在生命周期 Job 完成并 Complete 后运行结算扫描。默认 Run 路径则逐段同步完成。Step 返回时均没有遗留粒子任务。

剑的整体阶段、目标点分配、扫描结果的应用、Slot 分配和回收继续由主线程控制。统计循环在同步 Burst 扫描中完成。Unity Physics 与渲染读取也保留明确的主线程边界。

## 首轮对照引入时的执行方式

本节保留首轮默认 Schedule 时的改动说明。当前 World 和默认回放的参数默认值已经改为 true，基准并行模式显式传 false，详见最终验收记录。

此前 World 始终为每个阶段调用 `Schedule()`。本轮增加一个构造参数，允许同一套 Job 数据和算法用于同步对照：

```csharp
// 原有调用方式保持有效，默认调度。
new BloodParticleWorld(4096, 0f, 6.5f);

// 测试时同步执行五个阶段。
new BloodParticleWorld(4096, 0f, 6.5f, true);
```

以弹道阶段为例，修改前为：

```csharp
JobHandle ballisticHandle = ballisticJob.Schedule(Count, 64);
```

修改后为：

```csharp
JobHandle ballisticHandle = default;
if (_runJobsSynchronously)
    ballisticJob.Run(Count);
else
    ballisticHandle = ballisticJob.Schedule(Count, 64);
```

同步路径在 `Run()` 返回时已经完成计算。其句柄保持为空，最终 `Complete()` 不需要等待粒子任务。普通调度路径仍保留原来的依赖关系和最终同步点。

测试没有修改运动公式、量化浮点数或调整批次大小，也没有自动按粒子数量切换执行路径。原有学习注释和位置参数调用写法均保留。

## 功能回放记录

固定种子为 `0x0B100D01`，每轮 450 Tick，对应 7.5 秒模拟时间。实际测试按固定步长推进，不等待现实中的 7.5 秒。

| 检查项 | 上轮结果 |
|---|---:|
| 捕获粒子峰值 | 54 |
| 环绕粒子峰值 | 54 |
| 剑粒子峰值 | 162 |
| 蓄力最高阶段 | 3 |
| 破碎粒子峰值 | 162 |
| 首次 Ready Tick | 237 |
| 首次命中 Tick | 312 |
| 首次命中后剩余剑粒子 | 153 |
| 总命中次数 | 162 |
| 最终活跃粒子 | 0 |
| 最终空闲容量 | 4096 |
| 容量丢弃 | 0 |

当前断言要求首次 Ready 落在开始塑形到发射之前，并未把 `237` 写成必须逐 Tick 相等的断言。其余关键数量、首次命中 Tick、命中后剩余量及最终回收均有明确检查，同时逐 Tick 检查位置、速度与尺寸为有限数值。

| 环境或模式 | 当次记录的校验值 |
|---|---|
| Editor 的同步与调度回放 | D5CAD392 |
| Windows Player CSharpRun | 14C43B98 |
| Windows Player BurstRun | 2360B998 |
| Windows Player BurstJobs | 2360B998 |

校验值包含浮点位模式，跨执行方式或平台可能不同。验收分别检查同一模式内的重复一致性与玩法断言，不强制跨平台逐位相同。上述三种 Player 模式均通过两轮功能回放。

## JobTempAlloc 残留诊断

四组对照使用同一个 Development Player 和相同资源配置，额外开启 `-diag-job-temp-memory-leak-validation`。

| 内容 | 退出方式 | 残留提示次数 | 去重后的分配数 | 合计字节 |
|---|---|---:|---:|---:|
| 仅 Bootstrap，不创建 World | 立即退出 | 3 | 5 | 1126 |
| 仅 Bootstrap，不创建 World | 等待 32 帧 | 3 | 5 | 1126 |
| 两轮粒子回放 | 立即退出 | 3 | 5 | 1126 |
| 两轮粒子回放 | 等待 32 帧 | 3 | 5 | 1126 |

各组分配大小均为 `48、83、83、400、512` 字节；三次诊断提示重复列出了同一批分配。400 字节块的栈明确经过 `AssetBundleProvider.Release`；当前 Addressables 的相关路径调用 `AssetBundle.UnloadAsync(true)`。其他块仅显示到缺少完整符号的 UnityPlayer 内部，不能逐块命名。

对照确认：不创建粒子 World 也能复现整批残留，加入粒子回放未增加分配块。这批提示应归入 Bootstrap 资源加载与卸载路径的已知问题，不能归因于粒子 World，也不能宣布资源层已无泄漏。等待 32 帧没有消除提示，保留为诊断选项，不作为修复。

诊断入口为 `-bloodParticleBootstrapOnly` 或 `-bloodParticleReplay`；等待组额外使用 `-bloodParticleWaitBeforeExit`。历史诊断脚本中的立即退出参数已由“默认立即退出”的当前行为替代。

相关源码为 [AssetBundleProvider.cs](/D:/UnityProjects/_plus/Library/PackageCache/com.unity.addressables@1.22.3/Runtime/ResourceManager/ResourceProviders/AssetBundleProvider.cs:879)。该文件属于包缓存，路径随包版本和缓存状态变化。

## Player 性能测试方法

### 环境与比较基线

| 项目 | 当次测试条件 |
|---|---|
| Unity | 2022.3.44f1c1 |
| Burst Collections Mathematics | 1.8.17、2.2.1、1.3.1 |
| 平台与脚本后端 | WindowsPlayer、IL2CPP |
| 构建 | 非 Development，IL2CPP Release 配置 |
| CPU | Intel Core i9-14900HX |
| 逻辑处理器与 Job worker | 32、31 |
| 图形与 Profiler | `-batchmode -nographics`，Profiler 录制关闭 |
| Stopwatch 频率 | 10000000 Tick 每秒 |
| 计时器配对调用中位开销 | 1 个计时 Tick，即 0.0001 ms |

| 模式 | 执行方式 | 比较意义 |
|---|---|---|
| CSharpRun | 关闭 Burst，同步 Run | 当前 Native 布局下的 IL2CPP C# 回退基线 |
| BurstRun | 开启 Burst，同步 Run | 对照 Burst 编译的效果 |
| BurstJobs | 开启 Burst，五段依赖调度后 Complete | 对照并行执行与任务调度的综合成本 |

三种模式使用相同的 World 与数学内核；这里没有恢复最初的托管数组 SoA 世界，因此不能据此计算整个历史重构的加速倍数。

[BloodParticleBurstProbeJob.cs](/D:/UnityProjects/_plus/Assets/_AOT/Scripts/Core/BloodParticles/BloodParticleBurstProbeJob.cs) 在每次配置模式时检查真实执行结果：C# 返回 0，Burst 返回 1。探针利用 `BurstDiscard` 去掉 Burst 路径中的标记调用，在计时外执行，临时数组立即释放。

### 工作负载与计时边界

共七种负载：完整玩法回放，以及 162、1024、4096 粒子的弹道和环绕测试。完整回放为 450 Tick，162 是峰值；其他测试保持固定活跃粒子数，每轮采集 512 Tick。

合成负载会在计时外准备粒子：延长剩余寿命并关闭尺寸衰减，保证测试人口不因到期减少。它用于控制计算负载，不代表正式玩法参数。弹道每 128 Tick 在计时外重置，共四个约 2.13 秒的运动窗口，避免超长存活下运动状态持续变化造成比较偏移。

每种模式先完成两轮功能回放，各负载再预热 64 Tick。正式采样六轮，每轮反转模式执行顺序；每 16 个模拟 Tick 交还一次 PlayerLoop。各模式使用各自的 World，并在重复采样前重置。

计时只包住 `World.Step`，包含位姿准备、Job 参数准备、任务执行或调度、Complete、成型统计和到期回收。发射、输入构造、脚本碰撞、哈希、报告生成、Physics 与渲染不计入。计时器开销未扣除。

每轮核对粒子数量以及同一模式内的重复校验值。最终完成 `7 × 3 × 6 = 126` 组记录，共 `63396` 个计时 Tick，Player 退出码为 0。

首次测试曾调用 GC 分配计数 API；本项目 IL2CPP 将该接口标记为未实现，导致进程中断。最终代码已移除该调用，失败运行未计入性能结果。当前报告明确未测 GC 字节数，不能据此声明零 GC。实现可见 [GC.cpp](/D:/UnityProjects/_plus/HybridCLRData/LocalIl2CppData-WindowsEditor/il2cpp/libil2cpp/icalls/mscorlib/System/GC.cpp:34)。

## 最终性能结果

下表单位为 ms/Tick，统计量是“每轮平均耗时的六轮中位数”。精确汇总保存在随附 CSV；此处保留六位小数。最终结果采用 128 Tick 弹道窗口，不混入此前长存活弹道试验的数据。

| 负载 | 粒子数 | CSharpRun | BurstRun | BurstJobs |
|---|---:|---:|---:|---:|
| GameplayReplay | 峰值 162 | 0.012995 | 0.011716 | 0.063645 |
| Ballistic | 162 | 0.018054 | 0.016193 | 0.089821 |
| Ballistic | 1024 | 0.085381 | 0.079841 | 0.160412 |
| Ballistic | 4096 | 0.327565 | 0.301589 | 0.458240 |
| Orbit | 162 | 0.022398 | 0.018996 | 0.079775 |
| Orbit | 1024 | 0.122006 | 0.106047 | 0.168321 |
| Orbit | 4096 | 0.437951 | 0.383948 | 0.441047 |

六轮中位数的计算方式：将六个轮均值排序，取中间两个的平均值。CSV 的 P95 是当次整理时将同一负载和模式的六轮逐 Tick 样本合并后计算的分位数，不是上述轮均值的 P95，也不是六个单轮 P95 的平均值。

以 4096 粒子环绕为例，P95 分别为 CSharpRun `0.471300 ms`、BurstRun `0.423900 ms`、BurstJobs `0.574900 ms`。

### 如何解释这些结果

本次同步 Burst 的总 Step 耗时比同步 C# 低约 6%～15%。现有调度路径在七种负载中均更慢，完整回放的 BurstJobs 耗时约为 BurstRun 的 5.43 倍。

这说明当前任务规模和实现中，五段调度链没有带来净加速。它不说明 Job 或 Burst 不适用，也不能单独证明主线程结算或某个 Job 是最大瓶颈。共同的参数准备和主线程扫描都包含在总 Step 中，具体比例仍需分段量化。

这些是本机、首轮负载的 CPU 模拟数据。没有测原始托管 SoA、Physics、渲染或整个游戏帧，也没有建立跨硬件结论。首轮默认调用为 Schedule；阶段收尾后默认 Run，仍没有自动阈值切换或批次调优。

## 复跑与后续结果保存

### 构建前提

1. 为目标平台生成并同步当前 HybridCLR 数据。编辑器入口 `HotUpdateBuilderTool.GenerateAllAndSyncDlls()` 会执行 Generate All 并同步 DLL；已有基线下仅修改兼容的热更测试代码时，可使用 `BuildAndCopyHotUpdateDlls()` 后重建内容。
2. 完整构建 Addressables 内容。测试仍通过 Bootstrap 加载真实热更 DLL；本地内容参数只替换资源来源，不跳过加载流程。
3. 构建 Windows IL2CPP Player，性能对照使用非 Development、Release 配置，关闭自动连接 Profiler及 Deep Profiling。
4. Build Settings 仅启用 `Assets/_HotUpdate/Scenes/BootStrapScene.unity`。SystemSandbox 已在 Scenes 组登记为 Addressables，完整路径为 Address，带 HotUpdateScene 与 Scene 标签。
5. 可将 Player 输出到 `BenchmarkBuild/BloodParticleLab/BloodParticleBenchmark.exe`。这是后续复跑建议路径，不是当前已经存在的二进制。

### PowerShell 复跑示例

完成上述构建后，在项目目录运行以下示例。它将报告和日志写入 BenchmarkResults，避免使用 Unity 临时目录：

```powershell
$projectRoot = 'D:\UnityProjects\_plus'
$player = Join-Path $projectRoot 'BenchmarkBuild/BloodParticleLab/BloodParticleBenchmark.exe'
$outputDirectory = Join-Path $projectRoot 'BenchmarkResults/BloodParticleLab'
New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
$runId = 'blood-' + (Get-Date -Format 'yyyyMMdd-HHmmss')
$reportPath = Join-Path $outputDirectory ($runId + '.json')
$logPath = Join-Path $outputDirectory ($runId + '.log')
$playerArguments = @(
    '-batchmode', '-nographics', '-bloodParticleBenchmark',
    '-bloodParticleBenchmarkOutput', ('"' + $reportPath + '"'),
    '-benchmark', '-benchmark-role', 'host', '-benchmark-focus', 'host',
    '-benchmark-run-id', $runId,
    '-benchmark-content-root', ('"' + (Join-Path $projectRoot 'ServerData/StandaloneWindows64') + '"'),
    '-benchmark-result-root', ('"' + (Join-Path $outputDirectory 'Runtime') + '"'),
    '-logFile', ('"' + $logPath + '"')
)
$process = Start-Process -FilePath $player -ArgumentList $playerArguments `
    -WorkingDirectory $projectRoot -WindowStyle Hidden -Wait -PassThru
if ($process.ExitCode -ne 0) { throw "Player exited with code $($process.ExitCode). See $logPath" }
Write-Output $reportPath
Write-Output $logPath
```

现有 `-benchmark` 参数用于启用项目的本地资源加载能力。血粒子测试在 HotFixEntry 进入大厅前接管流程，不会因此启动双端怪物基准。

功能验证使用 `-bloodParticleReplay`，资源对照使用 `-bloodParticleBootstrapOnly`，等待退出的诊断附加 `-bloodParticleWaitBeforeExit`。资源残留对照应使用相同的 Development 构建和诊断开关，不能以 Release 不报警作为修复证据。

新一轮应核对报告中的 development、profilerEnabled、jobWorkers、rounds、ballisticWindowSteps 与 scope，并检查 PASS 日志、退出码及原始 stepTicks 是否完整。BenchmarkResults 已被 gitignore 排除；需要长期追踪时，应另将选定的原始数据和汇总归档到可版本控制的位置，并记录源码版本与执行条件。

## 后续工作顺序

1. 分段量化已完成，结果见后续报告。现有粗粒度 Marker 保留，并新增可选 Stopwatch 区间以区分准备和 Run 或 Schedule；计时开关的扰动通过成对采样记录。Complete 中可能由主线程实际执行任务。
2. 执行策略已确定为当前沙盒默认同步 Burst Run，包含已完成的原生结算扫描，显式保留调度与原扫描对照，本学习阶段已收尾。分块计数已归档，不继续扩展并行筛选或批次调优。
3. 最终版本已在 Editor 沙盒与 Player 回放、基准中复验，并归档原始报告和源码快照。后续改动继续保持相同的回放和量化方法。
4. 将 Bootstrap 资源卸载残留作为独立问题继续追踪。进一步定位每个原生块需要更完整的 UnityPlayer 符号或更小的资源复现，不应通过随意更换粒子分配器来掩盖提示。

当前学习阶段的代码约定继续适用：按小模块推进，解释计算发生的时机，展示修改前后的结构，保留已有学习注释，Schedule 保持位置参数写法。
