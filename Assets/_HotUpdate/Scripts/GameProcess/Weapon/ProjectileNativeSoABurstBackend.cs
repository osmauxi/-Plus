using System;
using System.Collections.Generic;
using ProjectGame.Core.Monsters;
using ProjectGame.Core.Spatial;
using ProjectGame.Core.Weapons;
using ProjectGame.HotFix.Gameplay.Monsters;
using Unity.Collections;
using Unity.Jobs;
using Unity.Profiling;
using UnityEngine;

namespace ProjectGame.HotFix.Gameplay.Weapon
{
    /// <summary>
    /// 武器弹丸模拟的 Manual Native SoA + Job/Burst 策略后端。
    /// 
    /// 链路与因果保证：
    /// 1. Tick 入口快照 activeCount = _world.Count，本帧由 MultiSplit 等新生成的子弹落在 >= activeCount 尾部，当帧绝不二次模拟；
    /// 2. 第一阶段（Burst）：ProjectilePreStepJob 批量完成寿命扣减、方向与扫掠半径计算；
    /// 3. 第二阶段（主线程无 GC 物理采集）：仅收集世界墙壁碰撞体命中，不触碰怪物逻辑；
    /// 4. 第三阶段（Burst）：ProjectileMonsterSweepJob 在只读 MonsterNativeQuadTree 上内联完成宽窄相求交、行对齐 HitHistory 过滤及无碰撞弹丸终点推进；
    /// 5. 第四阶段（主线程严格倒序因果结算）：FreeAlive 弹丸单条判断跳过；命中弹丸校验目标同 Tick 存活与重定位版本号，
    ///    若被高索引前序弹丸击杀或被冲击波推走则即时调用单弹 Burst 重扫跳过尸体，确保伤害、10 种特殊 Effect、SwapBack 与网络事件顺序 100% 等价。
    /// </summary>
    public sealed class ProjectileNativeSoABurstBackend : IProjectileSimulationBackend
    {
        public const int DefaultParallelThreshold = 128;
        // 每颗弹丸的四叉树窄相工作量显著高于简单粒子积分，并行分块取 16 可更好均衡多核负载。
        private const int ParallelBatchSize = 16;

        private const int OverlapBufferSize = 8;
        private const int CastBufferSize = 16;

        private static readonly ProfilerMarker TickMarker =
            new("Weapon.Projectile.Tick");
        private static readonly ProfilerMarker ActiveLoopMarker =
            new("Weapon.Projectile.ActiveLoop");
        private static readonly ProfilerMarker MonsterNarrowPhaseMarker =
            new("Weapon.Projectile.MonsterNarrowPhase");
        private static readonly ProfilerMarker ResolveContactMarker =
            new("Weapon.Projectile.ResolveContact");
        private static readonly ProfilerMarker EffectDispatchMarker =
            new("Weapon.Projectile.EffectDispatch");
        private static readonly ProfilerMarker RemoveMarker =
            new("Weapon.Projectile.Remove");
        private static readonly ProfilerMarker HitSetMarker =
            new("Weapon.Projectile.HitSet");

        private readonly ProjectileWorld _world;
        private readonly ShotRepository _shots;
        private readonly ProjectileSimulationConfig _config;
        private readonly MonsterRuntimeService _monsters;
        private readonly IProjectileEffectDispatcher _effects;
        private readonly BurstJobScheduleMode _scheduleMode;

        private readonly Collider[] _overlapBuffer = new Collider[OverlapBufferSize];
        private readonly RaycastHit[] _castBuffer = new RaycastHit[CastBufferSize];

        // 仅当单颗子弹穿透超过 16 个目标时才会落入此溢出表，常规与高压武器全程零访问、零分配。
        private readonly Dictionary<uint, HashSet<ulong>> _overflowHitEntities = new();
        private readonly Stack<HashSet<ulong>> _overflowPool = new();

        private int _nativeCapacity;
        private int _currentTickActiveCount;
        private NativeArray<Vector3> _nativePositions;
        private NativeArray<Vector3> _nativeVelocities;
        private NativeArray<float> _nativeRemainingLifeTimes;
        private NativeArray<float> _nativeBaseSizes;
        private NativeArray<float> _nativeSizeMultipliers;
        private NativeArray<ushort> _nativeFlagBits;
        private NativeArray<ulong> _nativeOwnerEntityIds;
        private NativeArray<byte> _nativeHitCounts;
        private NativeArray<ulong> _nativeHitEntityIds;
        private NativeArray<ProjectilePreStepData> _nativeStepParams;
        private NativeArray<ProjectileWorldContactInput> _nativeWorldContacts;
        private NativeArray<ProjectileNativeSweepResult> _nativeSweepResults;
        private NativeReference<ProjectileNativeSweepResult> _singleSweepOutput;

        // 空房间或零存活怪物时的 1 元素持久只读占位数组，确保并行 Schedule 时所有顶层 NativeArray 始终满足 IsCreated 安全校验。
        private NativeArray<MonsterNativeQuadNode> _emptyTreeNodes;
        private NativeArray<int> _emptyTreeNext;
        private NativeArray<MonsterMotionData> _emptyMonsterMotion;
        private NativeArray<MonsterMetaData> _emptyMonsterMeta;
        private NativeArray<ulong> _emptyMonsterEntityIds;
        private bool _disposed;

        public event Action<ProjectileImpact> Impact;
        public event Action<ProjectileState> Removed;

        private struct Contact
        {
            public ProjectileNativeContactKind Kind;
            public int MonsterStorageIndex;
            public Vector3 Point;
            public Vector3 Normal;
            public float Distance;
        }

        public ProjectileNativeSoABurstBackend(
            ProjectileWorld world,
            ShotRepository shots,
            ProjectileSimulationConfig config,
            MonsterRuntimeService monsters,
            IProjectileEffectDispatcher effects = null,
            BurstJobScheduleMode scheduleMode = BurstJobScheduleMode.AutoThreshold)
        {
            _world = world;
            _shots = shots;
            _config = config;
            _monsters = monsters;
            _effects = effects ?? NoneProjectileEffectDispatcher.Instance;
            _scheduleMode = scheduleMode;
            _singleSweepOutput = new NativeReference<ProjectileNativeSweepResult>(Allocator.Persistent);
            _emptyTreeNodes = new NativeArray<MonsterNativeQuadNode>(1, Allocator.Persistent);
            _emptyTreeNext = new NativeArray<int>(1, Allocator.Persistent);
            _emptyMonsterMotion = new NativeArray<MonsterMotionData>(1, Allocator.Persistent);
            _emptyMonsterMeta = new NativeArray<MonsterMetaData>(1, Allocator.Persistent);
            _emptyMonsterEntityIds = new NativeArray<ulong>(1, Allocator.Persistent);
            EnsureNativeCapacity(Math.Max(256, _world.Capacity));
        }

        public void Tick(float deltaTime)
        {
            using (TickMarker.Auto())
            {
                int activeCount = _world.Count;
                if (activeCount == 0)
                    return;

                EnsureNativeCapacity(Math.Max(activeCount, _world.Capacity));
                _currentTickActiveCount = activeCount;

                MonsterRoomRuntime room = _monsters.AuthorityRoom;
                MonsterNativeQuadTreeReadOnlyView monsterTree = room != null
                    ? room.EnsureNativeMonsterSpatialView()
                    : default;
                int initialRelocateVersion = room != null ? room.SpatialIndex.RelocateVersion : 0;

                using (ActiveLoopMarker.Auto())
                {
                    // 1. 批量拷贝活跃列切片至持久原生数组
                    NativeArray<Vector3>.Copy(_world.Positions, 0, _nativePositions, 0, activeCount);
                    NativeArray<Vector3>.Copy(_world.Velocities, 0, _nativeVelocities, 0, activeCount);
                    NativeArray<float>.Copy(_world.RemainingLifeTimes, 0, _nativeRemainingLifeTimes, 0, activeCount);
                    NativeArray<float>.Copy(_world.BaseProjectileSizes, 0, _nativeBaseSizes, 0, activeCount);
                    NativeArray<float>.Copy(_world.SizeMultipliers, 0, _nativeSizeMultipliers, 0, activeCount);
                    NativeArray<ushort>.Copy(_world.FlagBits, 0, _nativeFlagBits, 0, activeCount);
                    NativeArray<ulong>.Copy(_world.OwnerEntityIds, 0, _nativeOwnerEntityIds, 0, activeCount);
                    NativeArray<byte>.Copy(_world.HitHistoryCounts, 0, _nativeHitCounts, 0, activeCount);
                    NativeArray<ulong>.Copy(
                        _world.HitHistoryEntityIds,
                        0,
                        _nativeHitEntityIds,
                        0,
                        activeCount * ProjectileNativeConstants.MaxInlineHits);

                    bool scheduleParallel = ShouldScheduleParallel(activeCount);

                    // 2. Burst 预步进
                    var preStepJob = new ProjectilePreStepJob
                    {
                        DeltaTime = deltaTime,
                        MinimumRadius = _config.MinimumRadius,
                        Positions = _nativePositions,
                        Velocities = _nativeVelocities,
                        BaseProjectileSizes = _nativeBaseSizes,
                        SizeMultipliers = _nativeSizeMultipliers,
                        RemainingLifeTimes = _nativeRemainingLifeTimes,
                        FlagBits = _nativeFlagBits,
                        StepParams = _nativeStepParams,
                    };

                    if (scheduleParallel)
                        preStepJob.Schedule(activeCount, 64).Complete();
                    else
                        preStepJob.Run(activeCount);

                    // 3. 主线程世界墙壁物理检测（并顺带将本帧新弹丸的 SpawnChecked 标记回写到托管列）
                    CollectWorldContacts(activeCount);

                    // 4. Burst 原生四叉树内联窄相与无碰撞弹丸终点直推
                    using (MonsterNarrowPhaseMarker.Auto())
                    {
                        bool treeValid = monsterTree.IsValid != 0 && monsterTree.Nodes.IsCreated;
                        var sweepJob = new ProjectileMonsterSweepJob
                        {
                            TreeIsValid = (byte)(treeValid ? 1 : 0),
                            MonsterHitRadius = monsterTree.MonsterHitRadius,
                            TreeNodes = treeValid ? monsterTree.Nodes : _emptyTreeNodes,
                            TreeNextStorageIndex = treeValid ? monsterTree.NextStorageIndex : _emptyTreeNext,
                            MonsterMotion = treeValid ? monsterTree.MonsterMotion : _emptyMonsterMotion,
                            MonsterMeta = treeValid ? monsterTree.MonsterMeta : _emptyMonsterMeta,
                            MonsterEntityIds = treeValid ? monsterTree.MonsterEntityIds : _emptyMonsterEntityIds,
                            StepParams = _nativeStepParams,
                            WorldContacts = _nativeWorldContacts,
                            RemainingLifeTimes = _nativeRemainingLifeTimes,
                            OwnerEntityIds = _nativeOwnerEntityIds,
                            HitHistoryCounts = _nativeHitCounts,
                            HitHistoryEntityIds = _nativeHitEntityIds,
                            Positions = _nativePositions,
                            Results = _nativeSweepResults,
                        };

                        if (scheduleParallel)
                            sweepJob.Schedule(activeCount, ParallelBatchSize).Complete();
                        else
                            sweepJob.Run(activeCount);
                    }

                    if (room != null && room.SpatialIndex.IsPerformanceDiagnosticsEnabled)
                    {
                        MonsterSpatialIndex spatialIndex = room.SpatialIndex;
                        for (int q = 0; q < activeCount; q++)
                        {
                            ProjectileNativeSweepResult r = _nativeSweepResults[q];
                            if (r.ExecutedQueryCount >= 1)
                                spatialIndex.RecordNativeQueryDiagnostics(r.FirstQueryCandidates, r.FirstQueryVisitedNodes);
                            if (r.ExecutedQueryCount >= 2)
                                spatialIndex.RecordNativeQueryDiagnostics(r.SecondQueryCandidates, r.SecondQueryVisitedNodes);
                        }
                    }

                    // 5. 写回批量推进后的位置与剩余寿命
                    NativeArray<Vector3>.Copy(_nativePositions, 0, _world.Positions, 0, activeCount);
                    NativeArray<float>.Copy(_nativeRemainingLifeTimes, 0, _world.RemainingLifeTimes, 0, activeCount);

                    // 6. 严格倒序因果结算：保留与 ManagedSoA 完全一致的死亡、分裂弹追加与事件顺序
                    for (int i = activeCount - 1; i >= 0; i--)
                    {
                        ProjectileNativeSweepResult result = _nativeSweepResults[i];
                        bool spatialRelocated = room != null &&
                                                room.SpatialIndex.RelocateVersion != initialRelocateVersion;

                        if (result.Action == ProjectileNativeStepAction.FreeAlive && !spatialRelocated)
                            continue;

                        if (result.Action == ProjectileNativeStepAction.ExpireNoContact && !spatialRelocated)
                        {
                            RemoveDeadProjectile(i);
                            continue;
                        }

                        ProjectilePreStepData step = _nativeStepParams[i];
                        bool alive;

                        bool targetKilledEarlierInTick =
                            result.ContactKind == ProjectileNativeContactKind.Monster &&
                            (room == null || !room.World.IsActive(result.MonsterStorageIndex));

                        if (result.Action == ProjectileNativeStepAction.FallbackSimulate ||
                            spatialRelocated ||
                            targetKilledEarlierInTick)
                        {
                            // 若发生了同 Tick 目标已被前序子弹击杀、冲击波重定位或 >16 穿透溢出，回退到起点按最新实时四叉树单弹步进。
                            _world.Positions[i] = step.Origin;
                            alive = SimulateSingleFromPreStep(i, step, room);
                        }
                        else
                        {
                            alive = ResolvePrecomputedAndContinue(i, step, result, room);
                        }

                        if (!alive)
                            RemoveDeadProjectile(i);
                    }
                }

                _currentTickActiveCount = 0;
            }
        }

        public void MarkTargetAsHit(uint projectileId, ulong targetEntityId)
        {
            int index = _world.FindIndexByProjectileIdFromTail(projectileId);
            if (index >= 0)
                RememberHit(index, projectileId, targetEntityId);
        }

        public float GetDebugRadius(int index)
        {
            WeaponStatSnapshot stats = _world.StatSnapshots[index];
            return Mathf.Max(
                _config.MinimumRadius,
                stats.ProjectileSize * _world.GetSizeMultiplier(index) * 0.5f);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            DisposeNativeArrays();
            if (_singleSweepOutput.IsCreated)
            {
                _singleSweepOutput.Dispose();
                _singleSweepOutput = default;
            }
            if (_emptyTreeNodes.IsCreated) _emptyTreeNodes.Dispose();
            if (_emptyTreeNext.IsCreated) _emptyTreeNext.Dispose();
            if (_emptyMonsterMotion.IsCreated) _emptyMonsterMotion.Dispose();
            if (_emptyMonsterMeta.IsCreated) _emptyMonsterMeta.Dispose();
            if (_emptyMonsterEntityIds.IsCreated) _emptyMonsterEntityIds.Dispose();
            _emptyTreeNodes = default;
            _emptyTreeNext = default;
            _emptyMonsterMotion = default;
            _emptyMonsterMeta = default;
            _emptyMonsterEntityIds = default;
            _overflowHitEntities.Clear();
            _overflowPool.Clear();
        }

        private bool ShouldScheduleParallel(int activeCount) =>
            _scheduleMode switch
            {
                BurstJobScheduleMode.SynchronousRun => false,
                BurstJobScheduleMode.ParallelSchedule => true,
                _ => activeCount >= DefaultParallelThreshold,
            };

        private void CollectWorldContacts(int activeCount)
        {
            int worldMask = _config.WorldMask.value;
            for (int i = 0; i < activeCount; i++)
            {
                ProjectilePreStepData step = _nativeStepParams[i];
                ProjectileWorldContactInput contactInput = default;

                if (step.NeedsInitialOverlap != 0)
                {
                    _world.SetFlags(i, _world.GetFlags(i) | ProjectileFlags.SpawnChecked);
                    int overlapCount = Physics.OverlapSphereNonAlloc(
                        step.Origin,
                        step.Radius,
                        _overlapBuffer,
                        worldMask,
                        QueryTriggerInteraction.Collide);
                    if (overlapCount > 0)
                    {
                        Collider collider = _overlapBuffer[0];
                        Vector3 point = collider.ClosestPoint(step.Origin);
                        Vector3 normal = step.Origin - point;
                        contactInput.HasInitialOverlapHit = 1;
                        contactInput.Distance = 0f;
                        contactInput.Point = point;
                        contactInput.Normal = normal.sqrMagnitude > 0.0001f ? normal.normalized : -step.Direction;
                        _nativeWorldContacts[i] = contactInput;
                        continue;
                    }
                }

                if (step.MaxDistance > Mathf.Epsilon)
                {
                    int hitCount = Physics.SphereCastNonAlloc(
                        step.Origin,
                        step.Radius,
                        step.Direction,
                        _castBuffer,
                        step.MaxDistance,
                        worldMask,
                        QueryTriggerInteraction.Collide);

                    float nearest = float.PositiveInfinity;
                    for (int h = 0; h < hitCount; h++)
                    {
                        RaycastHit hit = _castBuffer[h];
                        if (hit.distance >= nearest)
                            continue;

                        nearest = hit.distance;
                        contactInput.HasCastHit = 1;
                        contactInput.Distance = hit.distance;
                        contactInput.Point = hit.point;
                        contactInput.Normal = hit.normal;
                    }
                }

                _nativeWorldContacts[i] = contactInput;
            }
        }

        private bool ResolvePrecomputedAndContinue(
            int index,
            in ProjectilePreStepData step,
            in ProjectileNativeSweepResult firstResult,
            MonsterRoomRuntime room)
        {
            ulong shotId = _world.ShotIds[index];
            ulong ownerEntityId = _world.OwnerEntityIds[index];
            WeaponStatSnapshot stats = _world.StatSnapshots[index];
            ShotContext shot = _shots.Get(shotId);

            ProjectileState projectile = default;
            _world.Read(index, ref projectile);
            float remainingLifeTime = projectile.RemainingLifeTime;

            float remaining = step.MaxDistance;
            Contact firstContact = new Contact
            {
                Kind = firstResult.ContactKind,
                MonsterStorageIndex = firstResult.MonsterStorageIndex,
                Point = firstResult.Point,
                Normal = firstResult.Normal,
                Distance = firstResult.Distance,
            };

            if (!ResolveContact(index, ref projectile, shot, stats, step.Radius, step.Direction, ref remaining, firstContact))
            {
                _world.Write(index, projectile);
                return false;
            }

            int collisionCount = 1;
            while (remaining > Mathf.Epsilon)
            {
                if (collisionCount++ >= _config.MaxCollisionsPerTick)
                {
                    _world.Write(index, projectile);
                    return false;
                }

                Vector3 direction = projectile.Velocity.normalized;
                if (!TryCastSingle(
                        index,
                        projectile.Position,
                        projectile.ProjectileId,
                        ownerEntityId,
                        step.Radius,
                        direction,
                        remaining,
                        room,
                        out Contact nextHit))
                {
                    projectile.Position += direction * remaining;
                    break;
                }

                if (!ResolveContact(index, ref projectile, shot, stats, step.Radius, direction, ref remaining, nextHit))
                {
                    _world.Write(index, projectile);
                    return false;
                }
            }

            projectile.RemainingLifeTime = remainingLifeTime;
            _world.Write(index, projectile);
            return remainingLifeTime > 0f;
        }

        private bool SimulateSingleFromPreStep(
            int index,
            in ProjectilePreStepData step,
            MonsterRoomRuntime room)
        {
            ulong shotId = _world.ShotIds[index];
            ulong ownerEntityId = _world.OwnerEntityIds[index];
            WeaponStatSnapshot stats = _world.StatSnapshots[index];
            float remainingLifeTime = _world.RemainingLifeTimes[index];
            uint projectileId = _world.ProjectileIds[index];

            float remaining = step.MaxDistance;
            Vector3 position = step.Origin;
            Vector3 direction = step.Direction;
            float radius = step.Radius;
            int collisionCount = 0;

            bool hasState = false;
            ShotContext shot = default;
            ProjectileState projectile = default;

            if (step.NeedsInitialOverlap != 0 &&
                TryInitialOverlapSingle(index, position, projectileId, ownerEntityId, radius, direction, room, out Contact initialHit))
            {
                collisionCount++;
                shot = _shots.Get(shotId);
                _world.Read(index, ref projectile);
                hasState = true;
                if (!ResolveContact(index, ref projectile, shot, stats, radius, direction, ref remaining, initialHit))
                {
                    _world.Write(index, projectile);
                    return false;
                }
            }

            while (remaining > Mathf.Epsilon)
            {
                if (collisionCount++ >= _config.MaxCollisionsPerTick)
                {
                    if (hasState)
                        _world.Write(index, projectile);
                    return false;
                }

                Vector3 castPos = hasState ? projectile.Position : position;
                Vector3 castDir = hasState ? projectile.Velocity.normalized : direction;
                uint castId = hasState ? projectile.ProjectileId : projectileId;

                if (!TryCastSingle(index, castPos, castId, ownerEntityId, radius, castDir, remaining, room, out Contact hit))
                {
                    if (hasState)
                        projectile.Position += castDir * remaining;
                    else
                        _world.Positions[index] = castPos + castDir * remaining;
                    break;
                }

                if (!hasState)
                {
                    shot = _shots.Get(shotId);
                    _world.Read(index, ref projectile);
                    hasState = true;
                }

                if (!ResolveContact(index, ref projectile, shot, stats, radius, castDir, ref remaining, hit))
                {
                    _world.Write(index, projectile);
                    return false;
                }
            }

            if (hasState)
            {
                projectile.RemainingLifeTime = remainingLifeTime;
                _world.Write(index, projectile);
            }

            return remainingLifeTime > 0f;
        }

        private bool TryInitialOverlapSingle(
            int index,
            Vector3 position,
            uint projectileId,
            ulong ownerEntityId,
            float radius,
            Vector3 direction,
            MonsterRoomRuntime room,
            out Contact contact)
        {
            int count = Physics.OverlapSphereNonAlloc(
                position,
                radius,
                _overlapBuffer,
                _config.WorldMask.value,
                QueryTriggerInteraction.Collide);
            if (count > 0)
            {
                Collider collider = _overlapBuffer[0];
                Vector3 point = collider.ClosestPoint(position);
                Vector3 normal = position - point;
                contact = new Contact
                {
                    Kind = ProjectileNativeContactKind.World,
                    MonsterStorageIndex = -1,
                    Point = point,
                    Normal = normal.sqrMagnitude > 0.0001f ? normal.normalized : -direction,
                    Distance = 0f,
                };
                return true;
            }

            return TryFindMonsterContactSingle(
                index,
                position,
                projectileId,
                ownerEntityId,
                radius,
                direction,
                0f,
                true,
                room,
                out contact);
        }

        private bool TryCastSingle(
            int index,
            Vector3 position,
            uint projectileId,
            ulong ownerEntityId,
            float radius,
            Vector3 direction,
            float distance,
            MonsterRoomRuntime room,
            out Contact contact)
        {
            int count = Physics.SphereCastNonAlloc(
                position,
                radius,
                direction,
                _castBuffer,
                distance,
                _config.WorldMask.value,
                QueryTriggerInteraction.Collide);

            contact = default;
            float nearest = float.PositiveInfinity;
            for (int i = 0; i < count; i++)
            {
                RaycastHit hit = _castBuffer[i];
                if (hit.distance >= nearest)
                    continue;

                nearest = hit.distance;
                contact = new Contact
                {
                    Kind = ProjectileNativeContactKind.World,
                    MonsterStorageIndex = -1,
                    Point = hit.point,
                    Normal = hit.normal,
                    Distance = hit.distance,
                };
            }

            if (TryFindMonsterContactSingle(
                    index,
                    position,
                    projectileId,
                    ownerEntityId,
                    radius,
                    direction,
                    distance,
                    false,
                    room,
                    out Contact monsterContact) &&
                (contact.Kind == ProjectileNativeContactKind.None || monsterContact.Distance < contact.Distance))
            {
                contact = monsterContact;
            }

            return contact.Kind != ProjectileNativeContactKind.None;
        }

        private bool TryFindMonsterContactSingle(
            int index,
            Vector3 position,
            uint projectileId,
            ulong ownerEntityId,
            float projectileRadius,
            Vector3 direction,
            float maxDistance,
            bool initialOverlap,
            MonsterRoomRuntime room,
            out Contact contact)
        {
            contact = default;
            if (room == null || room.World.AliveCount == 0)
                return false;

            byte hitHistoryCount = _world.HitHistoryCounts[index];
            if (hitHistoryCount != ProjectileNativeConstants.HitHistoryOverflowSentinel)
            {
                MonsterNativeQuadTreeReadOnlyView treeView = room.EnsureNativeMonsterSpatialView();
                bool treeValid = treeView.IsValid != 0 && treeView.Nodes.IsCreated;
                using (MonsterNarrowPhaseMarker.Auto())
                {
                    new ProjectileSingleSweepJob
                    {
                        TreeIsValid = (byte)(treeValid ? 1 : 0),
                        MonsterHitRadius = treeView.MonsterHitRadius,
                        TreeNodes = treeValid ? treeView.Nodes : _emptyTreeNodes,
                        TreeNextStorageIndex = treeValid ? treeView.NextStorageIndex : _emptyTreeNext,
                        MonsterMotion = treeValid ? treeView.MonsterMotion : _emptyMonsterMotion,
                        MonsterMeta = treeValid ? treeView.MonsterMeta : _emptyMonsterMeta,
                        MonsterEntityIds = treeValid ? treeView.MonsterEntityIds : _emptyMonsterEntityIds,
                        Origin = position,
                        Direction = direction,
                        ProjectileRadius = projectileRadius,
                        MaxDistance = maxDistance,
                        InitialOverlap = (byte)(initialOverlap ? 1 : 0),
                        OwnerEntityId = ownerEntityId,
                        HitHistoryOffset = index * ProjectileNativeConstants.MaxInlineHits,
                        HitHistoryCount = hitHistoryCount,
                        HitHistoryEntityIds = _nativeHitEntityIds,
                        Output = _singleSweepOutput,
                    }.Run();
                }

                ProjectileNativeSweepResult result = _singleSweepOutput.Value;
                if (room.SpatialIndex.IsPerformanceDiagnosticsEnabled && result.ExecutedQueryCount >= 1)
                {
                    room.SpatialIndex.RecordNativeQueryDiagnostics(
                        result.FirstQueryCandidates,
                        result.FirstQueryVisitedNodes);
                }

                if (result.ContactKind != ProjectileNativeContactKind.Monster)
                    return false;

                contact = new Contact
                {
                    Kind = ProjectileNativeContactKind.Monster,
                    MonsterStorageIndex = result.MonsterStorageIndex,
                    Point = result.Point,
                    Normal = result.Normal,
                    Distance = result.Distance,
                };
                return true;
            }

            // 溢出路径（仅 > 16 次穿透时进入）
            using (MonsterNarrowPhaseMarker.Auto())
            {
                return TryFindMonsterContactOverflowFallback(
                    position,
                    projectileId,
                    ownerEntityId,
                    projectileRadius,
                    direction,
                    maxDistance,
                    initialOverlap,
                    room,
                    out contact);
            }
        }

        private bool TryFindMonsterContactOverflowFallback(
            Vector3 position,
            uint projectileId,
            ulong ownerEntityId,
            float projectileRadius,
            Vector3 direction,
            float maxDistance,
            bool initialOverlap,
            MonsterRoomRuntime room,
            out Contact contact)
        {
            contact = default;
            Vector2 start = new Vector2(position.x, position.z);
            Vector2 planarDirection = new Vector2(direction.x, direction.z);
            float monsterHitRadius = room.MonsterHitRadius;
            float combinedRadius = projectileRadius + monsterHitRadius;
            float combinedRadiusSq = combinedRadius * combinedRadius;
            float nearest = float.PositiveInfinity;
            bool found = false;

            int storageCount = room.World.StorageCount;
            for (int storageIndex = 0; storageIndex < storageCount; storageIndex++)
            {
                if (!room.World.IsActive(storageIndex))
                    continue;

                ulong entityId = _monsters.GetMonsterEntityId(storageIndex);
                if (entityId == ownerEntityId || HasOverflowHit(projectileId, entityId))
                    continue;

                Vector2 center = room.World.Motion[storageIndex].Position;
                Vector2 toCenter = center - start;
                float pathDistance;
                if (initialOverlap)
                {
                    if (toCenter.sqrMagnitude > combinedRadiusSq)
                        continue;
                    pathDistance = 0f;
                }
                else if (toCenter.sqrMagnitude <= combinedRadiusSq)
                {
                    pathDistance = 0f;
                }
                else
                {
                    float projection = Vector2.Dot(toCenter, planarDirection);
                    float discriminant = projection * projection - (toCenter.sqrMagnitude - combinedRadiusSq);
                    if (projection < 0f || discriminant < 0f)
                        continue;
                    float horizontalDistance = projection - Mathf.Sqrt(discriminant);
                    if (horizontalDistance < 0f || horizontalDistance > maxDistance)
                        continue;
                    pathDistance = horizontalDistance;
                }

                if (pathDistance >= nearest)
                    continue;

                Vector3 projectileAtHit = position + direction * pathDistance;
                Vector2 normal2 = new Vector2(projectileAtHit.x - center.x, projectileAtHit.z - center.y);
                normal2 = normal2.sqrMagnitude > 0.0001f ? normal2.normalized : -planarDirection;

                contact = new Contact
                {
                    Kind = ProjectileNativeContactKind.Monster,
                    MonsterStorageIndex = storageIndex,
                    Point = new Vector3(
                        center.x + normal2.x * monsterHitRadius,
                        projectileAtHit.y,
                        center.y + normal2.y * monsterHitRadius),
                    Normal = new Vector3(normal2.x, 0f, normal2.y),
                    Distance = pathDistance,
                };
                nearest = pathDistance;
                found = true;
            }

            return found;
        }

        private bool ResolveContact(
            int index,
            ref ProjectileState projectile,
            in ShotContext shot,
            in WeaponStatSnapshot stats,
            float radius,
            Vector3 direction,
            ref float remaining,
            in Contact hit)
        {
            using (ResolveContactMarker.Auto())
            {
                projectile.Position += direction * hit.Distance;
                remaining = Mathf.Max(0f, remaining - hit.Distance);
                bool isMonsterContact = hit.Kind == ProjectileNativeContactKind.Monster;
                ulong targetEntityId = 0;
                bool hasTarget = false;
                float damage = stats.Damage * projectile.DamageMultiplier;

                if (isMonsterContact)
                {
                    targetEntityId = _monsters.GetMonsterEntityId(hit.MonsterStorageIndex);
                    hasTarget = _monsters.DamageMonster(hit.MonsterStorageIndex, damage);
                }

                ProjectileHitResolution resolution = ProjectileHitResolution.Destroy;
                float projectileSize = stats.ProjectileSize * projectile.SizeMultiplier;
                bool isCritical = (projectile.Flags & ProjectileFlags.Critical) != 0;
                float vfxWeight = ProjectileImpactVfxWeight.Calculate(damage, projectileSize, isCritical);

                if (isMonsterContact)
                {
                    if (hasTarget)
                    {
                        RememberHit(index, projectile.ProjectileId, targetEntityId);
                        projectile.HitCount++;
                        using (EffectDispatchMarker.Auto())
                        {
                            _effects.DispatchHit(
                                ref projectile,
                                new ProjectileHitContext(shot, stats, targetEntityId, hit.Point, hit.Normal));
                        }

                        if (projectile.PierceRemaining > 0)
                        {
                            projectile.PierceRemaining--;
                            resolution = ProjectileHitResolution.Continue;
                        }
                    }
                }
                else
                {
                    if (projectile.BounceRemaining > 0)
                    {
                        Vector3 reflected = Vector3.Reflect(direction, hit.Normal);
                        reflected.y = 0f;
                        if (reflected.sqrMagnitude > Mathf.Epsilon)
                        {
                            projectile.BounceRemaining--;
                            projectile.Velocity = reflected.normalized * projectile.Velocity.magnitude;
                            using (EffectDispatchMarker.Auto())
                                _effects.DispatchBounce(ref projectile, shot, stats, hit.Point, hit.Normal);
                            projectile.Position = hit.Point + hit.Normal * (radius + _config.SurfaceOffset);
                            resolution = ProjectileHitResolution.Continue;
                        }
                    }
                }

                if (resolution == ProjectileHitResolution.Continue)
                {
                    float offset = Mathf.Max(0.001f, _config.SurfaceOffset);
                    projectile.Position += projectile.Velocity.normalized * offset;
                    remaining = Mathf.Max(0f, remaining - offset);
                }

                Impact?.Invoke(new ProjectileImpact
                {
                    Shot = shot,
                    Projectile = projectile,
                    Point = hit.Point,
                    Normal = hit.Normal,
                    HasTarget = hasTarget,
                    TargetEntityId = hasTarget ? targetEntityId : 0,
                    VfxWeight = vfxWeight,
                    Resolution = resolution,
                });

                return resolution == ProjectileHitResolution.Continue;
            }
        }

        private void RemoveDeadProjectile(int index)
        {
            ProjectileState projectile = default;
            _world.Read(index, ref projectile);
            using (RemoveMarker.Auto())
            {
                ShotContext shot = _shots.Get(projectile.ShotId);
                WeaponStatSnapshot stats = _world.StatSnapshots[index];
                using (EffectDispatchMarker.Auto())
                {
                    _effects.DispatchDestroyed(
                        ref projectile,
                        new ProjectileDestroyedEffectContext(shot, stats));
                }

                _world.RemoveAtSwapBack(index);
                if (_overflowHitEntities.Remove(projectile.ProjectileId, out HashSet<ulong> overflow))
                {
                    overflow.Clear();
                    _overflowPool.Push(overflow);
                }

                _shots.ReleaseProjectile(projectile.ShotId);
                Removed?.Invoke(projectile);
            }
        }

        private bool HasOverflowHit(uint projectileId, ulong entityId) =>
            _overflowHitEntities.TryGetValue(projectileId, out HashSet<ulong> set) && set.Contains(entityId);

        private void RememberHit(int index, uint projectileId, ulong entityId)
        {
            using (HitSetMarker.Auto())
            {
                if (_overflowHitEntities.TryGetValue(projectileId, out HashSet<ulong> overflow))
                {
                    overflow.Add(entityId);
                    return;
                }

                byte previousCount = _world.HitHistoryCounts[index];
                if (_world.TryAddInlineHit(index, entityId))
                {
                    byte updatedCount = _world.HitHistoryCounts[index];
                    if ((uint)index < (uint)_currentTickActiveCount && updatedCount > previousCount)
                    {
                        _nativeHitCounts[index] = updatedCount;
                        _nativeHitEntityIds[index * ProjectileNativeConstants.MaxInlineHits + updatedCount - 1] = entityId;
                    }
                    return;
                }

                // 超过 16 个命中时迁移到溢出集合
                HashSet<ulong> set = _overflowPool.Count > 0 ? _overflowPool.Pop() : new HashSet<ulong>();
                int baseOffset = index * ProjectileNativeConstants.MaxInlineHits;
                for (int i = 0; i < ProjectileNativeConstants.MaxInlineHits; i++)
                    set.Add(_world.HitHistoryEntityIds[baseOffset + i]);
                set.Add(entityId);
                _overflowHitEntities[projectileId] = set;
                if ((uint)index < (uint)_currentTickActiveCount)
                    _nativeHitCounts[index] = ProjectileNativeConstants.HitHistoryOverflowSentinel;
            }
        }

        private void EnsureNativeCapacity(int required)
        {
            if (required <= _nativeCapacity)
                return;

            int next = Math.Max(256, _nativeCapacity);
            while (next < required)
                next *= 2;

            DisposeNativeArrays();

            _nativePositions = new NativeArray<Vector3>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeVelocities = new NativeArray<Vector3>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeRemainingLifeTimes = new NativeArray<float>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeBaseSizes = new NativeArray<float>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeSizeMultipliers = new NativeArray<float>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeFlagBits = new NativeArray<ushort>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeOwnerEntityIds = new NativeArray<ulong>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeHitCounts = new NativeArray<byte>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeHitEntityIds = new NativeArray<ulong>(
                next * ProjectileNativeConstants.MaxInlineHits,
                Allocator.Persistent,
                NativeArrayOptions.UninitializedMemory);
            _nativeStepParams = new NativeArray<ProjectilePreStepData>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeWorldContacts = new NativeArray<ProjectileWorldContactInput>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeSweepResults = new NativeArray<ProjectileNativeSweepResult>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);

            _nativeCapacity = next;
        }

        private void DisposeNativeArrays()
        {
            if (_nativePositions.IsCreated) _nativePositions.Dispose();
            if (_nativeVelocities.IsCreated) _nativeVelocities.Dispose();
            if (_nativeRemainingLifeTimes.IsCreated) _nativeRemainingLifeTimes.Dispose();
            if (_nativeBaseSizes.IsCreated) _nativeBaseSizes.Dispose();
            if (_nativeSizeMultipliers.IsCreated) _nativeSizeMultipliers.Dispose();
            if (_nativeFlagBits.IsCreated) _nativeFlagBits.Dispose();
            if (_nativeOwnerEntityIds.IsCreated) _nativeOwnerEntityIds.Dispose();
            if (_nativeHitCounts.IsCreated) _nativeHitCounts.Dispose();
            if (_nativeHitEntityIds.IsCreated) _nativeHitEntityIds.Dispose();
            if (_nativeStepParams.IsCreated) _nativeStepParams.Dispose();
            if (_nativeWorldContacts.IsCreated) _nativeWorldContacts.Dispose();
            if (_nativeSweepResults.IsCreated) _nativeSweepResults.Dispose();

            _nativePositions = default;
            _nativeVelocities = default;
            _nativeRemainingLifeTimes = default;
            _nativeBaseSizes = default;
            _nativeSizeMultipliers = default;
            _nativeFlagBits = default;
            _nativeOwnerEntityIds = default;
            _nativeHitCounts = default;
            _nativeHitEntityIds = default;
            _nativeStepParams = default;
            _nativeWorldContacts = default;
            _nativeSweepResults = default;
        }
    }
}
