# Job/Burst 进阶 02：通过数据分区组织并行计数

日期：2026-11-29。本次只实现稳定并行筛选的第一阶段，不接入 World.Step，不替换已经验证的串行原生扫描。

收尾状态：该方向缺少当前性能需求，已停止扩展。分块计数源码已从 Assets 移出，完整保存在[实验源码](BloodParticleLab_Results/ResolveBlocks/BloodParticleResolveBlockCountJob.cs.txt)；此前的 30 组 Editor 验证保留为历史实验记录。文中的类名与调用示例描述当时实验，当前工程不再编译该类型；如需重做实验，应先恢复此源码到 AOT 程序集。当前默认实现与最终结论见[阶段验收](BloodParticleLab_JobBurst阶段验收.md)。

## 解决的问题

串行扫描用一个 expiredCount，同时表示过期数量和下一个输出位置。多个 worker 共享递增这个变量会发生竞态；原子递增可以分配唯一位置，但追加顺序取决于执行顺序，不能直接满足有序行号契约。

改用三阶段算法：分块计数 → 前缀和分配输出区间 → 各块写入行号。本课先实现分块计数。

## 修改前后对照

| 项目 | 现有串行扫描 | 本课分块计数 |
|---|---|---|
| 一次 Execute | 扫描全部粒子 | 扫描一块粒子 |
| 接口 | IJob | IJobParallelFor |
| 计数器 | 整个扫描的一对局部变量 | 每块各有一对局部变量 |
| 输出 | 一份汇总和有序过期行号 | 每块一份汇总，暂不生成行号 |
| 结构变化 | 扫描后由 World 回收 | 本阶段没有回收操作 |

新入口：`BloodParticleResolveBlockCountJob`。BlockCounts 复用现有 BloodParticleResolveSummary 格式，但每项只代表对应块，不是全体粒子的汇总。

## 范围划分

调用者根据 Count 和正整数 RowsPerBlock 计算块数，分配对应数量的 BlockCounts：

```csharp
int blockCount = (count + rowsPerBlock - 1) / rowsPerBlock;
```

每次 Execute(block) 扫描 `[start,end)`：

```csharp
int start = block * RowsPerBlock;
int end = math.min(start + RowsPerBlock, Count);
```

8 行、每块 3 行时，三块分别检查 [0,3)、[3,6)、[6,8)。min 负责截断最后一块。Count 为零时块数为零，没有 Execute 调用和块结果。

所有行都属于且仅属于一个块：行 row 对应块编号 row / RowsPerBlock。它们在稳定布局下覆盖完整的 [0,Count)。

## 为什么可以并行

块之间共享的输入列全部只读。局部计数器属于本次 Execute，不共享。每块仅写 BlockCounts[block]，不同块没有重叠的输出位置，也不会覆盖任何块的输入。

因此，块的执行先后不影响结果。不需要共享计数器、原子累加或关闭并行写入范围检查。调用者必须保证输入准备完成、扫描期间不搬行，且输入与输出的存储按此设计分别分配。

逻辑上独占元素不代表物理上独占缓存行；缓存行与伪共享属于后续需要独立测量的性能问题。这里先建立逻辑正确性。

## 两种粒度不能混淆

```csharp
job.RowsPerBlock = 128;
job.Schedule(blockCount, 1).Complete();
```

RowsPerBlock 是算法分区：每次 Execute 检查 128 颗粒子。

Schedule 的第二个参数是调度批次大小，单位是本 Job 的 Execute 迭代，即块。两者决定不同层面的粒度。4096 颗粒子、每块 128 颗，意味着 32 次 Execute；不意味着创建 32 个线程，也不保证每块绑定固定 worker。

## 本次验证

使用 Unity MCP 在 Editor 执行独立检查：Count 为 0、1、8、129、4096，RowsPerBlock 为 3、128；分别运行 Run、Schedule 批次 1、Schedule 批次 4，共 30 组。

预期结果按每行所属块 `row / rowsPerBlock` 逐行累加，检查 Job 的范围划分和块输出，包含负寿命的 Sword 豁免。8 行的指定示例，过期行为 [0,2,6,7]，归位行为 [3]；每块过期数为 [2,0,2]，归位数为 [0,1,0]。

全部通过；Unity 源码编译检查无错误。验证代码和结果分别保存在 `BloodParticleLab_Results/ResolveBlocks/validate-counts.cs.txt` 与 `editor-count-validation.json`。

这里只证明 Editor 下的逻辑正确性。没有重建 Player，没有测量新 Job 的性能，也没有判断它优于串行扫描。后续三阶段算法接完整后，再做 Player 对照。

## 下一小块

从过期数 [2,0,2] 推导独占起点 [0,2,2]，三个块的输出区间分别为 [0,2)、[2,2)、[2,4)。区间的长度来自本课的统计结果；执行顺序不决定输出位置。

前缀和与第二次扫描写入会增加实际工作量、临时存储和依赖。并行算法的正确性与是否更快需要分别验证。
