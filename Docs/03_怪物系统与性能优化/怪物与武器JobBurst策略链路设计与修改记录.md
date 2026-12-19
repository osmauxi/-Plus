# 怪物与武器 Job/Burst 策略链路设计与修改记录

> 创建时间：2026-12-06  
> 状态：方案设计完成，待按阶段实施  
> 关联前置文档：
> - [怪物三阶段执行后端与可变Slot迁移方案.md](怪物三阶段执行后端与可变Slot迁移方案.md)
> - [怪物整体性能优化清单与AOT迁移规划.md](怪物整体性能优化清单与AOT迁移规划.md)
> - [武器与子弹SoA迁移规划与量化.md](武器与子弹SoA迁移规划与量化.md)
> - [Gameplay统一Tick阶段架构.md](../01_核心架构与基础设施/Gameplay统一Tick阶段架构.md)

---

## 1. 文档目标与粒子沙盒方法论迁移

本文档用于统一记录**怪物模拟（Monster）**与**武器弹丸（Weapon/Projectile）**两部分的 `ManualNativeSoABurst` 策略设计、内存契约、阶段修改记录与双端压测验收数据。

在前置粒子沙盒实验中，项目已经验证并沉淀了在 **HybridCLR + IL2CPP + Burst** 架构下落地 Job/Burst 的核心工程准则（沙盒实验代码已完成使命并从正式仓库移除），本方案直接复用这 6 条准则：

1. **AOT 计算内核 / HotFix 编排边界**：所有 `[BurstCompile]` Job 结构体及跨层共享的非托管值类型必须位于 `AOT_Core`（`Assets/_AOT/Scripts/Core/`）；`HotFix.Gameplay` 负责房间/服务生命周期、持久容器持有、参数装配、调度同步与主线程业务副作用提交。
2. **持久所有权与临时借用分离**：`Allocator.Persistent` 的 `NativeArray<T>` / `NativeReference<T>` 由后端或房间级容器统一持有并在 `EndRoom` / `Dispose` 确定性释放；Job 仅通过 `[ReadOnly]` / `[WriteOnly]` 借用本 Tick 切片，普通 Tick 内零原生内存分配。
3. **纯值计算与结构变化分离**：并行/批量 Job 内严禁修改集合长度、维护映射字典、触发 Unity Physics 或派发 C# 事件；任何改变集合结构的操作（如怪物 `CompactDead`、弹丸 `RemoveAtSwapBack`、分裂弹 `Add`）统一留在扫描完成后的主线程边界。
4. **无竞态标记 + 顺序扫描归约 + 倒序提交**：避免在 `IJobParallelFor` 中争抢共享计数器（如 `attackRequestCount++` 或 `expiredCount++`）；并行阶段只写每行独占槽位或 1 字节标记，随后用轻量串行 Burst `IJob` 汇总计数与升序索引，删除时按行号倒序执行 `SwapBack` 以保证剩余元素索引有效且顺序确定。
5. **有效前缀契约（免全量清零）**：输出缓冲（近战请求、过期弹丸索引、碰撞结果）构造时可使用 `UninitializedMemory`，每次仅通过 `NativeReference<int>`（或汇总结构）声明有效前缀 `[0..Count)`，不每帧清零整块容量。
6. **`BurstRun` 与 `BurstSchedule` 受控实测对照**：不预设多线程 `Schedule` 一定快于主线程同步 `Run`。不同规模（如常规房 64 怪 vs 尸潮压测 10024 怪；常规 30 弹丸 vs 高压 400 弹丸）调度唤醒开销占比不同，保留同步 `Run` 与并行 `Schedule` 开关，以真实 Release IL2CPP Player 数据决定默认执行策略或阈值，并用 `[BurstDiscard]` 探针确认原生 Burst 真正生效。

---

## 2. 当前基线链路与真实热点归因

### 2.1 全局固定 Tick 时间轴约束

`NetworkSimulationClock` 每个固定 Tick（30 Hz，预算 `33.333 ms`）严格按同步阶段顺序执行：

```text
PreSimulation     -> 动态地图（巡逻墙）
ActorSimulation   -> 玩家权威移动预测 + CommitShot（仅向 ProjectileWorld 追加新弹丸）
WorldSimulation   -> MonsterRoomRuntime.Tick（怪物占用快照、流场/密度、分离力、EntityTick、四叉树标脏）
PhysicsSync       -> Physics.SyncTransforms()（提交动态墙体碰撞体）
MeleeCombat       -> MonsterRoomRuntime.ResolveCombat（消费近战请求，执行 Unity Physics 检测）
CombatSimulation  -> WeaponRuntimeService.TickCombat（ProjectileSimulation.Tick + StormCloud + DamageArea）
PostSimulation    -> RoomFlowController（房间清怪与状态流转）
Replication       -> Monster CompactDead + PackActive + 本地完整帧/远端群组发送 + Weapon 表现帧分块发送
```

**跨阶段铁律**：任何在 `WorldSimulation` 或 `CombatSimulation` 内启动的 Job，必须在各自阶段的 `Tick()` 返回前调用 `Complete()`，绝不允许跨阶段悬空持有 `NativeArray` 读写锁。

### 2.2 怪物当前链路与瓶颈（`ManagedSoA` 基线）

当前 `MonsterRoomRuntime.Tick` → `MonsterSimulation.Tick` 链路：

```text
MonsterRoomRuntime.Tick (HotFix)
 ├─ MonsterPlayerTargetCapture.Capture + UpdateNavigationCells (<=4 名玩家)
 ├─ MonsterOccupancySnapshot.Build -> MonsterOccupancySnapshotKernel.Build (AOT C#)
 │   └─ 遍历 StorageCount：世界转局部格、统计 FineCellCounts、头插建立 3m 分离桶链表
 └─ MonsterSimulation.Tick (HotFix 策略实现)
     ├─ MonsterNavigationDensitySystem.Update (每 6 Tick，AOT DensityKernel)
     ├─ UpdateFlowField (按拓扑/玩家位移/Cost 窗口，AOT MultiSourceFlowField)
     ├─ MonsterSeparationSystem.Build -> SeparationKernel.BuildFromBuckets (AOT C#，遍历桶内与半邻域怪物对)
     ├─ RefreshFlowCellCache (流场版本变化时，HotFix 双重循环 70×70 = 4900 格)
     ├─ PrepareRecoveryCache (每 Tick！HotFix 遍历 10024 怪拷贝 _targetPositionScratch 并检查脱困格)
     └─ MonsterSimulationKernel.Tick (AOT C#)
         ├─ FlowTargetKernel.ResolveBatch (写 MonsterTargetResult[10024] 中间数组)
         └─ 逐怪循环：Stun -> Recovery -> TickAttack -> Navigation -> Separation -> MovementConstraint -> Integrate
```

**核心问题诊断**：
1. **残留热更解释器循环**：`PrepareRecoveryCache` 每 Tick 在 `HotFix.Gameplay`（Player 下为 HybridCLR 解释执行）遍历 10024 只怪物并逐个拷贝 `_targetPositionScratch`；`RefreshFlowCellCache` 在流场更新时于热更层遍历 4900 格。
2. **中间数组读写带宽浪费**：`FlowTargetKernel.ResolveBatch` 先向 `MonsterTargetResult[10024]`（约 200 KB）写入索敌结果，紧接着 `MonsterSimulationKernel` 再逐行读回，而该数组在内核外毫无消费者。
3. **AOT C# 标量未向量化/未并行**：10024 怪下 `WorldSimulation` 约 `4.2～4.6 ms/Tick`，其中 `EntityTick` 约 `2.2～2.4 ms`（含多次网格坐标变换与 `MovementConstraintKernel` 滑墙探测），其余约 `2.0 ms` 来自 `OccupancySnapshot`、`SeparationKernel`（密集区 $O(k^2)$ 怪物对距离开方）与热更准备逻辑。
4. **非 Blittable 字段阻碍整块拷贝**：`MonsterMetaData` 当前包含 `public bool IsActive;`，在 .NET/Unity 中含 `bool` 的结构体非 Blittable，无法直接通过 `NativeArray<MonsterMetaData>.Copy` 在托管数组与原生数组间整块 `memcpy`。

### 2.3 武器与弹丸当前链路与瓶颈（SoA 基线）

当前 `WeaponRuntimeService.TickCombat` → `ProjectileSimulation.Tick` 链路：

```text
ProjectileSimulation.Tick (HotFix，全程在热更程序集执行！)
 └─ for (i = _world.Count - 1; i >= 0; i--)
     ├─ Simulate(i, deltaTime)
     │   ├─ 寿命扣减、本帧最大位移计算
     │   ├─ 若未 SpawnChecked：TryInitialOverlap (Physics.OverlapSphereNonAlloc + 四叉树怪物窄相)
     │   └─ while (remaining > Epsilon && collisionCount <= 8)
     │       └─ TryCast:
     │           ├─ Physics.SphereCastNonAlloc (世界墙壁碰撞)
     │           └─ TryFindMonsterContact:
     │               ├─ MonsterSpatialIndex.EnsureBuilt (首颗子弹触发：HotFix 遍历 10024 怪拷贝位置 + AOT 建四叉树)
     │               ├─ MonsterQuadTreeKernel.QuerySweptCircle (写出 int[] _monsterCandidates)
     │               └─ HotFix 窄相循环：遍历候选 -> 查 EntityId -> Dictionary+HashSet 查 HasHit -> 扫掠圆求交
     │           └─ 若命中：ResolveContactCore (扣血/击杀、更新 HitSet、派发 SpecialEffect、穿透/反弹推进)
     └─ 若死亡：Read 快照 -> DispatchDestroyed -> RemoveAtSwapBack -> 回收 HashSet -> ReleaseProjectile -> Removed 事件
```

**核心问题诊断**：
1. **热路径完全处于 HybridCLR 解释层**：`ProjectileSimulation` 整个主循环、四叉树结果消费与窄相几何计算都在 `HotFix.Gameplay`。压测中仅约 98 颗平均活动弹丸即消耗 `2.67 ms/帧`，10024 怪聚集穿透峰值下 P95 达 `9.84 ms`、最大单帧达 `21.90 ms`。
2. **窄相内层高频托管字典与集合查找**：每颗子弹、每次穿透子步、对每个四叉树候选怪物都要调用 `_hitEntities.TryGetValue(projectileId, out HashSet<ulong>)` + `entities.Contains(entityId)`，既有哈希开销又保留托管对象池管理。
3. **四叉树查询与窄相两趟分离**：`MonsterSpatialIndex.EnsureBuilt` 先在热更层逐个拷贝 10024 个位置，查询时先把叶节点链表拍平写入 `_monsterCandidates[]`，再回到热更层二次遍历做圆扫掠求交。
4. **必须严守的玩法因果不变量**：
   - **倒序遍历与分裂弹隔离**：`MultiSplit` 在 `DispatchHit` 时向 `ProjectileWorld` 尾部 `Add` 新分裂弹；原实现靠 `i = Count - 1` 倒序遍历保证新分裂弹不在出生当帧被二次模拟，且死亡母弹 `SwapBack` 搬入的新弹也不会在本帧重复执行。
   - **同 Tick 击杀不鞭尸**：前序子弹击杀怪物 M 后，`MonsterWorld` 立即标记 `IsActive = false` 并从四叉树摘除，同 Tick 后续飞经同一路径的子弹必须穿过已死位置，不能在尸体上错误消耗穿透次数或提前销毁。

---

## 3. 怪物系统 `ManualNativeSoABurst` 策略设计

### 3.1 策略边界与生命周期扩展

保持 `MonsterRoomRuntime` → `IMonsterSimulationBackend` 的房间级策略分派不变（每 Tick 仅一次接口调用，不在逐怪循环内分派）：

```text
MonsterRoomRuntime
 ├── World : MonsterWorld（权威外部状态真相，保持与战斗/网络/表现层零破坏兼容）
 └── _simulation : IMonsterSimulationBackend (新增继承 IDisposable)
       ├── ManagedSoA            -> MonsterSimulation（冻结现有托管基线，仅将 Occupancy Build 内聚或按需执行）
       ├── ManualNativeSoABurst  -> MonsterNativeSoABurstBackend（新增：持久 Native 容器 + AOT Burst Jobs）
       └── EntitiesEcs           -> 预留第三阶段
```

关键边界改造：
1. **`MonsterMetaData` Blittable 化**：在 `MonsterWorldData.cs` 中将 `bool IsActive` 改为 `private byte _active;` 配合 `public bool IsActive { get => _active != 0; set => _active = value ? (byte)1 : (byte)0; }`。外部全部调用点零改动，同时使 `MonsterMetaData`、`MonsterMotionData`、`MonsterStatusData`、`MonsterAttackData`、`MonsterPresentationData` 全部满足 Blittable，支持单次 `NativeArray<T>.Copy` 整块 `memcpy`（10024 怪双向总拷贝约 `880 KB`，耗时约 `0.015 ms`）。
2. **`OccupancySnapshot` 按后端归属执行**：仓库全局检索确认 `MonsterOccupancySnapshot` 除 `MonsterSimulation` 外无任何外部消费者（仅 `BenchmarkRuntimeRecorder` 监听 `"Monster.OccupancySnapshot.Build"` Marker）。`ManagedSoA` 继续构建托管 `MonsterOccupancySnapshot`；`ManualNativeSoABurst` 直接在持久 `NativeArray` 上运行 Burst 版 `MonsterOccupancyBuildJob`，复用同名 `"Monster.OccupancySnapshot.Build"` Marker，消除冗余的托管快照构建与中间数组跨层拷贝。
3. **显式 `Dispose` 契约**：`IMonsterSimulationBackend : IDisposable`；`MonsterRoomRuntime.EndRoom()` 显式调用 `_simulation.Dispose()`，确保切房、重开与退出时零 Persistent 内存泄漏。

### 3.2 怪物单 Tick 原生计算链路

```mermaid
flowchart TD
    A["MonsterRoomRuntime.Tick (主线程)<br/>动态障碍更新 + 玩家目标采集 (<=4)"] --> B["CopyIn (主线程 memcpy)<br/>World.Meta/Motion/Status/Attack/Presentation [0..AliveCount) -> NativeArray"]
    B --> C["1. MonsterOccupancyBuildJob (IJob, Burst Run)<br/>计算局部格 FineCellOfStorage、FineCellCounts 与 3m 分离桶链表"]
    C --> D["2. Density & FlowField 按需更新<br/>每 6 Tick Burst DensityJob / 拓扑或玩家移动时更新 FlowField + Burst FlowCellCacheJob"]
    D --> E["3. MonsterFlowRecoveryJob (IJob, Burst Run)<br/>扫描活跃怪所在格，仅对未缓存的非可行走格做环形可达格恢复"]
    E --> F["4. 分离力阶段 (Burst)<br/>Run 模式: MonsterSeparationSymmetricJob (IJob, 半邻域成对累加)<br/>Schedule 模式: MonsterSeparationGatherJob (IJobParallelFor, 9 桶只读聚合)"]
    F --> G["5. MonsterEntityStepJob (IJobParallelFor, Burst Run/Schedule)<br/>融合 FlowTarget 解析 + Stun/Slow + Attack 状态机 + 导航混合 + 分离力限幅 + MovementConstraint 滑墙 + 积分<br/>每行独占写回 Motion/Status/Attack/Presentation 与 AttackTriggered[i] (0/1)"]
    G --> H["6. MonsterAttackCollectJob (IJob, Burst Run)<br/>顺序扫描 AttackTriggered[0..AliveCount)，紧凑写出 MeleeAttackRequests[0..K) 与 Count"]
    H --> I["Complete & CopyOut (主线程 memcpy)<br/>写回 World 的 Motion/Status/Attack/Presentation + 拷贝 K 条近战请求 -> SpatialIndex.Invalidate()"]
```

### 3.3 关键算法与并行安全权衡

#### （1）分离力计算：串行对称 `IJob` vs 并行聚合 `IJobParallelFor`
- 原 `SeparationKernel` 采用右/上/右上/左上 4 个半邻域桶成对计算，同时修改 `separation[a] += f` 与 `separation[b] -= f`。若直接改为按桶 `IJobParallelFor`，相邻工作线程会同时读写跨桶怪物槽位，造成数据竞态并触发 Unity Safety System 异常。
- 方案提供两种无竞态原生实现：
  - **`MonsterSeparationSymmetricJob : IJob`（用于同步 `BurstRun` 模式及小规模房间）**：保持半邻域成对计算，距离开方次数减半，与 `ManagedSoA` 逐位对齐。
  - **`MonsterSeparationGatherJob : IJobParallelFor`（用于大规模 `BurstSchedule` 模式，如 10024 怪）**：以怪物 `i` 为并行单元，`[ReadOnly]` 读取 `Positions`、`BucketHeads`、`NextStorageIndex`，遍历自身周围 `3×3 = 9` 个桶累加排斥向量，最后 `[WriteOnly]` 独占写入 `Separation[i]`（连每帧 `Clear` 都一并省去）。虽然算术量翻倍，但在 31 个 Job Worker 上具备理想的线性并行扩展性。

#### （2）融合索敌与近战请求两段式收集
- 原 `FlowTargetKernel.ResolveBatch` 输出的 `MonsterTargetResult` 仅被同一只怪物在下一行消费。`MonsterEntityStepJob` 直接内联目标解析逻辑，省去 `200 KB` 中间数组的写读往返与 `_targetPositionScratch` 拷贝。
- 近战触发不在 `IJobParallelFor` 中使用原子计数（避免乱序改变近战物理解析顺序），而是写入 `NativeArray<byte> AttackTriggered`（每行 0 或 1），紧接着由 `MonsterAttackCollectJob : IJob` 顺序扫描生成升序请求列表，保证 `MeleeCombat` 阶段行为与 `ManagedSoA` 完全一致。

#### （3）`MovementConstraint` 负坐标取整一致性
- Burst 内统一使用 `(int)math.floor((localPos + halfSize) * invCellSize)` 替代截断强转 `(int)`，严格保持与 `Mathf.FloorToInt` 在负半轴边界外判定上的一致性。

### 3.4 怪物 Burst Job 内存契约表

| Job 名称 (`AOT_Core`) | 类型 | `[ReadOnly]` 输入 | 读写 / `[WriteOnly]` 输出 | 核心后置条件 |
|---|---|---|---|---|
| `MonsterOccupancyBuildJob` | `IJob` | `Motion[0..N)`, `GridTransform`, 桶边界参数 | `[WriteOnly] Positions`, `FineCellOfStorage`, 读写 `FineCellCounts`, `BucketHeads`, `ActiveBuckets`, `NextStorageIndex`, `[WriteOnly] Summary(ActiveBucketCount)` | 建立与原 `OccupancySnapshotKernel` 等价的细网格计数与粗桶单链表 |
| `MonsterDensityJob` | `IJob` | `FineCellCounts`, `WalkableCells`, 卷积核常量 | 读写 `Influence`, `SmoothedCost`, `[WriteOnly] OutputCost` | 每 6 Tick 执行一次，平滑输出密度代价值 |
| `MonsterFlowCellCacheJob` | `IJob` | `WalkableCells`, `FlowDirections`, `FlowSources`, `TopoDirections`, `TopoSources`, `GridTransform` | `[WriteOnly] FlowCellData[0..4900)` | 仅在 `_flowFieldDataVersion` 变化时运行，消除热更 4900 格双重循环 |
| `MonsterFlowRecoveryJob` | `IJob` | `FineCellOfStorage[0..N)`, `WalkableCells`, `FlowSources` | 读写 `FlowCellData`, `RecoveryCacheVersions` | 仅对有怪落入且未缓存的阻挡格搜索最近可达格 |
| `MonsterSeparationSymmetricJob` / `GatherJob` | `IJob` / `IJobParallelFor` | `Positions`, `BucketHeads`, `ActiveBuckets`, `NextStorageIndex`, `NeighborLookup` | `Separation[0..N)` | 输出每只活跃怪物的原始分离速度向量 |
| `MonsterEntityStepJob` | `IJobParallelFor` | `Meta`, `Configs`, `FineCellOfStorage`, `FlowCellData`, `PlayerPositions`, `PlayerWalkable`, `Separation`, `WalkableCells`, `GridTransform` | 读写 `Motion`, `Status`, `Attack`, `Presentation`; `[WriteOnly] AttackTriggered[0..N)` | 逐行独立更新位姿与状态机，无跨行访问 |
| `MonsterAttackCollectJob` | `IJob` | `AttackTriggered[0..N)`, `Meta`, `Configs` | `[WriteOnly] AttackRequests`, `[WriteOnly] RequestCount` | 请求按 `storageIndex` 严格升序排列，仅 `[0..RequestCount)` 有效 |

---

## 4. 武器与弹丸系统 `ManualNativeSoABurst` 策略设计

### 4.1 策略化拆分与接口冻结

参照怪物模块，在 `HotFix.Gameplay.Weapon` 引入对称的策略接口与枚举，不破坏 `WeaponRuntimeService` 对外事件与网络传输协议：

```text
WeaponRuntimeService
 └── _simulation : IProjectileSimulationBackend (IDisposable)
       ├── ManagedSoA            -> ProjectileSimulation（现有实现，原封不动作为对照基线）
       └── ManualNativeSoABurst  -> ProjectileNativeSoABurstBackend（新增：原生预步进 + 原生四叉树窄相 + 因果结算）
```

`IProjectileSimulationBackend` 最小契约：
- `event Action<ProjectileImpact> Impact;`
- `event Action<ProjectileState> Removed;`
- `void Tick(float deltaTime);`
- `void MarkTargetAsHit(uint projectileId, ulong targetEntityId);`
- `float GetDebugRadius(int index);`
- `void Dispose();`

### 4.2 共享/只读的 Native 怪物空间四叉树视图（`MonsterNativeQuadTree`）

弹丸慢的根源在于“热更层位置拷贝 + 四叉树候选拍平写出 + 热更层逐候选哈希查重与窄相求交”。为此在 `AOT_Core` 新增纯非托管四叉树结构 `MonsterNativeQuadTree`（挂接于 `MonsterSpatialIndex` 按需延迟构建，支持怪物 `ManagedSoA` 与 `ManualNativeSoABurst` 两种后端共用）：

- **固定上限节点池**：`MaxDepth = 6` 的满四叉树最多 `5461` 个节点（约 `174 KB`），使用持久化 `NativeArray<MonsterQuadTreeNode>`，无需动态扩容。
- **`MonsterQuadTreeBuildJob : IJob`（Burst）**：本 Tick 首次发生空间查询且 `_isNativeBuilt == false` 时，一次性读取 `MonsterWorld` 的 `Motion`、`Meta`、`EntityIdByStorageIndex`，在 Burst 内完成 `BuildBaseTree` 与 `0..StorageCount` 插入分裂。
- **内联叶节点窄相**：弹丸查询不再把候选导出到 `int[] _monsterCandidates`，而是在 Burst 内遍历相交叶节点链表时**直接内联执行扫掠圆求交数学运算**，只保留最近命中结果。
- **战斗期增量同步**：在主线程结算阶段，若某只怪物被击杀（`DamageMonster -> killed`）或被击退（`PushMonster`），同步更新 `MonsterNativeQuadTree` 的双向链表（`Remove` / `Relocate`，均为 $O(1)$ 数组下标操作）及原生 `Active` 标记，供同 Tick 后续穿透子步和范围特殊 Effect（闪电链、冲击波、风暴云、辐射区）继续精确查询。

### 4.3 行对齐 `HitHistory` 替代托管 `Dictionary<uint, HashSet<ulong>>`

穿透弹和分裂弹需要记录已命中的怪物 `EntityId`。在原生后端（或扩展的列缓存）中，引入与 `ProjectileWorld` 行号严格对齐的定长扁平列：

- `NativeArray<byte> _hitHistoryCounts`（每颗弹丸已记录的目标数）
- `NativeArray<ulong> _hitHistoryEntityIds`（容量 `Capacity * MaxTrackedHits`，`MaxTrackedHits = 16`，覆盖常规与压测 `Pierce=8 + Split宿主=1`）
- **优势**：
  1. Burst Job 内直接通过 `row * 16` 顺序扫描判断 `HasHit`，大部分未命中弹丸 `count == 0` 直接跳过，零哈希查找、零托管分配。
  2. `RemoveAtSwapBack(row)` 时随弹丸行同步搬移对应的定长片段，死亡时仅将 `_hitHistoryCounts[row] = 0`；极端超长穿透（`> 16`）设溢出标记位回退主线程补充判断，兼顾性能与完备性。

### 4.4 弹丸单 Tick “批量预判 + 主线程因果结算 + 倒序提交”链路

在 `Tick(deltaTime)` 入口快照 `int activeCount = _world.Count;`（本帧新分裂出的子弹一律追加在 `>= activeCount` 尾部，不参与本帧模拟）：

```mermaid
flowchart TD
    A["Tick 入口: 快照 activeCount = _world.Count<br/>若 activeCount == 0 直接返回"] --> B["确保 MonsterNativeQuadTree 已为本 Tick 最新位置完成 Burst Build"]
    B --> C["1. ProjectilePreStepJob (IJobParallelFor, Burst)<br/>对 [0..activeCount) 计算 travelTime、扣减 RemainingLifeTime、<br/>计算碰撞半径 radius、单位方向 direction、最大位移 distance 及 InitialOverlap 标志"]
    C --> D["2. 世界墙壁碰撞采集<br/>阶段 W1: 主线程仅对需 Overlap 的新弹调 OverlapSphereNonAlloc，对其余调 SphereCastNonAlloc 写入 NativeArray&lt;WorldHit&gt;<br/>(阶段 W2 可选升级为 SpherecastCommand.ScheduleBatch 批量并行物理查询)"]
    D --> E["3. ProjectileMonsterSweepJob (IJobParallelFor, Burst)<br/>在 Native 四叉树上内联执行扫掠圆窄相 + 行内 HitHistory 过滤 + 墙壁距离比较<br/>输出每颗弹丸的首段决策 Action: FreeMove / ExpireOnly / HasContact 及首碰撞详情"]
    E --> F["4. 主线程因果结算 (严格倒序 i = activeCount - 1 -> 0)<br/>- FreeMove: Burst 已算好终点，直接跳过！<br/>- ExpireOnly: 记录待删，执行 DispatchDestroyed + RemoveAtSwapBack<br/>- HasContact: 校验目标怪物仍存活 (若同 Tick 已被前序弹击杀则补跑单弹原生重扫)；<br/>  执行 ResolveContactCore (扣血/HitHistory/SpecialEffect/穿透或反弹)；<br/>  若 Continue 且 remaining > Epsilon，调用单弹 Burst 窄相完成剩余反弹/穿透子步"]
```

**为什么这套设计能同时拿到高加速比与 100% 行为等价？**
1. **无碰撞自由飞行弹丸（占大多数帧的大多数弹丸）**：全程在 Burst 中完成寿命扣减、四叉树宽相裁剪和位移写回，主线程对它们做的工作降为 `if (action == FreeMove) continue;`，零 `ProjectileState` 拼装、零 `ShotRepository` 查表。
2. **首次碰撞窄相加速**：原本最重的 `MonsterQuery + MonsterNarrowPhase` 批量沉入 Burst，内联四叉树遍历消除 `_monsterCandidates` 读写与解释器开销。
3. **100% 严守因果律与事件顺序**：主线程严格按 `i = activeCount - 1` 到 `0` 的原顺序消费碰撞与过期：
   - 若子弹 A（高索引）击杀了怪物 M，当处理到子弹 B（低索引）且其预判目标恰好也是 M 时，`!IsMonsterAlive(M)` 立即捕获该跨弹因果变化，触发单弹在已摘除 M 的 `MonsterNativeQuadTree` 上重算，绝不鞭尸；
   - `MultiSplit` 追加在 `>= activeCount`，倒序 `RemoveAtSwapBack(i)` 时无论把尾部的新分裂弹还是存活弹搬入 `i`，由于游标继续向 `i - 1` 递减，搬入元素绝不会被本帧重复模拟；
   - 全部 `Impact`、`ProjectileSpawned`、`Removed`、`SpecialEffectVfx` 的触发顺序与网络分块封包顺序保持不变。

### 4.5 武器与空间索引 Burst Job 内存契约表

| Job 名称 (`AOT_Core`) | 类型 | `[ReadOnly]` 输入 | 读写 / `[WriteOnly]` 输出 | 核心后置条件 |
|---|---|---|---|---|
| `MonsterQuadTreeBuildJob` | `IJob` | `MonsterMotion[0..M)`, `MonsterCount`, `RootCenter`, `RootHalfSize` | `Nodes[0..5461)`, `NextStorage`, `PrevStorage`, `LeafByStorage`, `NodeCount` | 构建与 `MonsterQuadTreeKernel` 完全同构的 Morton 四叉树 |
| `ProjectilePreStepJob` | `IJobParallelFor` | `Velocities`, `SizeMultipliers`, `StatSnapshots`, `DeltaTime`, `MinRadius` | 读写 `RemainingLifeTimes`, `Flags`; `[WriteOnly] StepParams[0..P)` | 输出每颗弹丸本帧起点、方向、最大距离、球半径与是否需初始重叠检测 |
| `ProjectileMonsterSweepJob` | `IJobParallelFor` | `StepParams`, `WorldHits`, `OwnerEntityIds`, `HitHistoryCounts`, `HitHistoryIds`, 四叉树只读数组, `MonsterMotion`, `MonsterMeta`, `MonsterEntityIds`, `MonsterHitRadius` | 读写 `Positions`; `[WriteOnly] SweepResults[0..P)` | 无碰撞存活弹直接更新 `Positions` 并标 `FreeMove`；无碰撞到期弹标 `ExpireOnly`；碰撞弹输出最近墙壁/怪物 `Contact` |
| `ProjectileSingleSweepJob` | `IJob` | 单弹当前起点/方向/剩余距离/半径/历史命中 + 四叉树只读数组 + 实时 `MonsterMeta` | `NativeReference<ProjectileContactData>` | 供穿透/反弹后续子步或同 Tick 目标死亡重扫同步 `.Run()` 调用 |

---

## 5. 目录规划、程序集边界与构建规范

### 5.1 新增与修改文件清单规划

#### `AOT_Core`（`Assets/_AOT/Scripts/Core/`）
- **修改**：
  - `Monsters/MonsterWorldData.cs`：`MonsterMetaData.IsActive` 底层改为 `byte` 存储以满足 Blittable。
- **新增**：
  - `Monsters/Jobs/MonsterOccupancyBuildJob.cs`
  - `Monsters/Jobs/MonsterDensityJob.cs`
  - `Monsters/Jobs/MonsterFlowCellCacheJob.cs`
  - `Monsters/Jobs/MonsterFlowRecoveryJob.cs`
  - `Monsters/Jobs/MonsterSeparationJobs.cs`（含 `SymmetricJob` 与 `GatherJob`）
  - `Monsters/Jobs/MonsterEntityStepJob.cs`
  - `Monsters/Jobs/MonsterAttackCollectJob.cs`
  - `Spatial/MonsterNativeQuadTree.cs`（含非托管四叉树数据、构建 Job、主线程增量 `Remove/Relocate` 与内联查询静态函数）
  - `Weapons/ProjectileNativeData.cs`（弹丸预步进参数、原生碰撞结果、行动枚举等非托管值类型）
  - `Weapons/ProjectilePreStepJob.cs`
  - `Weapons/ProjectileMonsterSweepJob.cs`（含批量 `IJobParallelFor` 与单弹子步 `ProjectileSingleSweepJob`）

#### `HotFix.Gameplay`（`Assets/_HotUpdate/Scripts/GameProcess/`）
- **修改**：
  - `Monster/Simulation/MonsterSimulationBackend.cs`：`IMonsterSimulationBackend` 继承 `IDisposable`；工厂接入 `ManualNativeSoABurst`。
  - `Monster/Simulation/MonsterSimulation.cs`：实现空 `Dispose()`；承接 `ManagedSoA` 下的 `OccupancySnapshot.Build`。
  - `Monster/Runtime/MonsterRoomRuntime.cs`：将 `OccupancySnapshot.Build` 下放给后端、`EndRoom()` 调用 `_simulation.Dispose()`。
  - `Monster/Spatial/MonsterSpatialIndex.cs`：挂接可选的 `MonsterNativeQuadTree` 视图并在 `Add/Remove/Relocate/Clear/Invalidate` 时同步维护状态。
  - `Weapon/ProjectileSimulation.cs`：提取 `IProjectileSimulationBackend` 与 `ProjectileSimulationBackendKind`，原类作为 `ManagedSoA` 实现保留。
  - `Weapon/WeaponRuntimeService.cs`：支持配置/切换 `ProjectileSimulationBackendKind`，`ShutdownAsync` 释放后端。
- **新增**：
  - `Monster/Simulation/MonsterNativeSoABurstBackend.cs`
  - `Weapon/ProjectileNativeSoABurstBackend.cs`
- **可选压测参数扩展（`AOT_Bootstrap` & `HotFix.Entry`）**：
  - `BenchmarkLaunchOptions.cs` / `BenchmarkRuntimeCoordinator.cs`：支持命令行 `-benchmark-monster-backend=managed|burst`、`-benchmark-weapon-backend=managed|burst` 与 `-benchmark-burst-schedule=0|1`，方便同一 Player 跑 `2×2` 对照矩阵。

### 5.2 HybridCLR 与 Player 构建铁律

由于本方案在 `AOT_Core` 新增了 Burst Job 类型以及跨程序集使用的 `NativeArray<T>` / `NativeReference<T>` 泛型实例：
1. **Editor 验证阶段**：直接编译脚本，运行 Editor 定向等价性校验与 Play Mode 烟测。
2. **IL2CPP Player 压测阶段**：**必须**执行完整原生构建链：
   - `HybridCLR > Generate > All`（或 `HotUpdateBuilderTool.GenerateAllAndSyncDlls()`）生成补充元数据与热更 DLL；
   - 重新构建 Addressables 内容；
   - 重新构建 Release（非 Development）Windows IL2CPP Player，核对 `lib_burst_generated` 导出符号与 Burst 探针返回值（返回 `1` 确认走 Burst 而非 C# 回退）。

---

## 6. 分阶段实施路线与验收矩阵

为严格控制变量、保证每一步可独立验证与回退，实施拆分为 **4 个递进阶段**，不在第一阶段混合所有改动：

### 阶段一：怪物 `ManualNativeSoABurst` 后端落地与对拍验收
- **范围**：完成 `MonsterMetaData` Blittable 化、7 个怪物相关 Burst Job、`MonsterNativeSoABurstBackend` 接入及 `EndRoom` 释放；支持 `BurstRun` 与 `BurstSchedule` 切换。
- **正确性验收**：
  - Editor 定向测试：固定种子下校验存活数、脱困格行为、近战请求触发序列、无越界穿墙（所有怪物移动后落点均为 Walkable 格）、无 NaN/Inf、切房前后 Native 内存无泄漏。
  - 双端联机校验：Host/Client 存活数、Replica/ViewSlot 数量、Source FlowField 重建次数正常。
- **性能量化**：在 256 怪（常规房）与 10024 怪（尸潮压测）下对比 `ManagedSoA`、`BurstRun`、`BurstSchedule` 的 `WorldSimulation`、`OccupancySnapshot.Build`、`SeparationBuild`、`EntityTick` 均值与 P95，据此锁定默认同步/并行策略。

### 阶段二：原生怪物四叉树视图（`MonsterNativeQuadTree`）接入与校验
- **范围**：实现 `MonsterNativeQuadTree` 与 `MonsterQuadTreeBuildJob`，挂接到 `MonsterSpatialIndex`，保持与现有 `MonsterQuadTreeKernel` 一致的 `Build / Remove / Relocate / Invalidate` 生命周期。
- **正确性验收**：随机分布与聚集分布下，对同一批扫掠线段对比托管四叉树与原生四叉树返回的候选集合与最近交点完全一致；击杀与击退后复查无残留幽灵节点。

### 阶段三：武器弹丸 `ManualNativeSoABurst` 后端落地与因果校验
- **范围**：抽出 `IProjectileSimulationBackend`，实现行对齐 `HitHistory`、`ProjectilePreStepJob`、`ProjectileMonsterSweepJob`、`ProjectileSingleSweepJob` 与 `ProjectileNativeSoABurstBackend`（阶段 W1 先保持主线程 `SphereCastNonAlloc` 墙壁检测，聚焦攻克占大头的怪物查询、窄相与无碰撞推进）。
- **正确性验收**：
  - 定向因果用例：① 普通飞行与到期回收；② 8 次穿透不重复命中同一目标；③ 同 Tick 双弹齐射低血怪，第二颗弹穿过刚死怪物不消耗穿透；④ `MultiSplit` 分裂弹不在当帧二次移动且忽略母弹宿主；⑤ 墙壁连续反弹；⑥ 10 种特殊 Effect 正常触发。
- **性能量化**：10024 怪 + Benchmark 压力武器下对比 `Weapon.Projectile.Tick`、`ActiveLoop`、P95 单帧尖峰、GC Alloc 与网络事件完整性。

### 阶段四：联合压测与进阶可选优化（按阶段三实测数据决策）
- **范围**：
  1. 完成 `Monster(Managed/Burst) × Weapon(Managed/Burst)` 组合在 10024 怪 + 压力武器下的 3 轮双端正式压测验收；
  2. **按 Amdahl 定律决策可选深挖项**（仅当分段计时证明仍是主要瓶颈时才实施）：
     - 若世界墙壁物理查询占比突出：将阶段 W1 的 `SphereCastNonAlloc` 升级为 `SpherecastCommand.ScheduleBatch`（阶段 W2）；
     - 若怪物 `CopyIn/CopyOut` 在更高规模下可见：将 `MonsterWorld` 底层存储升级为原生持久列直接持有；
     - 若 `Replication.PackActive` 或范围特殊 Effect 查询仍占可观耗时：顺延复用 `MonsterNativeQuadTree` 与 Burst 批量量化打包。

---

## 7. 实施与修改记录（随开发阶段持续追加）

> 后续每完成一个阶段，在此处按统一口径追加：**修改文件清单、关键设计变更、Editor 校验结果、IL2CPP Player 压测 RunId 与前后指标对比表**。

- [ ] **阶段一记录**：怪物 `ManualNativeSoABurst` 后端实现与量化（待执行）
- [ ] **阶段二记录**：`MonsterNativeQuadTree` 原生空间视图实现与校验（待执行）
- [ ] **阶段三记录**：武器弹丸 `ManualNativeSoABurst` 后端实现与量化（待执行）
- [ ] **阶段四记录**：双模块联合压测与收尾结论（待执行）
