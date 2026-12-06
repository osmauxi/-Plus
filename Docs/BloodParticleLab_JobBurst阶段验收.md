# BloodParticleLab Job Burst 阶段验收

## 最终收尾结论（2026-11-29 更新）

独立血粒子沙盒的 Job/Burst 迁移阶段已通过，包含后续的原生结算扫描。当前保留经过验证的实现，并结束分块并行筛选方向的扩展。以下当前结论优先于后文的首轮历史记录。

| 项目 | 最终状态 |
|---|---|
| 数据 | World 持有 Native 粒子列和可复用输出，负责 Dispose |
| 默认运动与寿命 | 五个 IJobParallelFor 通过同步 Burst Run 执行 |
| 默认结算 | BloodParticleResolveScanJob 同步扫描，输出归位总数和有序过期行号 |
| 回收与状态提交 | 扫描完成后由 World 倒序回收，维护行槽映射、句柄代数和阶段状态 |
| 调度对照 | 保留显式 Schedule 依赖链；Step 返回前 Complete |
| 原扫描对照 | useResolveScan=false 保留原热更扫描，用于同一 Player 受控比较 |
| 分块计数 | 源码与验证记录已归档为教学实验，已移出 Assets 运行时程序集 |

最终默认构造调用仍为 `new BloodParticleWorld(capacity, groundHeight, captureRadius)`，两个可选参数 runJobsSynchronously、useResolveScan 均为 true。粒子运动公式、原有学习注释和 World 的 GBK/LF 编码保留。

### 收尾核验与被测版本关系

本次没有修改运行时计算逻辑。与 ResolveScan Player 被测快照核对的 20 份源码与配置文件中，四份 C# 仅有注释和空白差异，其余逐字节一致。未接入的分块计数类型已移出运行时，保留的实现仍对应 ResolveScan 原生基线。

本次 Unity 编译检查无错误；默认 Editor 回放两轮各 450 Tick，均为 D5CAD392。原生扫描验证通过 32 组回收案例和 450 Tick 成对回放；反射确认两个默认参数为 true、分块实验类型已不存在于运行时程序集，场景未修改。

本次复算既有 Release IL2CPP Player 报告，168 组、84,528 个 Step 样本的均值和校验检查通过。三个 Burst 模式在各负载中结果一致。此前默认 Player 回放两轮均为 2360B998，首次命中 Tick 312、首次命中后存活 153、总命中 162、最终活跃 0、空闲 4096。

本次没有重新构建或运行 Player；沿用源码核对支持的既有 Player 数据，不把本次 Editor 检查称为新的 Player 验证。

### 最终性能证据

下表为同一 Release IL2CPP Player 内的对照，单位 ms/Step，取六个轮均值的中位数。两列均使用相同的同步 Burst 运动，仅结算实现不同。

| 负载 | 原热更扫描 | 当前原生扫描 |
|---|---:|---:|
| GameplayReplay，峰值 162 | 0.010505 | 0.005621 |
| Ballistic，4096 | 0.249578 | 0.031430 |
| Orbit，4096 | 0.321341 | 0.111718 |

当前同步路径在这些负载中仍优于五段 Schedule 对照。结果说明当前执行策略合理，不构成继续增加并行阶段的依据。数据只覆盖 World.Step；不含渲染、Unity Physics、整帧、跨硬件或大规模密集回收性能。

### 生成代码观察

本次通过与 Burst Inspector 相同的查询入口，查看实际 Lifetime Job producer 的优化后汇编，目标为 X64_SSE2 和 AVX2，安全检查关闭，非调试优化。仅克隆编译选项，没有修改全局设置或生产算法。

两个目标的粒子算术段均采用标量浮点指令。AVX2 输出中可见 vsubss、vmulss、vmaxss，以及每颗粒子的状态分支和循环索引递增。它们对应扣寿命、计算尺寸衰减和尺寸下限。

这里 ss 表示标量单精度；使用 xmm 寄存器或带 v 前缀，不等于同时计算多颗粒子。此样本没有显示粒子算术被打包成多元素 SIMD。观察支持“Burst 编译、并行执行、向量化需要分别确认”，不证明某一个分支是唯一限制原因，也不等同于直接反汇编 Player 二进制。

### 验收范围与独立遗留

阶段完成条件是：核心计算可进入 Burst，Native 生命周期和结构提交边界明确，功能可回放，实际 Player 可运行，有受控性能证据支持默认策略。以上均已满足。

Bootstrap/Addressables 退出时的已知 JobTempAlloc 残留独立保留；本次没有修复或重新归因。GC 分配计数未采样，不宣称零 GC。Player 画面与 Physics、正式游戏接入、ECS/GPU、进一步并行筛选和五段循环融合均不在本次收尾范围。

最终证据入口：

- [原生扫描与 Player 数据](BloodParticleLab_JobBurst进阶01_扫描与结构提交.md)、[ResolveScan 原始报告与复算脚本](BloodParticleLab_Results/ResolveScan/)。
- [本次源码核对](BloodParticleLab_Results/Closure/current-source-check.json)、[默认回放与结算验证](BloodParticleLab_Results/Closure/editor-validation.json)。
- [生成代码查询选项](BloodParticleLab_Results/Closure/lifetime-inspection.json)、[SSE2 汇编](BloodParticleLab_Results/Closure/Lifetime-X64_SSE2.asm.txt)、[AVX2 汇编](BloodParticleLab_Results/Closure/Lifetime-AVX2.asm.txt)。
- [分块计数的归档说明](BloodParticleLab_JobBurst进阶02_分块计数.md)与[实验源码和验证记录](BloodParticleLab_Results/ResolveBlocks/)。

## 首轮验收历史记录

以下保留首轮的实现、三模式数据和当时结论。该轮尚未迁移结算扫描，不能用其“结算仍在主线程”描述当前版本。

验收日期：2026-11-29。范围：独立沙盒的 SoA Native 数据、Job 计算入口、Burst 编译、生命周期边界、固定回放与 Player CPU 对照。

后续学习说明：首轮之后完成了[进阶 01：扫描与结构提交](BloodParticleLab_JobBurst进阶01_扫描与结构提交.md)，增加原生结算扫描及新旧路径对照，最终状态见本文开头。后面的历史数据保留原口径。

本学习阶段已通过。当前 World 和默认功能回放采用同步 Burst Run；五段并行调度保留为显式可选路径和基准对照。结算扫描没有在这次收尾中迁移，也没有追加动态阈值、执行后端框架或批次调优。

## 最终执行策略

首轮比较与后续分段量化都表明，当前沙盒负载下同步 Burst 更合适。结算的大规模扫描仍有优化空间，但当前阶段可以在保持现有算法和职责边界的条件下收尾。

本次代码只修改三个调用点：

| 位置 | 修改前 | 修改后 |
|---|---|---|
| World 构造函数 | runJobsSynchronously 默认 false | 默认 true |
| Replay.Validate | runJobsSynchronously 默认 false | 默认 true |
| 基准的 BurstJobs World | 省略执行参数，依赖默认 false | 显式传 false |

普通调用现在选择同步执行：

```csharp
new BloodParticleWorld(4096, 0f, 6.5f);
```

需要对照并行调度时，明确选择：

```csharp
new BloodParticleWorld(4096, 0f, 6.5f, false);
```

Job 定义、NativeArray 与 Burst 编译入口均保留。Run 在当前线程完成计算；Schedule 路径仍按原来的五段依赖链执行，并在 Step 内 Complete。两条路径都保留同一套参数和数学公式。

默认参数会由 C# 编译器填入调用点，因此本次重新编译了全部热更 DLL。基准的第三个 World 必须显式传 false，否则修改默认值后，名为 BurstJobs 的测试也会变为同步 Run。

原有学习注释全部保留，World.cs 仍为 GBK 编码。普通沙盒的 Lab.Awake 仍使用三个参数的构造调用；运行时已确认它创建了同步执行的 World。

## 最终验证方法

1. Unity 源码编译检查通过；反射检查 World 与 Replay.Validate 的默认参数均为 true。
2. 运行 Editor 的 SystemSandbox，确认真实 Lab 内 World 为同步模式，再启动现有 F6 回放入口。
3. 回放完成后退出 Play Mode，检查最终粒子数量、校验值、容量与控制台错误。
4. 更新热更 DLL 与 Addressables 内容，复用上轮 Release IL2CPP Player。本次没有修改原生 Job 或 AOT 接口，核对的八份 AOT 文件与上轮源码哈希一致。
5. Player 先运行默认 -bloodParticleReplay，再运行 -bloodParticleBenchmark；两个进程顺序执行，均使用本地构建内容，不经过大厅或双端怪物基准。
6. 性能基准关闭分段计时和 Profiler 录制，保持三种模式、七种负载、六轮及弹道 128 Tick 窗口设计。

本次没有重建 IL2CPP 本体。原生基线构建记录位于 [StepPhases 构建摘要](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/StepPhases/build-summary.json)，本次使用的 EXE、GameAssembly 与 Burst 原生库哈希记录在最终清单中。实际运行的是新编译的热更代码。

## 功能验证结果

| 项目 | Editor 真实沙盒 | Player 默认回放 |
|---|---|---|
| 执行选择 | Lab 内已确认同步 Run | Validate 默认同步 Run |
| 完整回放 | 450 Tick | 两轮各 450 Tick |
| 校验值 | D5CAD392 | 两轮均为 2360B998 |
| 蓄力与剑粒子峰值 | 三级，162 | 三级，162 |
| 首次命中 Tick | 312 | 312 |
| 首次命中后剩余剑粒子 | 153 | 153 |
| 总命中 | 162 | 162 |
| 最终活跃与空闲 | 0 / 4096 | 0 / 4096 |
| 容量丢弃 | 0 | 0 |

Editor 场景回放期间控制台无错误，结束后场景保持未修改状态。Player 默认回放和性能基准退出码均为 0。

三模式基准预热中的两轮功能验证也全部通过。CSharpRun 的玩法回放校验值为 14C43B98，BurstRun 与 BurstJobs 均为 2360B998；分别验证同模式重复一致，不强制跨编译路径的浮点位模式相同。

## 收尾性能对照

环境为 Windows 非 Development IL2CPP Player，CPU i9-14900HX，31 个 Job worker；采用 -batchmode -nographics。以下单位为 ms/Tick，取六个轮均值的中位数。

| 负载 | 粒子数 | CSharpRun | BurstRun | BurstJobs |
|---|---:|---:|---:|---:|
| GameplayReplay | 峰值 162 | 0.009479 | 0.008244 | 0.052461 |
| Ballistic | 162 | 0.011824 | 0.010433 | 0.055254 |
| Ballistic | 1024 | 0.073065 | 0.065370 | 0.153249 |
| Ballistic | 4096 | 0.263165 | 0.228393 | 0.327373 |
| Orbit | 162 | 0.016113 | 0.013449 | 0.082680 |
| Orbit | 1024 | 0.092455 | 0.078961 | 0.137455 |
| Orbit | 4096 | 0.353615 | 0.304752 | 0.334684 |

本轮同条件完整回放中，BurstJobs 耗时约为 BurstRun 的 6.36 倍，支持当前沙盒选择同步执行。这是三条执行路径在同轮中的比较；不要将本轮与上轮的绝对数字差异当作算法优化收益。

共 126 组、21 个负载和模式组合、63396 个计时 Tick。同一组合的六轮校验值一致，原始样本重新计算的均值与报告一致。上述数据仅覆盖 World.Step，包括主线程结算；不包括发射、脚本碰撞、哈希、Physics、渲染和整帧成本。

## 阶段完成边界

本阶段完成了 Native 数据所有权、五块计算的 Job 化、Burst 实际执行验证、依赖与同步边界、固定回放、Player 兼容性、受控性能比较、分段成本解释及默认执行策略的选择。原始证据和被测源码快照均已归档。

以下事项独立保留，不作为本学习阶段的未完成项：

- Bootstrap 的 Addressables 卸载残留仍未修复；已有无粒子 World 的对照复现，本次没有宣称解决资源层问题。
- GC 分配字节未测量，当前 IL2CPP 的对应 API 未实现；不宣称零 GC。
- 本轮实际场景验证在 Editor 完成，Player 执行的是核心固定回放和 CPU 基准；Player 的画面、Unity Physics 碰撞、整帧预算及跨硬件表现没有纳入本次验收。
- 将成型统计与到期识别的扫描交给同步 Burst IJob，是后续可选优化；本次仍由主线程执行原有结算与回收。
- ECS、GPU 模拟、正式游戏接入及自动执行阈值属于后续任务。

## 归档与复跑

最终资料位于 `Docs/BloodParticleLab_Results/FinalAcceptance`：

- [验收清单](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/FinalAcceptance/manifest.json)：默认路径、原生基线复用、二进制哈希与报告 SHA256。
- [Editor 场景结果](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/FinalAcceptance/editor-scene.json)和[Player 默认回放记录](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/FinalAcceptance/replay-validation-output.txt)。
- [性能汇总](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/FinalAcceptance/performance-summary.csv)、[原始样本 GZip](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/FinalAcceptance/benchmark.json.gz)与[检查结果](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/FinalAcceptance/validation.json)。
- [源码哈希](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/FinalAcceptance/source-hashes.json)与[源码快照](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/FinalAcceptance/source-snapshot.zip)：记录包含未提交修改的被测模块，不只依赖 Git HEAD。
- [Player 预热和基准输出](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/FinalAcceptance/benchmark-validation-output.txt)、[启动参数](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/FinalAcceptance/benchmark-arguments.txt)及[复算脚本](/D:/UnityProjects/_plus/Docs/BloodParticleLab_Results/FinalAcceptance/Summarize.ps1)。

原始 JSON 和完整 Player 日志仍在 `BenchmarkResults/BloodParticleLab/FinalAcceptance`，该目录被 gitignore 排除；正式归档保留无损压缩的原始报告与筛选后的验证日志。压缩报告已经解压并比对 SHA256。

复跑默认行为使用 -bloodParticleReplay；复跑三模式对照使用 -bloodParticleBenchmark，不附加 -bloodParticlePhaseTimings。修改 AOT Job、原生接口或需要新 AOT 泛型实例时，应重新生成 HybridCLR 基线并重建 Player；本次兼容的热更调用点变化复用了既有原生本体。
