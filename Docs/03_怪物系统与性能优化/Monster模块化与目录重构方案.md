# Monster 当前架构概览

> 更新时间：2026-12-06（同步 StorageIndex/ViewSlot 解耦、三阶段模拟策略边界、AOT 内核与无 GameObject VAT 表现）

Monster 是服务器权威、数据导向（SoA）的大规模批量模拟与表现模块，当前按“热更编排 + AOT 连续计算内核 + 无 GameObject VAT 渲染 + 分区分频网络同步”组织。

## 1. 核心数据与身份模型

- **`EntityId`**：房间内单调递增的稳定逻辑身份，对外用于网络协议（`SpawnBatch` / `GroupMembership` / `Despawn`）、弹丸命中集合、闪电链与范围 Effect，不在死亡后复用。
- **`StorageIndex`（服务端）**：`MonsterWorld` 密集 SoA 数组的物理行下标，有效区间恒为 `[0, StorageCount)`。战斗阶段死亡先标记为待移除，在 Replication 阶段前或下次 Spawn 前统一执行 `CompactDead` 压缩并同步刷新 `EntityId <-> StorageIndex` 映射。
- **`ViewSlot`（客户端）**：客户端 `MonsterReplica` 与 `MonsterVATRenderWorld` 内部表现数组索引，与服务端 `StorageIndex` 完全解耦，通过 `EntityId -> ViewSlot` 映射更新。

## 2. 主链路与职责边界

1. **三阶段模拟策略边界（`IMonsterSimulationBackend`）**：`MonsterRoomRuntime` 在房间创建时通过工厂固化后端实例（当前正式启用 `ManagedSoA`，预留 `ManualNativeSoABurst` 与 `EntitiesEcs` 枚举边界），每 Tick 只做一次无分配只读契约调用（`MonsterSimulationTickInput -> MonsterSimulationTickOutput`）。
2. **AOT 计算内核（`AOT_Core`）**：
   - `MonsterSimulationKernel`：批量执行目标解析、近战状态推进、流场导航、分离力合入、可行走约束与运动积分，输出预分配 `MonsterAttackRequestData[]`；
   - `MultiSourceFlowField` / `DensityKernel` / `SeparationKernel` / `MovementConstraintKernel` / `NavigationTopologyKernel`：70×70 多源共享流场与局部拥挤分离内核；
   - `MonsterOccupancySnapshotKernel` / `MonsterQuadTreeKernel`：统一空间占用快照与自适应四叉树空间索引；
   - `MonsterNetworkGroupKernel` / `MonsterPresentationPackKernel`：空间分区分组（近/中/远 15/10/5 Hz、128 成员上限）与单 Tick 量化姿态缓存打包。
3. **无 Collider 命中与近战结算**：
   - 玩家弹丸经 `MonsterSpatialIndex`（AOT 四叉树宽相）与 XZ 扫掠圆窄相直接命中服务器 `MonsterWorld`，不再依赖怪物 `Collider` 或 `GameObject`；
   - 怪物近战请求在 `GameplayTickPhase.MeleeCombat` 阶段由 `MonsterMeleePhysicsResolver` 统一执行 Unity Physics 判定并结算至 `PlayerHealthNetworkState`。
4. **无 GameObject 批量 VAT 表现**：
   - 表现层已移除逐怪 `GameObject`、`Transform`、`Animator` 与 `MonsterViewHandle` 对象池；
   - 通过 `MonsterVATRenderProfileCatalog` 查表获取静态 Mesh/Material/VAT 纹理，`MonsterVATRenderWorld` 按 256 实例批次调用 `Graphics.DrawMeshInstanced` 提交渲染并驱动动画混合、插值与受击闪烁。

## 3. 关联详细文档

- 整体规划与 AOT 量化：[怪物整体性能优化清单与AOT迁移规划.md](怪物整体性能优化清单与AOT迁移规划.md)
- 身份解耦与三阶段策略：[怪物三阶段执行后端与可变Slot迁移方案.md](怪物三阶段执行后端与可变Slot迁移方案.md)
- 去 GameObject 与 VAT 演进：[怪物宏观重构路径与表现层去GameObject化方案.md](怪物宏观重构路径与表现层去GameObject化方案.md)
- 寻路与四叉树基线：[怪物寻路性能诊断与量化基线.md](怪物寻路性能诊断与量化基线.md)、[怪物四叉树核心AOT迁移执行方案.md](怪物四叉树核心AOT迁移执行方案.md)
- 网络分组分频与量化：[怪物网络同步架构解析.md](怪物网络同步架构解析.md)、[怪物网络重构最新量化对比分析.md](怪物网络重构最新量化对比分析.md)
