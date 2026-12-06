# BloodParticleLab Step 分段量化记录

本次完成 World.Step 的分段测量，没有修改粒子公式、64 的批次参数、五个 Job 的依赖链或普通沙盒的默认执行方式。主线程结算扫描已经成为大规模负载中可直接定位的主要成本；小规模调度路径的阻塞则主要集中在 Complete 区间。

后续状态：[阶段最终验收](/D:/UnityProjects/_plus/Docs/BloodParticleLab_JobBurst阶段验收.md)已完成，当前默认执行方式已改为同步 Run。本文保留分段测量当时的代码和数据口径，原有分段源码快照不覆盖。

本次原始样本已经归档，与[首轮迁移和性能记录](/D:/UnityProjects/_plus/Docs/BloodParticleLab_JobBurst迁移现状与测试记录.md)中已经不可用的 Temp 样本分开保存。样本生成的 UTC 时间和源码身份见[归档清单](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/StepPhases/manifest.json)。

## 修改前的测量边界

此前有四个粗粒度 Marker：

```text
BloodParticle.Step
  PrepareAndSchedule：准备 Job、提交任务，或者直接 Run 完成计算
  Complete：保证整条依赖链完成
  Resolve：成型统计、寿命到期检查、实际回收、阶段推进
```

同步路径的 Run 被包含在 PrepareAndSchedule 中，所以这个 Marker 的耗时不能直接解释为“准备与提交开销”。同时，现有代码是准备一个 Job 后立即执行或提交，再准备下一个 Job。为了测量而先把五个 Job 全部准备好，会改变任务启动与主线程准备的重叠关系。

## 修改后的四段计时

[BloodParticleWorld.cs](/D:/UnityProjects/_plus/Assets/_HotUpdate/Scripts/GameProcess/Player/Control/Tests/BloodParticleWorld.cs) 新增一个内部 StepTimings 值类型，以及 MeasureStepTimings 和 LastStepTimings。开关默认关闭，普通沙盒不会调用新增的 Stopwatch 计时器，但仍有新增条件分支；关闭组也是这份修改后的代码，不是未插入测量代码的旧版二进制。

开启开关后，累计以下时间区间：

| 字段 | 计时范围 |
|---|---|
| PrepareTicks | UpdateSwordPose 与五个 Job 的参数准备，按原有交错顺序累计 |
| ExecuteOrScheduleTicks | 五次 Run 或五次 Schedule 调用所经历的时间 |
| CompleteTicks | 最终 Complete 调用区间 |
| ResolveTicks | 成型计数、到期扫描、实际回收及剑阶段推进 |

计时的基本形式如下，五段准备窗口分别累计，执行顺序保持原样：

```csharp
if (measure)
{
    long now = Stopwatch.GetTimestamp();
    prepareTicks += now - phaseStart;
    phaseStart = now;
}

// 原来的 Run 或 Schedule 调用。

if (measure)
{
    long now = Stopwatch.GetTimestamp();
    executeOrScheduleTicks += now - phaseStart;
    phaseStart = now;
}
```

这些是主线程观察到的墙钟区间，不是所有 worker 的 CPU 工作时间总和。Schedule 返回后，worker 可能与后续准备工作同时执行。Complete 还可能由调用线程参与执行任务，因此不能将该区间全部称为“空等 worker”。[Unity Complete API 说明](https://docs.unity3d.com/2022.3/Documentation/ScriptReference/Unity.Jobs.JobHandle.Complete.html)

完整 Step 仍由外层 Stopwatch 独立计时。四段之外还有方法进入退出、记录 LastStepTimings 和计时收尾等时间，报告将完整 Step 减去四段之和记为 Unattributed。它保留差额，不把完整耗时强行分配给某个算法。

本次没有调用 GC.GetAllocatedBytesForCurrentThread，也没有修改现有学习注释。World.cs 保持 GBK 编码。

## 成对测试设计

[BloodParticlePlayerBenchmark.cs](/D:/UnityProjects/_plus/Assets/_HotUpdate/Scripts/GameProcess/Player/Control/Tests/BloodParticlePlayerBenchmark.cs) 在收到 `-bloodParticlePhaseTimings` 时，为每个模式、每个负载和每轮测试增加成对的两次采样：

1. 关闭分段计时，只记录完整 Step。
2. 开启分段计时，同时记录完整 Step 和四段原始 Tick。

两次使用相同输入，均从重置后的 World 开始。每轮反转模式顺序，也反转计时开关的先后顺序。校验值必须与同一模式的其他轮次和另一种计时条件一致。

环境为 Windows IL2CPP Release Player，非 Development；使用 `-batchmode -nographics`，Player Profiler 录制关闭。CPU 为 i9-14900HX，32 个逻辑处理器，31 个 Job worker。计时器频率为每秒 10000000 Tick，配对调用中位开销为 1 Tick，即 0.0001 ms。

保留原来的三种模式与七种负载：CSharpRun、BurstRun、BurstJobs；完整回放以及 162、1024、4096 粒子的弹道和环绕。完整回放为 450 Tick，162 是峰值；合成负载保持固定活跃粒子数，采集 512 Tick，弹道采用四个 128 Tick 窗口。发射、脚本碰撞、哈希、报告构建、Physics 和渲染仍在计时范围之外。

六轮共得到 `7 × 3 × 6 × 2 = 252` 组记录，合计 126792 个计时 Tick。三种模式都通过两轮完整功能回放；126 对采样的校验值全部匹配；原始分段长度、非负性和区间总长检查均通过。Player 退出码为 0，Release 构建为 0 错误、0 警告。

## 分段结果

以下单位均为 ms/Tick，使用六轮全部样本的平均值，各段与其他开销可以相加得到完整 Step。它与首轮文档的“六个轮均值的中位数”口径不同。

| 阶段 | 完整回放 BurstRun | 完整回放 BurstJobs | 环绕 4096 BurstRun | 环绕 4096 BurstJobs |
|---|---:|---:|---:|---:|
| 准备 | 0.003089 | 0.004364 | 0.001616 | 0.001929 |
| Run 或 Schedule | 0.003665 | 0.002921 | 0.107429 | 0.002698 |
| Complete | 0.000227 | 0.046988 | 0.000205 | 0.098678 |
| 主线程结算 | 0.006475 | 0.010247 | 0.234901 | 0.248456 |
| 其他计时范围 | 0.000492 | 0.000981 | 0.000494 | 0.000700 |
| 完整 Step | 0.013948 | 0.065501 | 0.344644 | 0.352460 |

4096 粒子弹道的 BurstRun 完整 Step 为 `0.298916 ms`，其中结算为 `0.266894 ms`，约占 89.3%；4096 粒子环绕的 BurstRun 结算约占 68.2%。完整回放的 BurstJobs 则约有 71.7% 的主线程时间位于 Complete 区间。

全部 21 个负载和模式组合的均值、中位数、P95、开销差额、校验值以及原始样本均可从[分段汇总 CSV](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/StepPhases/phase-summary.csv)和原始报告复核。

## 计时开关的影响

分段数据带有测量成本。下面同时列出关闭组与开启组的完整 Step，单位仍为六轮样本均值的 ms/Tick：

| 负载与模式 | 关闭分段计时 | 开启分段计时 | 开启除以关闭 |
|---|---:|---:|---:|
| 完整回放 BurstRun | 0.011149 | 0.013948 | 1.25 |
| 完整回放 BurstJobs | 0.069508 | 0.065501 | 0.94 |
| 环绕 4096 BurstRun | 0.339917 | 0.344644 | 1.01 |
| 环绕 4096 BurstJobs | 0.356747 | 0.352460 | 0.99 |

小规模同步回放增加约 0.002799 ms，约 25%，所以不能把开启计时的结果当作原有路径的真实速度。

部分调度组开启后反而更快。差额混合了计时开销、调度重叠的扰动和系统噪声；不能将负差解释成“计时免费”或“算法已经优化”。真实路径的速度比较应优先看关闭组；开启组用于理解时间分布。没有从这些值精确反推出纯计时器成本或每个 worker 的计算量。

## 结论与下一步边界

大规模负载中，主线程 Resolve 扫描是已经确认的主要成本。固定人口的合成负载设置了很长的寿命，期间没有到期粒子，因此该成本主要体现两次逐行遍历和检查，不是 swap-back 实际搬移很贵。CSharpRun 与 BurstRun 的结算时间也接近，这段热更控制代码并未随运动 Job 一起被 Burst 编译。

小规模调度路径的大部分阻塞集中在 Complete，而五次 Schedule 调用本身只占较小比例。进一步区分依赖处理、worker 计算、唤醒和主线程协助执行，需要 worker 时间线；本次数据不能将它们逐项分离。

本步只完成测量，没有合并 Job、修改回收算法或切换默认路径。阶段收尾可以据此明确当前沙盒采用同步 Burst，再做最终复验；无需为了结束学习阶段继续扩大优化范围。

如果继续练习大规模优化，明确的单模块候选是：将成型统计与到期识别的只读扫描交给一个同步 Burst IJob，实际逆序回收、Slot 映射和空闲栈修改仍由主线程完成。这个候选尚未实施，也没有预设加速幅度。

## 原始数据与复算

本次 Player 位于 `BenchmarkBuild/BloodParticleLab/BloodParticleBenchmark.exe`。未压缩原始报告和完整 Player 日志位于 `BenchmarkResults/BloodParticleLab/StepPhases`；两者均不依赖 Temp，但被 gitignore 排除。

正式归档位于 `Docs/BloodParticleLab_Results/StepPhases`：

| 文件 | 用途 |
|---|---|
| [phase-timings.json.gz](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/StepPhases/phase-timings.json.gz) | 原始逐 Tick 报告的无损压缩副本 |
| [phase-summary.csv](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/StepPhases/phase-summary.csv) | 21 个组合的汇总统计 |
| [validation.json](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/StepPhases/validation.json) | 252 组、126 对、126792 Tick 以及区间检查结果 |
| [validation-output.txt](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/StepPhases/validation-output.txt) | 从 Player 日志筛出的基准和功能验收行，不是完整日志 |
| [build-summary.json](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/StepPhases/build-summary.json) | 构建结果、脚本后端与编译配置 |
| [manifest.json](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/StepPhases/manifest.json) | UTC 时间、Git HEAD、报告 SHA256 与归档说明 |
| [source-hashes.json](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/StepPhases/source-hashes.json) | 被测模块源码与关键配置的字节哈希 |
| [source-snapshot.zip](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/StepPhases/source-snapshot.zip) | 被测血粒子源码与关键配置的快照，包含未提交修改 |
| [Summarize.ps1](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/StepPhases/Summarize.ps1) | 由原始数据检查配对、时间区间并生成汇总的脚本 |
| [launch-arguments.txt](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/StepPhases/launch-arguments.txt) | 本次完整启动参数 |

压缩副本已解压校验，字节 SHA256 与原始报告相同。源码 ZIP 是该模块的范围快照，不能替代整个 Unity 工程或完整构建环境；源码身份应结合清单中的路径、哈希和快照判断，不能只看 Git HEAD。

复算时，将 GZip 解压为 `phase-timings.json`，与 `Summarize.ps1` 放在同一分析目录后运行脚本。复跑 Player 时，沿用首轮文档中的本地资源参数，并同时传入 `-bloodParticleBenchmark -bloodParticlePhaseTimings`，用 `-bloodParticleBenchmarkOutput` 指定新的报告文件。普通性能对照不传分段参数，仍只生成关闭组。
