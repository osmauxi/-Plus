using System;
using ProjectGame.Core.Monsters;
using ProjectGame.Core.Spatial;
using ProjectGame.Core.Weapons;
using ProjectGame.HotFix.Gameplay.Map;
using ProjectGame.HotFix.Gameplay.Monsters;
using ProjectGame.HotFix.Gameplay.Weapon;
using Unity.Collections;
using Unity.Jobs;
using UnityEditor;
using UnityEngine;

namespace ProjectGame.Editor.Gameplay
{
    /// <summary>
    /// 编辑器一键回归校验：对比 ManagedSoA 与 ManualNativeSoABurst（Run 与 Schedule 双模式）在怪物模拟、脱困、近战请求、原生四叉树窄相及弹丸生命周期上的行为等价性。
    /// </summary>
    public static class MonsterWeaponBurstParityValidator
    {
        [MenuItem("Tools/性能基准/验证怪物与武器 JobBurst 一致性")]
        public static void ValidateAll()
        {
            bool burstActive = BurstExecutionProbe.IsBurstActive();
            ValidateMonsterBackendsParity();
            ValidateProjectileFreeFlightAndExpiryParity();
            ValidateNativeQuadTreeSweepAndDiagnosticsParity();
            Debug.Log($"[JobBurstParity] 怪物与武器 Job/Burst 一致性校验全部通过（当前 Burst 激活状态={burstActive}）。");
        }

        private static void ValidateMonsterBackendsParity()
        {
            GameObject root = new GameObject("MonsterBurstParityRoot");
            RoomSpatialData spatialData = ScriptableObject.CreateInstance<RoomSpatialData>();
            try
            {
                var cells = new RoomSpatialCell[RoomSpatialData.GridSize * RoomSpatialData.GridSize];
                for (int y = 0; y < RoomSpatialData.GridSize; y++)
                {
                    for (int x = 0; x < RoomSpatialData.GridSize; x++)
                    {
                        bool borderWall = x == 0 || y == 0 ||
                                          x == RoomSpatialData.GridSize - 1 ||
                                          y == RoomSpatialData.GridSize - 1;
                        bool centerPillar = x >= 33 && x <= 36 && y >= 20 && y <= 24;
                        cells[y * RoomSpatialData.GridSize + x] =
                            (borderWall || centerPillar) ? RoomSpatialCell.Obstacle : RoomSpatialCell.Floor;
                    }
                }
                spatialData.EditorSetCells(cells);

                var catalog = new MonsterRuntimeCatalog(new[]
                {
                    new MonsterRuntimeConfig(1, 5.5f, 1.8f, 4u, 6u, 12f, 100f, 0),
                    new MonsterRuntimeConfig(2, 7.0f, 2.2f, 3u, 5u, 18f, 80f, 0),
                });

                const int monsterCount = 320;
                const int totalTicks = 45;
                const float deltaTime = 1f / 30f;

                MonsterWorld managedWorld = CreateSeededWorld(monsterCount, 20261219);
                MonsterWorld burstRunWorld = CreateSeededWorld(monsterCount, 20261219);
                MonsterWorld burstScheduleWorld = CreateSeededWorld(monsterCount, 20261219);

                var navManaged = new RuntimeNavigationGrid(spatialData);
                var navRun = new RuntimeNavigationGrid(spatialData);
                var navSchedule = new RuntimeNavigationGrid(spatialData);

                var occupancy = new MonsterOccupancySnapshot(
                    root.transform,
                    navManaged.Width,
                    navManaged.Height,
                    RoomSpatialData.HalfSize,
                    3f,
                    monsterCount);

                using IMonsterSimulationBackend managed = MonsterSimulationBackendFactory.Create(
                    MonsterSimulationBackendKind.ManagedSoA,
                    catalog,
                    navManaged,
                    root.transform);
                using IMonsterSimulationBackend burstRun = MonsterSimulationBackendFactory.Create(
                    MonsterSimulationBackendKind.ManualNativeSoABurst,
                    catalog,
                    navRun,
                    root.transform,
                    BurstJobScheduleMode.SynchronousRun);
                using IMonsterSimulationBackend burstSchedule = MonsterSimulationBackendFactory.Create(
                    MonsterSimulationBackendKind.ManualNativeSoABurst,
                    catalog,
                    navSchedule,
                    root.transform,
                    BurstJobScheduleMode.ParallelSchedule);

                managed.EnsureCapacity(monsterCount);
                burstRun.EnsureCapacity(monsterCount);
                burstSchedule.EnsureCapacity(monsterCount);
                managed.BeginRoom(0f);
                burstRun.BeginRoom(0f);
                burstSchedule.BeginRoom(0f);

                var players = new MonsterPlayerTargetBuffer();

                for (uint tick = 1; tick <= totalTicks; tick++)
                {
                    players.Clear();
                    players.Add(new Vector2(Mathf.Sin(tick * 0.1f) * 8f, Mathf.Cos(tick * 0.1f) * 8f));
                    players.UpdateNavigationCells(root.transform, navManaged, 0f);

                    occupancy.Build(managedWorld, 0f);
                    MonsterSimulationTickOutput outManaged = managed.Tick(
                        new MonsterSimulationTickInput(managedWorld, players, occupancy, tick, deltaTime, 0f));
                    MonsterSimulationTickOutput outRun = burstRun.Tick(
                        new MonsterSimulationTickInput(burstRunWorld, players, null, tick, deltaTime, 0f));
                    MonsterSimulationTickOutput outSchedule = burstSchedule.Tick(
                        new MonsterSimulationTickInput(burstScheduleWorld, players, null, tick, deltaTime, 0f));

                    if (outManaged.MeleeAttackCount != outRun.MeleeAttackCount)
                    {
                        throw new InvalidOperationException(
                            $"Tick {tick} 近战请求数不一致：Managed={outManaged.MeleeAttackCount}, BurstRun={outRun.MeleeAttackCount}");
                    }

                    for (int i = 0; i < monsterCount; i++)
                    {
                        if (!managedWorld.TryGetPosition(i, out Vector2 posM) ||
                            !burstRunWorld.TryGetPosition(i, out Vector2 posR) ||
                            !burstScheduleWorld.TryGetPosition(i, out Vector2 posS))
                        {
                            throw new InvalidOperationException($"Tick {tick} 怪物 {i} 活跃状态异常。");
                        }

                        if (!IsFinite(posR) || !IsFinite(posS))
                            throw new InvalidOperationException($"Tick {tick} 怪物 {i} 出现非有限坐标。");

                        // 同步对称分离力与 ManagedSoA 完全同公式，单帧/累积误差应在极小浮点容差内
                        if ((posM - posR).magnitude > 0.01f)
                        {
                            throw new InvalidOperationException(
                                $"Tick {tick} 怪物 {i} Managed 与 BurstRun 位置偏差过大：{posM} vs {posR}");
                        }

                        // 并行 Gather 模式与 Symmetric 模式数学等价，仅浮点累加顺序不同
                        if ((posM - posS).magnitude > 0.05f)
                        {
                            throw new InvalidOperationException(
                                $"Tick {tick} 怪物 {i} Managed 与 BurstSchedule 位置偏差过大：{posM} vs {posS}");
                        }
                    }
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(spatialData);
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        private static void ValidateProjectileFreeFlightAndExpiryParity()
        {
            var stats = new WeaponStatSnapshot
            {
                Id = 1,
                Damage = 15f,
                ProjectileSpeed = 24f,
                ProjectileCount = 4,
                SpreadAngle = 12f,
                BounceCount = 2,
                PierceCount = 3,
                ProjectileSize = 0.2f,
                ProjectileLifeTime = 0.25f,
            };

            RunProjectileSequence(ProjectileSimulationBackendKind.ManagedSoA, BurstJobScheduleMode.SynchronousRun, stats,
                out int managedRemoved, out Vector3 managedSum);
            RunProjectileSequence(ProjectileSimulationBackendKind.ManualNativeSoABurst, BurstJobScheduleMode.SynchronousRun, stats,
                out int runRemoved, out Vector3 runSum);
            RunProjectileSequence(ProjectileSimulationBackendKind.ManualNativeSoABurst, BurstJobScheduleMode.ParallelSchedule, stats,
                out int scheduleRemoved, out Vector3 scheduleSum);

            if (managedRemoved != runRemoved || managedRemoved != scheduleRemoved)
            {
                throw new InvalidOperationException(
                    $"弹丸到期移除数量不一致：Managed={managedRemoved}, BurstRun={runRemoved}, BurstSchedule={scheduleRemoved}");
            }

            if ((managedSum - runSum).magnitude > 0.001f || (managedSum - scheduleSum).magnitude > 0.001f)
            {
                throw new InvalidOperationException(
                    $"弹丸轨迹积分不一致：Managed={managedSum}, BurstRun={runSum}, BurstSchedule={scheduleSum}");
            }
        }

        private static void RunProjectileSequence(
            ProjectileSimulationBackendKind kind,
            BurstJobScheduleMode mode,
            in WeaponStatSnapshot stats,
            out int removedCount,
            out Vector3 finalPositionAccum)
        {
            var shots = new ShotRepository();
            var world = new ProjectileWorld();
            var builder = new ShotBuilder(shots, world);
            var config = new ProjectileSimulationConfig { WorldMask = 0 };
            GameObject serviceGo = new GameObject("TempMonsterService");
            MonsterRuntimeService monsterService = serviceGo.AddComponent<MonsterRuntimeService>();
            int removed = 0;
            Vector3 posSum = Vector3.zero;

            try
            {
                using IProjectileSimulationBackend sim = ProjectileSimulationBackendFactory.Create(
                    kind,
                    world,
                    shots,
                    config,
                    monsterService,
                    null,
                    mode);
                sim.Removed += p =>
                {
                    removed++;
                    posSum += p.Position;
                };

                for (uint tick = 1; tick <= 20; tick++)
                {
                    if (tick <= 5)
                    {
                        builder.Build(100UL, 1, tick, tick, Vector3.zero,
                            new Vector3(Mathf.Cos(tick * 0.3f), 0f, Mathf.Sin(tick * 0.3f)),
                            stats, 0);
                    }
                    sim.Tick(1f / 30f);
                }

                removedCount = removed;
                finalPositionAccum = posSum;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(serviceGo);
            }
        }

        private static void ValidateNativeQuadTreeSweepAndDiagnosticsParity()
        {
            const int monsterCount = 512;
            const int bulletCount = 200;
            const float monsterHitRadius = 0.73f;
            const float bulletRadius = 0.15f;

            GameObject root = new GameObject("NativeQuadTreeParityRoot");
            MonsterWorld world = CreateSeededWorld(monsterCount, 20261220);
            var managedIndex = new MonsterSpatialIndex(root.transform, RoomSpatialData.HalfSize, monsterCount);
            var nativeIndex = new MonsterSpatialIndex(root.transform, RoomSpatialData.HalfSize, monsterCount);

            NativeArray<ProjectilePreStepData> stepParams = default;
            NativeArray<ProjectileWorldContactInput> worldContacts = default;
            NativeArray<float> remainingLife = default;
            NativeArray<ulong> ownerIds = default;
            NativeArray<byte> hitCounts = default;
            NativeArray<ulong> hitIds = default;
            NativeArray<Vector3> positions = default;
            NativeArray<ProjectileNativeSweepResult> results = default;

            try
            {
                // 预先击杀部分怪物以验证死亡槽位过滤等价性
                for (int m = 0; m < monsterCount; m += 13)
                    world.Damage(m, 999f);

                managedIndex.BeginPerformanceDiagnostics();
                nativeIndex.BeginPerformanceDiagnostics();

                MonsterNativeQuadTreeReadOnlyView nativeView = nativeIndex.EnsureNativeView(world, monsterHitRadius);
                if (nativeView.IsValid == 0)
                    throw new InvalidOperationException("原生四叉树构建结果无效。");

                stepParams = new NativeArray<ProjectilePreStepData>(bulletCount, Allocator.TempJob);
                worldContacts = new NativeArray<ProjectileWorldContactInput>(bulletCount, Allocator.TempJob);
                remainingLife = new NativeArray<float>(bulletCount, Allocator.TempJob);
                ownerIds = new NativeArray<ulong>(bulletCount, Allocator.TempJob);
                hitCounts = new NativeArray<byte>(bulletCount, Allocator.TempJob);
                hitIds = new NativeArray<ulong>(bulletCount * ProjectileNativeConstants.MaxInlineHits, Allocator.TempJob);
                positions = new NativeArray<Vector3>(bulletCount, Allocator.TempJob);
                results = new NativeArray<ProjectileNativeSweepResult>(bulletCount, Allocator.TempJob);

                var rng = new System.Random(778899);
                for (int i = 0; i < bulletCount; i++)
                {
                    Vector3 origin = new Vector3(
                        Mathf.Lerp(-24f, 24f, (float)rng.NextDouble()),
                        0.5f,
                        Mathf.Lerp(-24f, 24f, (float)rng.NextDouble()));
                    float angle = (float)rng.NextDouble() * Mathf.PI * 2f;
                    Vector3 dir = new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle));
                    positions[i] = origin;
                    remainingLife[i] = 1f;
                    ownerIds[i] = 999999UL;

                    // 模拟部分子弹已有 1 个穿透历史命中
                    int excludedSlot = (i * 7) % monsterCount;
                    hitCounts[i] = 1;
                    hitIds[i * ProjectileNativeConstants.MaxInlineHits] = world.GetEntityId(excludedSlot);

                    stepParams[i] = new ProjectilePreStepData
                    {
                        Origin = origin,
                        Direction = dir,
                        Radius = bulletRadius,
                        MaxDistance = 6f,
                        NeedsInitialOverlap = (byte)((i & 3) == 0 ? 1 : 0),
                    };
                }

                new ProjectileMonsterSweepJob
                {
                    TreeIsValid = nativeView.IsValid,
                    MonsterHitRadius = nativeView.MonsterHitRadius,
                    TreeNodes = nativeView.Nodes,
                    TreeNextStorageIndex = nativeView.NextStorageIndex,
                    MonsterMotion = nativeView.MonsterMotion,
                    MonsterMeta = nativeView.MonsterMeta,
                    MonsterEntityIds = nativeView.MonsterEntityIds,
                    StepParams = stepParams,
                    WorldContacts = worldContacts,
                    RemainingLifeTimes = remainingLife,
                    OwnerEntityIds = ownerIds,
                    HitHistoryCounts = hitCounts,
                    HitHistoryEntityIds = hitIds,
                    Positions = positions,
                    Results = results,
                }.Schedule(bulletCount, 16).Complete();

                int[] candidateScratch = new int[monsterCount];
                for (int i = 0; i < bulletCount; i++)
                {
                    ProjectileNativeSweepResult nativeRes = results[i];
                    if (nativeRes.ExecutedQueryCount >= 1)
                        nativeIndex.RecordNativeQueryDiagnostics(nativeRes.FirstQueryCandidates, nativeRes.FirstQueryVisitedNodes);
                    if (nativeRes.ExecutedQueryCount >= 2)
                        nativeIndex.RecordNativeQueryDiagnostics(nativeRes.SecondQueryCandidates, nativeRes.SecondQueryVisitedNodes);

                    ProjectilePreStepData step = stepParams[i];
                    ulong excludedEntity = hitIds[i * ProjectileNativeConstants.MaxInlineHits];
                    int expectedMonster = -1;
                    float expectedDist = float.PositiveInfinity;

                    if (step.NeedsInitialOverlap != 0)
                    {
                        expectedMonster = ReferenceFindMonster(
                            managedIndex, world, candidateScratch, step.Origin, step.Direction,
                            step.Radius, 0f, true, monsterHitRadius, excludedEntity, out expectedDist);
                    }

                    if (expectedMonster < 0)
                    {
                        expectedMonster = ReferenceFindMonster(
                            managedIndex, world, candidateScratch, step.Origin, step.Direction,
                            step.Radius, step.MaxDistance, false, monsterHitRadius, excludedEntity, out expectedDist);
                    }

                    if (expectedMonster != nativeRes.MonsterStorageIndex)
                    {
                        throw new InvalidOperationException(
                            $"弹丸 {i} 命中怪物不一致：Managed={expectedMonster} (dist={expectedDist}), NativeBurst={nativeRes.MonsterStorageIndex} (dist={nativeRes.Distance})");
                    }

                    if (expectedMonster >= 0 && Mathf.Abs(expectedDist - nativeRes.Distance) > 0.001f)
                    {
                        throw new InvalidOperationException(
                            $"弹丸 {i} 命中距离偏差过大：Managed={expectedDist}, NativeBurst={nativeRes.Distance}");
                    }
                }

                // 进一步模拟同 Tick 内的击杀摘除、冲击波推怪以及范围特殊效果（Shockwave / Lightning / DamageArea）圆形候选查询，
                // 验证 QuerySweptCircle / QuerySweptCircleNative 直接复用已建好的原生四叉树（BuildCount 严格保持为 1，绝不二次建树）。
                managedIndex.Remove(5);
                nativeIndex.Remove(5);
                world.Push(11, new Vector2(3.5f, -2.25f));
                managedIndex.Relocate(world, 11);
                nativeIndex.Relocate(world, 11);

                int[] nativeCandidateScratch = new int[monsterCount];
                for (int q = 0; q < 50; q++)
                {
                    Vector2 center = new Vector2(
                        Mathf.Lerp(-26f, 26f, (float)rng.NextDouble()),
                        Mathf.Lerp(-26f, 26f, (float)rng.NextDouble()));
                    float queryRadius = Mathf.Lerp(1.5f, 9f, (float)rng.NextDouble());

                    int expectedCount = managedIndex.QuerySweptCircle(world, center, center, queryRadius, candidateScratch);
                    int actualCount = (q & 1) == 0
                        ? nativeIndex.QuerySweptCircleNative(world, center, center, queryRadius, nativeCandidateScratch)
                        : nativeIndex.QuerySweptCircle(world, center, center, queryRadius, nativeCandidateScratch);

                    if (expectedCount != actualCount)
                    {
                        throw new InvalidOperationException(
                            $"范围查询 {q} 候选数量不一致：Managed={expectedCount}, Native={actualCount}");
                    }

                    Array.Sort(candidateScratch, 0, expectedCount);
                    Array.Sort(nativeCandidateScratch, 0, actualCount);
                    for (int k = 0; k < expectedCount; k++)
                    {
                        if (candidateScratch[k] != nativeCandidateScratch[k])
                        {
                            throw new InvalidOperationException(
                                $"范围查询 {q} 候选集合元素不一致：index={k}, Managed={candidateScratch[k]}, Native={nativeCandidateScratch[k]}");
                        }
                    }
                }

                MonsterSpatialIndexDiagnostics managedDiag = managedIndex.EndPerformanceDiagnostics();
                MonsterSpatialIndexDiagnostics nativeDiag = nativeIndex.EndPerformanceDiagnostics();
                if (nativeDiag.BuildCount != 1)
                {
                    throw new InvalidOperationException(
                        $"同 Tick 弹丸窄相 + 范围特殊效果查询发生了重复建树：nativeDiag.BuildCount={nativeDiag.BuildCount}（预期为 1）");
                }

                if (managedDiag.BuildCount != nativeDiag.BuildCount ||
                    managedDiag.QueryCount != nativeDiag.QueryCount ||
                    managedDiag.TotalCandidateCount != nativeDiag.TotalCandidateCount ||
                    managedDiag.TotalVisitedNodeCount != nativeDiag.TotalVisitedNodeCount)
                {
                    throw new InvalidOperationException(
                        $"四叉树诊断计数不一致：Managed(B={managedDiag.BuildCount},Q={managedDiag.QueryCount},C={managedDiag.TotalCandidateCount},V={managedDiag.TotalVisitedNodeCount}) vs " +
                        $"Native(B={nativeDiag.BuildCount},Q={nativeDiag.QueryCount},C={nativeDiag.TotalCandidateCount},V={nativeDiag.TotalVisitedNodeCount})");
                }
            }
            finally
            {
                if (stepParams.IsCreated) stepParams.Dispose();
                if (worldContacts.IsCreated) worldContacts.Dispose();
                if (remainingLife.IsCreated) remainingLife.Dispose();
                if (ownerIds.IsCreated) ownerIds.Dispose();
                if (hitCounts.IsCreated) hitCounts.Dispose();
                if (hitIds.IsCreated) hitIds.Dispose();
                if (positions.IsCreated) positions.Dispose();
                if (results.IsCreated) results.Dispose();
                nativeIndex.EnsureDisposed();
                managedIndex.EnsureDisposed();
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        private static int ReferenceFindMonster(
            MonsterSpatialIndex index,
            MonsterWorld world,
            int[] scratch,
            Vector3 origin,
            Vector3 direction,
            float projectileRadius,
            float maxDistance,
            bool initialOverlap,
            float monsterHitRadius,
            ulong excludedEntityId,
            out float bestDistance)
        {
            Vector2 start = new Vector2(origin.x, origin.z);
            Vector2 dir2 = new Vector2(direction.x, direction.z);
            Vector2 end = initialOverlap ? start : start + dir2 * maxDistance;
            float combined = projectileRadius + monsterHitRadius;
            float combinedSq = combined * combined;

            int candidateCount = index.QuerySweptCircle(world, start, end, combined, scratch);
            bestDistance = float.PositiveInfinity;
            int bestSlot = -1;

            for (int c = 0; c < candidateCount; c++)
            {
                int slot = scratch[c];
                if (!world.TryGetPosition(slot, out Vector2 slotPosition) ||
                    world.GetEntityId(slot) == excludedEntityId)
                    continue;

                Vector2 toCenter = slotPosition - start;
                float dist;
                if (initialOverlap)
                {
                    if (toCenter.sqrMagnitude > combinedSq) continue;
                    dist = 0f;
                }
                else if (toCenter.sqrMagnitude <= combinedSq)
                {
                    dist = 0f;
                }
                else
                {
                    float proj = Vector2.Dot(toCenter, dir2);
                    float disc = proj * proj - (toCenter.sqrMagnitude - combinedSq);
                    if (proj < 0f || disc < 0f) continue;
                    float h = proj - Mathf.Sqrt(disc);
                    if (h < 0f || h > maxDistance) continue;
                    dist = h;
                }

                if (dist < bestDistance)
                {
                    bestDistance = dist;
                    bestSlot = slot;
                }
            }

            return bestSlot;
        }

        private static MonsterWorld CreateSeededWorld(int count, int seed)
        {
            var random = new System.Random(seed);
            var world = new MonsterWorld(count);
            for (int i = 0; i < count; i++)
            {
                float x = Mathf.Lerp(-28f, 28f, (float)random.NextDouble());
                float y = Mathf.Lerp(-28f, 28f, (float)random.NextDouble());
                ushort cfg = (ushort)(i & 1);
                int idx = world.Create(cfg, new Vector2(x, y), 0f, 100f);
                if (i % 17 == 0)
                    world.ApplySlow(idx, 0.5f, 0u, 8u);
                if (i % 29 == 0)
                    world.ApplyStun(idx, 0u, 5u);
            }
            return world;
        }

        private static bool IsFinite(Vector2 v) =>
            !float.IsNaN(v.x) && !float.IsInfinity(v.x) &&
            !float.IsNaN(v.y) && !float.IsInfinity(v.y);
    }
}
