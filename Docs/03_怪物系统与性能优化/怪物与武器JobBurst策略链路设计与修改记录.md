# 怪物与武器 Job/Burst 策略链路设计与修改记录

> 创建时间：2026-12-06  
> 最后更新：2026-12-19  
> 状态：阶段一～阶段三代码落地完成（怪物与武器双后端、原生四叉树、压测参数与编辑器对拍工具已编译通过），待执行阶段四双端 Player 压测量化  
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

### 7.1 阶段一～阶段三代码落地记录（2026-12-19）

- [x] **阶段一已完成**：怪物 `ManualNativeSoABurst` 后端实现
  - **核心改动**：
    1. `MonsterWorldData.cs`：`MonsterMetaData` 底层将 `bool` 替换为 `private byte _active` + `IsActive` 属性封装，在不影响外部调用的前提下保证全结构体 Blittable，支持 `NativeArray<T>.Copy` 整块 `memcpy`。
    2. `MovementConstraintKernel.cs` 与 `MultiSourceFlowField.cs`：新增 `MovementConstraintKernel.Constrain(NativeArray<byte> walkable, ...)` 重载供 Burst 直接调用，暴露流场内部只读数组用于低频版本变化时的原生同步。
    3. `Assets/_AOT/Scripts/Core/Monsters/Jobs/` 新增 7 个文件：
       - `BurstExecutionProbeJob.cs`（定义 `BurstJobScheduleMode` 枚举与 `[BurstDiscard]` 原生执行探针）
       - `MonsterOccupancyBuildJob.cs`（Burst 原生构建细导航格计数与 3m 分离桶链表）
       - `MonsterDensityJob.cs`（每 6 Tick 原生密度卷积与平滑更新）
       - `MonsterFlowCellCacheJob.cs`（流场版本更新时一次性刷新 4900 格世界方向缓存，消除热更双重循环）
       - `MonsterFlowRecoveryJob.cs`（按需扫描阻挡格环形脱困点，移除原热更层每帧 `_targetPositionScratch` 拷贝循环）
       - `MonsterSeparationJobs.cs`（同步 `BurstRun` 采用半邻域 `MonsterSeparationSymmetricJob`；多核 `BurstSchedule` 采用无竞态 9 桶只读聚合 `MonsterSeparationGatherJob`，并通过反对称重合方向函数消除模式间漂移）
       - `MonsterEntityStepJob.cs` 与 `MonsterAttackCollectJob.cs`（融合索敌/攻击状态机/导航/分离/滑墙约束/积分，采用“并行写 1 字节独占标记 + 串行 Burst 顺序扫描归约”收集近战请求）
    4. `MonsterNativeSoABurstBackend.cs` / `MonsterSimulationBackend.cs` / `MonsterRoomRuntime.cs` / `MonsterRuntimeService.cs`：`IMonsterSimulationBackend` 扩展 `IDisposable` 并在 `EndRoom()` 释放全部 `Allocator.Persistent` 容器；`MonsterRuntimeService` 默认切换至 `ManualNativeSoABurst`（`AutoThreshold` 下 `< 256` 怪走同步 `Run`，`>= 256` 怪走单次 `Complete()` 串联的并行 `Schedule`），同时完整保留 `ManagedSoA` 基线。

- [x] **阶段二已完成**：`MonsterNativeQuadTree` 原生空间视图实现
  - **核心改动**：
    1. 新增 `Assets/_AOT/Scripts/Core/Spatial/MonsterNativeQuadTree.cs`：采用零递归层序基础树构建 + 迭代分裂的 `MonsterQuadTreeBuildJob`；提供基于线程栈 `FixedList512Bytes<int>`（无需 `unsafe`、零共享栈状态）的并发内联扫掠圆窄相 `MonsterNativeQuadTreeOps.TryFindNearestMonsterContact`。
    2. **按需延迟分配防泄漏**：`MonsterNativeQuadTree` 在首次原生查询触发 `Build/Add` 时才分配持久原生缓冲，确保仅使用 `ManagedSoA` 或旧版四叉树编辑器测试时不产生未释放原生容器；房间结束时由 `MonsterSpatialIndex.EnsureDisposed()` 统一释放。
    3. **战斗期实时增量同步**：`MonsterSpatialIndex.Add / Remove / Relocate` 同步维护原生四叉树节点双向链表与 `RelocateVersion` 版本计数，保证同 Tick 后续击杀与冲击波位移立即可见。

- [x] **阶段三已完成**：武器弹丸 `ManualNativeSoABurst` 后端实现与压测开关接入
  - **核心改动**：
    1. `WeaponRepositories.cs`（`ProjectileWorld`）：新增 `BaseProjectileSizes`、`FlagBits` 以及与弹丸行号严格对齐、随 `RemoveAtSwapBack` 同步搬移的定长命中历史列（`HitHistoryCounts` + `HitHistoryEntityIds`，每弹 16 槽内联 + `>16` 溢出表兜底），彻底消除常规与高压穿透路径下的 `Dictionary + HashSet` 查找与池化管理。
    2. `Assets/_AOT/Scripts/Core/Weapons/` 新增 `ProjectileNativeData.cs`、`ProjectilePreStepJob.cs`、`ProjectileMonsterSweepJob.cs`（含批量 `IJobParallelFor` 与单弹穿透/重扫 `ProjectileSingleSweepJob`）。
    3. 新增 `ProjectileNativeSoABurstBackend.cs` 并从 `ProjectileSimulation.cs` 抽出 `IProjectileSimulationBackend`：
       - 无碰撞自由飞行弹丸在 Burst 内一步写回终点坐标，主线程单条判断跳过；
       - 碰撞与到期弹丸严格按 `i = activeCount - 1 -> 0` 倒序结算，通过校验目标同 Tick `IsActive` 与空间 `RelocateVersion` 自动捕获“前序子弹击杀目标”或“冲击波推怪”因果变化并触发单弹原生重扫，同时确保 `MultiSplit` 尾部新弹当帧零二次模拟。
       - `WeaponRuntimeService` 默认启用 `ManualNativeSoABurst`（`AutoThreshold` 下 `< 128` 弹丸走同步 `Run`，`>= 128` 弹丸按 `BatchSize = 16` 并行 `Schedule`），`ShutdownAsync` 确定性 `Dispose`。
    4. **压测矩阵命令行与编辑器回归入口**：
       - `BenchmarkLaunchOptions.cs` & `BenchmarkRuntimeCoordinator.cs` 新增 `-benchmark-monster-backend=default|managed|burst`、`-benchmark-weapon-backend=default|managed|burst`、`-benchmark-burst-mode=default|auto|run|schedule`。
       - 新增编辑器一键对拍工具 `Assets/Editor/Gameplay/MonsterWeaponBurstParityValidator.cs`（菜单 `Tools/性能基准/验证怪物与武器 JobBurst 一致性`），覆盖 Burst 探针、`ManagedSoA / BurstRun / BurstSchedule` 三路怪物障碍寻路+状态机+近战请求对拍，以及弹丸飞行与到期积分对拍。
  - **编译校验结果**：`AOT_Core`、`AOT_Bootstrap`、`HotFix.Gameplay`、`HotFix.Entry`、`ProjectGame.Gameplay.Editor`、`Assembly-CSharp-Editor` 全量编译 `0 errors`（新增代码 `0 warnings`）。

### 7.2 压测前全链路代码审查与隐患修复记录（2026-12-19）

在进入 IL2CPP Player 打包与双进程自动化压测前，对全部新增 Burst Job、后端接入及 `BenchmarkRuntimeRecorder` 验收规则执行了逐行审查，定位并修复了以下 5 处隐患：

1. **修复 Job 自定义子结构体嵌套 `NativeArray` 导致的安全句柄反射隐患（Critical）**：
   - `ProjectileMonsterSweepJob` 与 `ProjectileSingleSweepJob` 原先将 5 个只读 `NativeArray` 封装在普通结构体 `MonsterNativeQuadTreeReadOnlyView` 字段内，Unity 2022.3 `JobsUtility` 在并行 `Schedule()` 时无法对非 `[NativeContainer]` 自定义子结构体递归注册只读安全句柄。
   - **修复**：将 `TreeNodes`、`TreeNextStorageIndex`、`MonsterMotion`、`MonsterMeta`、`MonsterEntityIds` 全部展开为 Job 顶层 `[ReadOnly] NativeArray<T>` 字段。
2. **修复空房间或零存活怪物时的并行 `Schedule` 未分配容器校验异常（Critical）**：
   - 当 `AuthorityRoom == null` 或波次清空（`AliveCount == 0`）但场上仍有 `>= 128` 颗飞行弹丸触发 `Schedule()` 时，`default` 视图中的 `NativeArray` 处于 `!IsCreated` 状态，会触发 Unity Job Safety System 异常。
   - **修复**：在 `ProjectileNativeSoABurstBackend` 中配置 1 元素 `Allocator.Persistent` 只读占位容器，当 `TreeIsValid == 0` 时自动绑定有效占位句柄，并在 `Execute` 内通过 `TreeIsValid` 短路跳过树查询。
3. **修复 `BenchmarkRuntimeRecorder` 空间索引查询诊断统计断链（Critical）**：
   - `BenchmarkRuntimeRecorder` 强制校验 Host 端 `_spatialDiagnostics.QueryCount > 0 && _shotFiredCount > 0` 才判定 `workloadValid = true`，且 `SUMMARY.md` 第 3.2 节依赖候选数与访问节点直方图输出宽相裁剪指标；原生四叉树内联窄相绕开了旧的 `MonsterSpatialIndex.QuerySweptCircle`，若不回传计数会导致压测被判无效。
   - **修复**：在 `MonsterNativeQuadTreeOps.TryFindNearestMonsterContact` 寄存器循环内无锁统计与 `MonsterQuadTreeKernel` 完全同口径的 `candidateCount` 与 `visitedNodeCount`（同时将 `FixedList512Bytes<int>.RemoveAt` 优化为无分支 `stack.Length = lastIdx`），仅当 `IsPerformanceDiagnosticsEnabled == true`（压测采样期）时由主线程按每次实际查询回填直方图，常规战斗保持零额外开销。
4. **剥离 `[BurstCompile]` 结构体内的托管静态辅助方法**：
   - 将 `BurstExecutionProbeJob.IsBurstActive()` 移至独立非 `[BurstCompile]` 静态类 `BurstExecutionProbe`，避免 Burst AOT 编译器 `bcl.exe` 在构建 IL2CPP Player 时扫描到托管 `using` / `.Run()` 调用报错。
5. **收敛跨程序集公开重载可见性与增强编辑器一致性对拍**：
   - 将 `MonsterRuntimeService` / `WeaponRuntimeService` 面向 `AOT_Core` 类型的配置入口收敛为 `internal`，修复 `HotFix.Entry`（不直接引用 `AOT_Core`）调用重载组时的 `CS0012`；
   - 在 `MonsterNativeSoABurstBackend.Tick` 入口实时刷新 `_gridTransform`；
   - 在 `MonsterWeaponBurstParityValidator` 中新增 **512 怪（含预击杀槽位）× 200 穿透弹丸** 的原生四叉树并行扫掠与诊断计数逐项对拍；
   - 在 `BenchmarkWindow` 中补充“构建并单独测试”按钮与抗脚本域重载的两阶段高压回归压测自动化入口（`9000 + 10024` 整图 + 压力武器）。

- [x] **阶段四已完成**：双模块联合自动化压测与收尾结论（2026-12-19）

### 7.3 阶段四双进程 IL2CPP 自动化压测实测数据与对比结论（2026-12-19）

#### 1. 编辑器一致性校验与构建信息
- **四叉树与 Job/Burst 一致性对拍**：
  - `MonsterQuadTreeAotMigrationValidator.Validate()`：全部场景通过；
  - `MonsterWeaponBurstParityValidator.ValidateAll()`：`[JobBurstParity] 怪物与武器 Job/Burst 一致性校验全部通过（当前 Burst 激活状态=True）。`
- **全量打包链路**：`HybridCLR Generate/All` -> `Addressables BuildPlayerContent` -> `Development StandaloneWindows64 IL2CPP Player`（Unity `2022.3.44f1c1`）。
- **压测 RunId**：`20261219-050753-45861555`
  - **测试配置**：`9000` / `10024` 双档，生成范围 `WholeRoom`，`Seed = 12345`，预热 `5.0s`，正式采样 `30.0s`，启用高压测试枪（8 发/枪、高穿透/反弹、`MultiSplit + Shockwave`），轻量采样模式 `dual-pass-foreground-v1`。
  - **有效性验证**：`9000 Host 1/1`、`9000 Client 1/1`、`10024 Host 1/1`、`10024 Client 1/1` 四轮全部有效；被测角色前台占比均为 **100.0%**，双端采样起止偏差仅 **2.0 ~ 8.0 ms**（远低于 `100 ms` 门限），怪物权威存活 / Replica / View 槽位严格等于 `9000` 与 `10024`。

#### 2. 9000 怪整图 + 压力武器同口径对比（基线 `20261123-155220-16ba2ce8` vs 本次 `20261219-050753-45861555`）

> 注：基线帧间隔取 `20261123-155220-16ba2ce8` 3 轮均值（单轮首轮细项取 `repeat-01`，其平均帧时 `25.483 ms` 与 3 轮均值 `25.472 ms` 一致）。

| 维度 / 指标 | `ManagedSoA` 基线 | `ManualNativeSoABurst` 实测 | 变化幅度 |
|---|---:|---:|---:|
| **Host 平均帧间隔** | 25.472 ms (~39.3 FPS) | **13.769 ms (~72.6 FPS)** | **-45.9%（帧率 +85%）** |
| **Host P50 / P95 / P99 / 最大帧间隔** | 26.715 / 40.680 / 64.943 / 71.564 ms | **11.342 / 24.393 / 28.302 / 37.130 ms** | **P95 -40.0%，P99 -56.4%，峰值 -48.1%** |
| **Client 平均 / P95 帧间隔** | 17.485 / 33.942 ms | **15.484 / 23.027 ms** | **平均 -11.4%，P95 -32.2%** |
| **Host 平均 / P95 GC Alloc** | 21,394 / 79,494 B/帧（GC 13 次） | **6,110 / 15,750 B/帧（GC 5 次）** | **平均 -71.4%，P95 -80.2%** |
| **`Gameplay.TickDriver.Dispatch`（平均每次 / P95 单帧）** | 13.756 / 27.923 ms | **3.365 / 12.563 ms** | **-75.5% / -55.0%** |
| **`Gameplay.TickClock.WorldSimulation`（平均每 Tick / P95 单帧 / 最大单帧）** | 6.464 / 8.829 / 15.480 ms | **0.696 / 1.462 / 2.450 ms** | **单 Tick -89.2%（提速 9.29×）** |
| ↳ `Monster.OccupancySnapshot.Build`（每 Tick） | 0.203 ms | **0.145 ms**（含主列 `CopyIn`） | **-28.8%** |
| ↳ `Monster.Simulation.SeparationBuild`（每 Tick） | 1.173 ms | **0.003 ms**（异步调度句柄） | **并入后台工作线程** |
| ↳ `Monster.Simulation.EntityTick`（每 Tick，含并行链 `Complete`） | 3.623 ms | **0.254 ms** | **-93.0%（提速 14.26×）** |
| ↳ `Monster.Simulation.EntityTick.Target.Recovery`（每 Tick） | 1.027 ms | **0.014 ms** | **-98.6%（提速 71.9×）** |
| ↳ `Monster.Simulation.EntityTick.Target.Cache`（每次流场刷新） | 0.965 ms | **0.037 ms** | **-96.2%（提速 26.3×）** |
| ↳ `Monster.Density.Kernel`（每 6 Tick） | 0.167 ms | **0.081 ms** | **-51.6%** |
| **`Gameplay.TickClock.CombatSimulation`（平均每 Tick / 平均每帧 / 最大单帧）** | 3.511 / 2.682 / 19.656 ms | **1.733 / 0.716 / 4.410 ms** | **单 Tick -50.6%，每帧 -73.3%，最大尖峰 -77.6%** |
| ↳ 活动弹丸（平均 / 峰值）与生成弹丸数 | 192.52 / 464（生成 6818） | **163.17 / 490（生成 6746）** | 同等高压弹幕负载 |
| ↳ `MonsterQuery + MonsterNarrowPhase`（平均每帧 / P95 单帧） | 1.926 ms (0.982+0.945) / ~4.69 ms | **0.045 ms / 0.221 ms**（内联一体） | **每帧 -97.6%（累计总耗时提速 22.9×）** |
| ↳ `Monster.SpatialIndex.Build`（平均每次） | 1.066 ms | **0.573 ms** | **-46.3%** |

#### 3. 10024 怪整图 + 压力武器同口径对比（基线 `20261122-070754-5725271f` vs 本次 `20261219-050753-45861555`）

| 维度 / 指标 | `ManagedSoA` 基线 | `ManualNativeSoABurst` 实测 | 变化幅度 |
|---|---:|---:|---:|
| **Host 平均帧间隔** | 28.522 ms (~35.1 FPS) | **15.260 ms (~65.5 FPS)** | **-46.5%（万怪同屏稳定突破 60 FPS）** |
| **Host P50 / P95 / P99 / 最大帧间隔** | 27.650 / 57.551 / 75.676 / 110.474 ms | **12.741 / 26.334 / 30.161 / 45.800 ms** | **P95 -54.2%，P99 -60.1%，最大尖峰 -58.5%** |
| **Client 平均 / P95 帧间隔** | 19.731 / 29.893 ms | **16.354 / 22.908 ms** | **平均 -17.1%，P95 -23.4%** |
| **Host 平均 / P95 GC Alloc** | 11,633 / 27,682 B/帧（GC 7 次） | **6,599 / 14,388 B/帧（GC 5 次）** | **平均 -43.3%，P95 -48.0%** |
| **`Gameplay.TickDriver.Dispatch`（平均每次 / P95 / 最大单帧）** | 14.831 / 38.566 / 87.612 ms | **3.933 / 13.461 / 24.666 ms** | **平均 -73.5%，最大单帧 -71.8%** |
| **`Gameplay.TickClock.WorldSimulation`（平均每 Tick / 平均每帧 / 最大单帧）** | 7.049 / 6.024 / 27.648 ms | **0.782 / 0.358 / 2.668 ms** | **单 Tick -88.9%（提速 9.02×），每帧 -94.1%** |
| ↳ `Monster.Simulation.SeparationBuild` + `EntityTick`（每 Tick 合计） | 5.407 ms (1.578 + 3.830) | **0.328 ms (0.003 + 0.325)** | **-93.9%（提速 16.5×）** |
| ↳ `Monster.Simulation.EntityTick.Target.Recovery`（每 Tick） | 1.085 ms | **0.015 ms** | **-98.7%（提速 74.3×）** |
| ↳ `Monster.OccupancySnapshot.Build`（每 Tick） | 0.260 ms | **0.160 ms** | **-38.5%** |
| **`Gameplay.TickClock.CombatSimulation`（平均每 Tick / 平均每帧 / 最大单帧）** | 3.129 / 2.674 / 38.228 ms | **1.677 / 0.767 / 5.497 ms** | **单 Tick -46.4%，每帧 -71.3%，最大尖峰 -85.6%** |
| ↳ 活动弹丸（平均 / 峰值） | 98.03 / 378 | **145.82 / 371（高出 +48.8% 活动弹丸）** | 更高并发弹丸下总耗时仍减半 |
| ↳ `ActiveLoop` 归一化成本（ms / 活动弹丸·Tick） | 0.0319 ms | **0.0106 ms** | **单弹丸 Tick 成本 -66.7%（提速 3.0×）** |
| ↳ `MonsterQuery + MonsterNarrowPhase`（平均每帧 / 最大单帧） | 1.950 ms (1.058+0.891) / ~29.39 ms | **0.044 ms / 0.929 ms** | **每帧 -97.7%，最大单帧 -96.8%** |
| ↳ `Monster.SpatialIndex.Build`（平均每次 / 最大单帧） | 1.391 / 4.842 ms | **0.628 / 2.151 ms** | **-54.9% / -55.6%** |

#### 4. 压测热点转移与后续演进建议
1. **怪物与子弹热循环已彻底退出 Host 主瓶颈**：
   - 在 `10024` 怪下，`WorldSimulation`（`0.358 ms/帧`）与 `CombatSimulation`（`0.767 ms/帧`）合计仅占每帧约 **`1.125 ms`**（不足总帧时 `15.26 ms` 的 `7.4%`），均已退出 Host Top 5 热点榜；
   - Host 当前前五大耗时全部集中在网络复制与本地表现同步（`Gameplay.TickClock.Replication` `5.945 ms/Tick`、`Monster.Replication.Publish` `5.145 ms/Tick`、`ApplyLocal` `6.915 ms/次`、`Monster.VAT.Update` `1.221 ms/帧`）。
2. **明确观测到的一个低垂优化点（已在 7.4 节完成闭环优化）**：
   - 首轮压测 Marker 显示 `10024` 怪在 `900` 个 Tick 内共执行了 `1412` 次 `SpatialIndex.Build`（弹丸原生四叉树 `785` 次 + 特殊效果 `Shockwave / DamageArea` 调用 `QueryMonsterCircleCandidates` 触发旧托管四叉树按需构建 `627` 次，该首次惰性构建耗时被归入了触发它的 `EffectDispatch / Remove` 样本中）。
   - 将 `MonsterRoomRuntime.QueryMonsterCandidates / QueryMonsterCircleCandidates` 一并切到已建好的 `MonsterNativeQuadTree` 上执行圆形范围查询后，实测收益见下节 `7.4`。

---

### 7.4 阶段五补充优化：范围特殊效果统一复用 `MonsterNativeQuadTree` 与终版压测记录（2026-12-19）

#### 1. 代码改动与零重复建树设计
1. **原生四叉树通用扫掠圆候选收集 Job（`MonsterNativeQuadTree.cs`）**：
   - 新增 `[BurstCompile(CompileSynchronously = true)] public struct MonsterQuadTreeQuerySweptCircleJob : IJob` 与 `MonsterNativeQuadTree.QuerySweptCircle(...)` / `TryGetNode(...)`；
   - 在已构建的原生四叉树上使用栈上 `FixedList512Bytes<int>` 无递归收集相交叶节点候选下标，再通过 `NativeArray<int>.Copy` 一次性整块拷贝回调用方缓冲区，供 `Shockwave`、`Lightning`、`StormCloud`、`DamageArea` 等范围效果零建树直接复用。
2. **统一空间索引路由与调试兼容（`MonsterSpatialIndex.cs` / `MonsterRoomRuntime.cs`）**：
   - `MonsterRoomRuntime.QueryMonsterCandidates` 与 `QueryMonsterCircleCandidates` 在 `ManualNativeSoABurst` 后端下统一调用 `QuerySweptCircleNative`；
   - `MonsterSpatialIndex.QuerySweptCircle`、`EnsureBuiltForDebug`、`NodeCount`、`TryGetDebugNode` 在 `_isNativeBuilt == true` 时自动复用原生树，彻底杜绝单 Tick 内同时构建原生树与托管树，同时完整保留 `ManagedSoA` 冻结基线与旧四叉树编辑器测试行为；
   - `MonsterWeaponBurstParityValidator` 新增同 Tick 弹丸窄相 + 击杀/推怪增量更新 + 50 次随机范围查询候选集逐项对拍，并强断言 `BuildCount == 1`。

#### 2. 终版双进程 IL2CPP 自动化压测（RunId：`20261219-053141-508aebd0`）
- **测试配置与有效性**：与前序完全同口径（`9000` / `10024`，`WholeRoom` + 高压子弹武器，`Seed = 12345`，预热 `5.0s`，采样 `30.0s`）。`9000 Host 1/1`、`9000 Client 1/1`、`10024 Host 1/1`、`10024 Client 1/1` 全部有效，前台占比 **100.0%**，`10024 Host` 双端起止偏差仅 **`0.0 / 1.9 ms`**。

#### 3. 三阶段演进全量指标对比表（`ManagedSoA` 基线 -> 首轮 `JobBurst` -> 统一原生四叉树终版 `JobBurst`）

##### （1）`10024` 怪整图 + 高压子弹武器

| 维度 / 指标 | `ManagedSoA` 基线 (`5725271f`) | 首轮 `JobBurst` (`45861555`) | **终版 `JobBurst` (`508aebd0`)** | 终版相对 `ManagedSoA` 基线 |
|---|---:|---:|---:|---:|
| **Host 平均帧间隔** | 28.522 ms (~35.1 FPS) | 15.260 ms (~65.5 FPS) | **14.420 ms (~69.3 FPS)** | **-49.4%（帧率接近翻倍至 ~70 FPS）** |
| **Host P50 / P95 / P99 / 最大帧间隔** | 27.650 / 57.551 / 75.676 / 110.474 ms | 12.741 / 26.334 / 30.161 / 45.800 ms | **11.894 / 25.610 / 30.308 / 33.608 ms** | **P95 -55.5%，最大长帧 -69.6%（全程贴近 33.3ms 预算线）** |
| **Host 平均 / P95 GC Alloc** | 11,633 / 27,682 B/帧（GC 7 次） | 6,599 / 14,388 B/帧（GC 5 次） | **6,220 / 16,180 B/帧（GC 5 次）** | **平均 -46.5%，P95 -41.6%** |
| **`Gameplay.TickDriver.Dispatch`（平均 / 最大）** | 14.831 / 87.612 ms | 3.933 / 24.666 ms | **3.507 / 19.154 ms** | **平均 -76.4%，最大单帧 -78.1%** |
| **`WorldSimulation` 怪物总耗时（每 Tick / 每帧）** | 7.049 / 6.024 ms | 0.782 / 0.358 ms | **0.750 / 0.324 ms** | **单 Tick -89.4%（提速 9.40×），每帧 -94.6%** |
| **`CombatSimulation` 武器总耗时（每 Tick / 每帧 / 最大）** | 3.129 / 2.674 / 38.228 ms | 1.677 / 0.767 / 5.497 ms | **1.056 / 0.456 / 4.797 ms** | **单 Tick -66.3%，每帧 -82.9%，最大尖峰 -87.5%** |
| ↳ 活动弹丸（平均 / 峰值）与生成弹丸数 | 98.03 / 378（6148 发） | 145.82 / 371（5838 发） | **152.66 / 427（6146 发）** | **活动弹丸 +55.7% 下总耗时仅基线 1/3** |
| ↳ `Monster.SpatialIndex.Build`（总次数 / 非零帧） | 684 / 607 | 1412 / 785（存在双树构建） | **833 / 833（严格 1 次/活跃 Tick）** | **消除全部 600+ 次冗余托管树构建** |
| ↳ `Monster.SpatialIndex.Build`（单次 / 总计 / 最大） | 1.391 / 951.41 / 4.842 ms | 0.628 / 886.05 / 2.151 ms | **0.350 / 291.89 / 0.757 ms** | **单次建树提速 3.97×，累计总耗时 -69.3%，峰值 -84.4%** |
| ↳ `Weapon.Projectile.EffectDispatch`（总计 / 每帧） | 260.50 / 0.248 ms | 736.69 / 0.375 ms（含惰性建树） | **144.99 / 0.070 ms** | **每帧 -71.9%（较首轮 Burst 再降 -81.3%）** |
| ↳ `Weapon.Projectile.Remove`（总计 / 每帧） | 123.31 / 0.117 ms | 675.38 / 0.343 ms（含惰性建树） | **82.32 / 0.040 ms** | **每帧 -66.2%（较首轮 Burst 再降 -88.5%）** |
| ↳ `Weapon.Projectile.ActiveLoop`（每活跃 Tick / 归一化单弹·Tick） | 3.124 ms / 0.0319 ms | 1.549 ms / 0.0106 ms | **0.783 ms / 0.0051 ms** | **单弹丸·Tick 成本 -83.9%（提速 6.22×）** |

##### （2）`9000` 怪整图 + 高压子弹武器

| 维度 / 指标 | `ManagedSoA` 基线 (`16ba2ce8`) | 首轮 `JobBurst` (`45861555`) | **终版 `JobBurst` (`508aebd0`)** | 终版相对 `ManagedSoA` 基线 |
|---|---:|---:|---:|---:|
| **Host 平均帧间隔** | 25.472 ms (~39.3 FPS) | 13.769 ms (~72.6 FPS) | **12.278 ms (~81.4 FPS)** | **-51.8%（帧率翻倍至 >81 FPS）** |
| **Host P50 / P95 / P99 / 最大帧间隔** | 26.715 / 40.680 / 64.943 / 71.564 ms | 11.342 / 24.393 / 28.302 / 37.130 ms | **10.284 / 21.663 / 25.074 / 30.879 ms** | **30 秒全程最大单帧仅 `30.88 ms`（零帧超 33.3ms 预算）** |
| **Host 平均 / P95 GC Alloc** | 21,394 / 79,494 B/帧（GC 13 次） | 6,110 / 15,750 B/帧（GC 5 次） | **5,343 / 12,978 B/帧（GC 5 次）** | **平均 -75.0%，P95 -83.7%** |
| **`WorldSimulation`（每 Tick / 每帧）** | 6.464 / 4.937 ms | 0.696 / 0.287 ms | **0.694 / 0.256 ms** | **单 Tick -89.3%（提速 9.31×），每帧 -94.8%** |
| **`CombatSimulation`（每 Tick / 每帧 / 最大）** | 3.511 / 2.682 / 19.656 ms | 1.733 / 0.716 / 4.410 ms | **0.996 / 0.366 / 4.357 ms** | **单 Tick -71.6%（跌破 1ms/Tick），每帧 -86.3%** |
| ↳ `Monster.SpatialIndex.Build`（总次数 / 单次 / 总计） | 884 次 / 1.066 ms / 941.91 ms | 1466 次 / 0.573 ms / 839.45 ms | **823 次 (`823/823`) / 0.300 ms / 246.53 ms** | **单次提速 3.56×，累计总耗时 -73.8%** |
| ↳ `Weapon.Projectile.EffectDispatch`（总计 / 每帧） | 257.25 / 0.219 ms | 747.30 / 0.343 ms | **153.57 / 0.063 ms** | **每帧 -71.2%（较首轮 Burst 再降 -81.7%）** |

#### 4. 终版总结
- 怪物模拟（`WorldSimulation`）在万怪规模下已压缩至 **`0.750 ms/Tick`（`0.324 ms/帧`）**，较 `ManagedSoA` 提速 **9.4×**；
- 武器与弹丸模拟（`CombatSimulation`）在万怪 + 152 颗平均并发高压分裂弹幕 + 冲击波下已压缩至 **`1.056 ms/Tick`（`0.456 ms/帧`）**，单活动弹丸 Tick 成本较 `ManagedSoA` 提速 **6.22×**，最大单帧尖峰从 `38.23 ms` 压至 **`4.80 ms`**；
- 双模块合计每帧仅占 **`0.78 ms`**（不足万怪 Host 总帧时 `14.42 ms` 的 **`5.4%`**），本阶段怪物与武器 Job/Burst 策略重构目标已圆满闭环。
