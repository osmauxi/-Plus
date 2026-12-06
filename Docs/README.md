# 项目文档总索引（Docs）

> 更新时间：2026-12-06  
> 本目录集中存放项目全部设计、架构、性能优化、量化验收、工具管线与学习笔记，按领域分为 7 个一级目录。

---

## 目录导航

### 1. [01_核心架构与基础设施](01_核心架构与基础设施/)（15 篇）
底层程序集边界、热更新与配表、固定 Tick 时钟、Addressables 联机切场、对象池、网络框架与原生 Opus 语音。

- [程序集架构说明.md](01_核心架构与基础设施/程序集架构说明.md)（已同步至 19 个运行时程序集与 AOT 内核边界）
- [Gameplay统一Tick阶段架构.md](01_核心架构与基础设施/Gameplay统一Tick阶段架构.md)
- [Gameplay通用网络框架.md](01_核心架构与基础设施/Gameplay通用网络框架.md)
- [Excel热更新配表管线说明文档.md](01_核心架构与基础设施/Excel热更新配表管线说明文档.md)
- [局域网联机与Addressables操作指南.md](01_核心架构与基础设施/局域网联机与Addressables操作指南.md)
- [HybridCLR元数据补充升级方案.md](01_核心架构与基础设施/HybridCLR元数据补充升级方案.md)
- [Addressables与HybridCLR导出问题总结.md](01_核心架构与基础设施/Addressables与HybridCLR导出问题总结.md)
- [场景与程序集交收规范.md](01_核心架构与基础设施/场景与程序集交收规范.md)
- [Addressable场景加载管线说明.md](01_核心架构与基础设施/Addressable场景加载管线说明.md) 及 [SceneFlow/](01_核心架构与基础设施/SceneFlow/)（`PIPELINE.md`、`Addressable场景架构管线详解.md`、`网络组件接入Addressable场景加载说明.md`）
- [对象池系统_数据链路与调用说明.md](01_核心架构与基础设施/对象池系统_数据链路与调用说明.md) / [SyncObjectPool_NGO动态网络资源机制.md](01_核心架构与基础设施/SyncObjectPool_NGO动态网络资源机制.md)
- [全局语音系统说明与复盘.md](01_核心架构与基础设施/全局语音系统说明与复盘.md)

### 2. [02_玩法与系统模块](02_玩法与系统模块/)（22 篇）
玩家控制与预测同步、武器与词条系统、摄像机、随机地图生成、Gameplay/Lobby UI 及角色动画接入。

- [Weapon模块说明.md](02_玩法与系统模块/Weapon模块说明.md)
- [Gameplay摄像机系统说明.md](02_玩法与系统模块/Gameplay摄像机系统说明.md)
- [地图生成架构与脚本挂载说明.md](02_玩法与系统模块/地图生成架构与脚本挂载说明.md)
- [玩家控制与同步/](02_玩法与系统模块/玩家控制与同步/)（控制重构、同步链路详解、问题总结、阅读顺序、`ControlFeelTest说明.md`）
- [UI/](02_玩法与系统模块/UI/)（[GameplayUI框架说明.md](02_玩法与系统模块/UI/GameplayUI框架说明.md)、[大厅场景UI系统概要说明.md](02_玩法与系统模块/UI/大厅场景UI系统概要说明.md)、[LobbySceneUI架构与阅读顺序.md](02_玩法与系统模块/UI/LobbySceneUI架构与阅读顺序.md)）
- [美术与动画接入/](02_玩法与系统模块/美术与动画接入/)（角色模型与动画接入、大厅武器 Animator、Trigger / Xide 导出与验收记录）

### 3. [03_怪物系统与性能优化](03_怪物系统与性能优化/)（20 篇）
万怪同屏模拟、AOT/SoA 下沉、流场寻路、四叉树、去 GameObject VAT 渲染、分区分频网络同步及武器子弹 SoA 量化。

- **当前架构总览**：[Monster模块化与目录重构方案.md](03_怪物系统与性能优化/Monster模块化与目录重构方案.md)
- **核心规划与演进**：
  - [怪物整体性能优化清单与AOT迁移规划.md](03_怪物系统与性能优化/怪物整体性能优化清单与AOT迁移规划.md)
  - [怪物三阶段执行后端与可变Slot迁移方案.md](03_怪物系统与性能优化/怪物三阶段执行后端与可变Slot迁移方案.md)
  - [怪物宏观重构路径与表现层去GameObject化方案.md](03_怪物系统与性能优化/怪物宏观重构路径与表现层去GameObject化方案.md)
- **寻路、空间索引与模拟内核**：
  - [怪物寻路性能诊断与量化基线.md](03_怪物系统与性能优化/怪物寻路性能诊断与量化基线.md) / [怪物寻路墙端持续驱离修复记录.md](03_怪物系统与性能优化/怪物寻路墙端持续驱离修复记录.md)
  - [导航连接掩码_AOT迁移量化.md](03_怪物系统与性能优化/导航连接掩码_AOT迁移量化.md) / [Target与Constraint路径3优化修复报告.md](03_怪物系统与性能优化/Target与Constraint路径3优化修复报告.md) / [归一化AOT量化Marker补强记录.md](03_怪物系统与性能优化/归一化AOT量化Marker补强记录.md)
  - [怪物空间索引与子弹无Collider命中架构.md](03_怪物系统与性能优化/怪物空间索引与子弹无Collider命中架构.md) / [怪物四叉树核心AOT迁移执行方案.md](03_怪物系统与性能优化/怪物四叉树核心AOT迁移执行方案.md)
  - [怪物统一空间快照执行方案.md](03_怪物系统与性能优化/怪物统一空间快照执行方案.md) / [怪物空间查询AOT与统一Grid快照设计.md](03_怪物系统与性能优化/怪物空间查询AOT与统一Grid快照设计.md) / [怪物空间网格模块横向盘点与统一快照映射.md](03_怪物系统与性能优化/怪物空间网格模块横向盘点与统一快照映射.md)
- **网络同步与武器 SoA 量化**：
  - [怪物网络同步架构解析.md](03_怪物系统与性能优化/怪物网络同步架构解析.md) / [怪物网络层分层分组分频与传输重构方案.md](03_怪物系统与性能优化/怪物网络层分层分组分频与传输重构方案.md) / [怪物网络重构最新量化对比分析.md](03_怪物系统与性能优化/怪物网络重构最新量化对比分析.md)
  - [同步快照与GC复用优化方案.md](03_怪物系统与性能优化/同步快照与GC复用优化方案.md) / [网络大包分片与分组分频优化说明.md](03_怪物系统与性能优化/网络大包分片与分组分频优化说明.md)
  - [武器与子弹SoA迁移规划与量化.md](03_怪物系统与性能优化/武器与子弹SoA迁移规划与量化.md)

### 4. [04_JobBurst粒子沙盒](04_JobBurst粒子沙盒/)（5 篇 + 验收数据）
独立血粒子物理沙盒（`BloodParticleLab`）的 NativeArray / Job / Burst 迁移、分段量化与阶段验收档案。

- [BloodParticleLab_JobBurst迁移现状与测试记录.md](04_JobBurst粒子沙盒/BloodParticleLab_JobBurst迁移现状与测试记录.md)
- [BloodParticleLab_Step分段量化记录.md](04_JobBurst粒子沙盒/BloodParticleLab_Step分段量化记录.md)
- [BloodParticleLab_JobBurst阶段验收.md](04_JobBurst粒子沙盒/BloodParticleLab_JobBurst阶段验收.md)
- [BloodParticleLab_JobBurst进阶01_扫描与结构提交.md](04_JobBurst粒子沙盒/BloodParticleLab_JobBurst进阶01_扫描与结构提交.md)
- [BloodParticleLab_JobBurst进阶02_分块计数.md](04_JobBurst粒子沙盒/BloodParticleLab_JobBurst进阶02_分块计数.md)
- 数据归档：`BloodParticleLab_2026-11-28_性能汇总.csv` 与 `BloodParticleLab_Results/`

### 5. [05_压测与诊断工具](05_压测与诊断工具/)（3 篇）
Editor 双进程自动化压测工具链、交接说明及压测场障碍布局说明。

- [Profiler自动化测试工具链路.md](05_压测与诊断工具/Profiler自动化测试工具链路.md)
- [Profiler自动化工具准备-交接.md](05_压测与诊断工具/Profiler自动化工具准备-交接.md)
- [压测场障碍展示.md](05_压测与诊断工具/压测场障碍展示.md)

### 6. [06_学习笔记](06_学习笔记/)（11 篇）
原存放于 `Assets/StreamingAssets/` 的基础设施专题学习笔记（Addressables、UniTask、MessagePack、NGO 大厅、InputBindingOverride 等），从 [00_学习笔记索引.md](06_学习笔记/00_学习笔记索引.md) 开始阅读。

### 7. [99_归档_旧版文档](99_归档_旧版文档/)（4 篇）
2026-04 重构前的历史方案文档（旧版 Monster/Weapon/VFX 管线与地编规范），仅作历史留档，不代表当前实现。
