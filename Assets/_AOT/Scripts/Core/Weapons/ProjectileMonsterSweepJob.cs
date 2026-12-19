using ProjectGame.Core.Monsters;
using ProjectGame.Core.Spatial;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace ProjectGame.Core.Weapons
{
    /// <summary>
    /// 弹丸批量怪物宽窄相一体扫掠与自由飞行推进 Job（IJobParallelFor）。
    /// 
    /// 核心设计：
    /// 1. 全部原生四叉树数组均作为顶层 [ReadOnly] NativeArray 字段声明，确保 Unity Job Safety System 完整注册只读并发句柄；
    /// 2. 在叶节点遍历中直接内联扫掠圆求交与行对齐 HitHistory 过滤；
    /// 3. 结合前置采集的墙壁碰撞结果，选出本段真正最近的首个碰撞点（墙壁或怪物）；
    /// 4. 对无任何碰撞的自由飞行弹丸，直接在 Burst 内推进终点坐标并标记 FreeAlive / ExpireNoContact，使主线程完全免除逐弹搬运。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct ProjectileMonsterSweepJob : IJobParallelFor
    {
        private const float DistanceEpsilon = 1e-6f;

        public byte TreeIsValid;
        public float MonsterHitRadius;

        [ReadOnly] public NativeArray<MonsterNativeQuadNode> TreeNodes;
        [ReadOnly] public NativeArray<int> TreeNextStorageIndex;
        [ReadOnly] public NativeArray<MonsterMotionData> MonsterMotion;
        [ReadOnly] public NativeArray<MonsterMetaData> MonsterMeta;
        [ReadOnly] public NativeArray<ulong> MonsterEntityIds;

        [ReadOnly] public NativeArray<ProjectilePreStepData> StepParams;
        [ReadOnly] public NativeArray<ProjectileWorldContactInput> WorldContacts;
        [ReadOnly] public NativeArray<float> RemainingLifeTimes;
        [ReadOnly] public NativeArray<ulong> OwnerEntityIds;
        [ReadOnly] public NativeArray<byte> HitHistoryCounts;
        [ReadOnly] public NativeArray<ulong> HitHistoryEntityIds;

        public NativeArray<Vector3> Positions;
        [WriteOnly] public NativeArray<ProjectileNativeSweepResult> Results;

        public void Execute(int index)
        {
            byte hitHistoryCount = HitHistoryCounts[index];
            if (hitHistoryCount == ProjectileNativeConstants.HitHistoryOverflowSentinel)
            {
                Results[index] = new ProjectileNativeSweepResult
                {
                    Action = ProjectileNativeStepAction.FallbackSimulate,
                    ContactKind = ProjectileNativeContactKind.None,
                    MonsterStorageIndex = -1,
                };
                return;
            }

            ProjectilePreStepData step = StepParams[index];
            ProjectileWorldContactInput world = WorldContacts[index];
            ulong ownerId = OwnerEntityIds[index];
            int historyOffset = index * ProjectileNativeConstants.MaxInlineHits;

            byte executedQueries = 0;
            int firstCandidates = 0;
            int firstVisitedNodes = 0;

            // 1. 首帧出生重叠检测（墙壁优先于怪物，与原 TryInitialOverlap 语义严格一致）
            if (step.NeedsInitialOverlap != 0)
            {
                if (world.HasInitialOverlapHit != 0)
                {
                    Results[index] = new ProjectileNativeSweepResult
                    {
                        Action = ProjectileNativeStepAction.ResolveInitialContact,
                        ContactKind = ProjectileNativeContactKind.World,
                        MonsterStorageIndex = -1,
                        Distance = 0f,
                        Point = world.Point,
                        Normal = world.Normal,
                    };
                    return;
                }

                if (TreeIsValid != 0)
                {
                    bool hasOverlapMonster = MonsterNativeQuadTreeOps.TryFindNearestMonsterContact(
                        TreeIsValid,
                        MonsterHitRadius,
                        TreeNodes,
                        TreeNextStorageIndex,
                        MonsterMotion,
                        MonsterMeta,
                        MonsterEntityIds,
                        step.Origin,
                        step.Direction,
                        step.Radius,
                        0f,
                        true,
                        ownerId,
                        HitHistoryEntityIds,
                        historyOffset,
                        hitHistoryCount,
                        out int overlapMonster,
                        out Vector3 overlapPoint,
                        out Vector3 overlapNormal,
                        out _,
                        out firstCandidates,
                        out firstVisitedNodes);

                    executedQueries = 1;
                    if (hasOverlapMonster)
                    {
                        Results[index] = new ProjectileNativeSweepResult
                        {
                            Action = ProjectileNativeStepAction.ResolveInitialContact,
                            ContactKind = ProjectileNativeContactKind.Monster,
                            ExecutedQueryCount = 1,
                            MonsterStorageIndex = overlapMonster,
                            Distance = 0f,
                            Point = overlapPoint,
                            Normal = overlapNormal,
                            FirstQueryCandidates = firstCandidates,
                            FirstQueryVisitedNodes = firstVisitedNodes,
                        };
                        return;
                    }
                }
            }

            // 2. 无位移弹丸（例如寿命耗尽边缘或零速度）
            if (step.MaxDistance <= DistanceEpsilon)
            {
                Results[index] = new ProjectileNativeSweepResult
                {
                    Action = RemainingLifeTimes[index] > 0f
                        ? ProjectileNativeStepAction.FreeAlive
                        : ProjectileNativeStepAction.ExpireNoContact,
                    ContactKind = ProjectileNativeContactKind.None,
                    ExecutedQueryCount = executedQueries,
                    MonsterStorageIndex = -1,
                    FirstQueryCandidates = firstCandidates,
                    FirstQueryVisitedNodes = firstVisitedNodes,
                };
                return;
            }

            // 3. 正常扫掠段：对比墙壁命中距离与怪物最近交点距离
            bool hasMonsterHit = false;
            int castMonster = -1;
            Vector3 monsterPoint = default;
            Vector3 monsterNormal = default;
            float monsterDistance = float.PositiveInfinity;
            int castCandidates = 0;
            int castVisitedNodes = 0;

            if (TreeIsValid != 0)
            {
                hasMonsterHit = MonsterNativeQuadTreeOps.TryFindNearestMonsterContact(
                    TreeIsValid,
                    MonsterHitRadius,
                    TreeNodes,
                    TreeNextStorageIndex,
                    MonsterMotion,
                    MonsterMeta,
                    MonsterEntityIds,
                    step.Origin,
                    step.Direction,
                    step.Radius,
                    step.MaxDistance,
                    false,
                    ownerId,
                    HitHistoryEntityIds,
                    historyOffset,
                    hitHistoryCount,
                    out castMonster,
                    out monsterPoint,
                    out monsterNormal,
                    out monsterDistance,
                    out castCandidates,
                    out castVisitedNodes);

                if (executedQueries == 0)
                {
                    executedQueries = 1;
                    firstCandidates = castCandidates;
                    firstVisitedNodes = castVisitedNodes;
                    castCandidates = 0;
                    castVisitedNodes = 0;
                }
                else
                {
                    executedQueries = 2;
                }
            }

            bool hasWorldHit = world.HasCastHit != 0;

            if (!hasWorldHit && !hasMonsterHit)
            {
                Positions[index] = step.Origin + step.Direction * step.MaxDistance;
                Results[index] = new ProjectileNativeSweepResult
                {
                    Action = RemainingLifeTimes[index] > 0f
                        ? ProjectileNativeStepAction.FreeAlive
                        : ProjectileNativeStepAction.ExpireNoContact,
                    ContactKind = ProjectileNativeContactKind.None,
                    ExecutedQueryCount = executedQueries,
                    MonsterStorageIndex = -1,
                    FirstQueryCandidates = firstCandidates,
                    FirstQueryVisitedNodes = firstVisitedNodes,
                    SecondQueryCandidates = castCandidates,
                    SecondQueryVisitedNodes = castVisitedNodes,
                };
                return;
            }

            if (hasMonsterHit && (!hasWorldHit || monsterDistance < world.Distance))
            {
                Results[index] = new ProjectileNativeSweepResult
                {
                    Action = ProjectileNativeStepAction.ResolveCastContact,
                    ContactKind = ProjectileNativeContactKind.Monster,
                    ExecutedQueryCount = executedQueries,
                    MonsterStorageIndex = castMonster,
                    Distance = monsterDistance,
                    Point = monsterPoint,
                    Normal = monsterNormal,
                    FirstQueryCandidates = firstCandidates,
                    FirstQueryVisitedNodes = firstVisitedNodes,
                    SecondQueryCandidates = castCandidates,
                    SecondQueryVisitedNodes = castVisitedNodes,
                };
                return;
            }

            Results[index] = new ProjectileNativeSweepResult
            {
                Action = ProjectileNativeStepAction.ResolveCastContact,
                ContactKind = ProjectileNativeContactKind.World,
                ExecutedQueryCount = executedQueries,
                MonsterStorageIndex = -1,
                Distance = world.Distance,
                Point = world.Point,
                Normal = world.Normal,
                FirstQueryCandidates = firstCandidates,
                FirstQueryVisitedNodes = firstVisitedNodes,
                SecondQueryCandidates = castCandidates,
                SecondQueryVisitedNodes = castVisitedNodes,
            };
        }
    }

    /// <summary>
    /// 单颗弹丸在穿透/反弹后续子步或同 Tick 前序击杀引发重扫时的同步 Burst 窄相 Job（IJob.Run）。
    /// 直接读取主线程已增量摘除死亡怪物的实时原生四叉树只读列，确保因果一致性。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct ProjectileSingleSweepJob : IJob
    {
        public byte TreeIsValid;
        public float MonsterHitRadius;

        [ReadOnly] public NativeArray<MonsterNativeQuadNode> TreeNodes;
        [ReadOnly] public NativeArray<int> TreeNextStorageIndex;
        [ReadOnly] public NativeArray<MonsterMotionData> MonsterMotion;
        [ReadOnly] public NativeArray<MonsterMetaData> MonsterMeta;
        [ReadOnly] public NativeArray<ulong> MonsterEntityIds;

        public Vector3 Origin;
        public Vector3 Direction;
        public float ProjectileRadius;
        public float MaxDistance;
        public byte InitialOverlap;
        public ulong OwnerEntityId;
        public int HitHistoryOffset;
        public int HitHistoryCount;

        [ReadOnly] public NativeArray<ulong> HitHistoryEntityIds;
        [WriteOnly] public NativeReference<ProjectileNativeSweepResult> Output;

        public void Execute()
        {
            byte executed = TreeIsValid != 0 ? (byte)1 : (byte)0;
            if (MonsterNativeQuadTreeOps.TryFindNearestMonsterContact(
                    TreeIsValid,
                    MonsterHitRadius,
                    TreeNodes,
                    TreeNextStorageIndex,
                    MonsterMotion,
                    MonsterMeta,
                    MonsterEntityIds,
                    Origin,
                    Direction,
                    ProjectileRadius,
                    MaxDistance,
                    InitialOverlap != 0,
                    OwnerEntityId,
                    HitHistoryEntityIds,
                    HitHistoryOffset,
                    HitHistoryCount,
                    out int bestStorage,
                    out Vector3 point,
                    out Vector3 normal,
                    out float distance,
                    out int candidates,
                    out int visitedNodes))
            {
                Output.Value = new ProjectileNativeSweepResult
                {
                    Action = InitialOverlap != 0
                        ? ProjectileNativeStepAction.ResolveInitialContact
                        : ProjectileNativeStepAction.ResolveCastContact,
                    ContactKind = ProjectileNativeContactKind.Monster,
                    ExecutedQueryCount = executed,
                    MonsterStorageIndex = bestStorage,
                    Distance = distance,
                    Point = point,
                    Normal = normal,
                    FirstQueryCandidates = candidates,
                    FirstQueryVisitedNodes = visitedNodes,
                };
                return;
            }

            Output.Value = new ProjectileNativeSweepResult
            {
                Action = ProjectileNativeStepAction.FreeAlive,
                ContactKind = ProjectileNativeContactKind.None,
                ExecutedQueryCount = executed,
                MonsterStorageIndex = -1,
                FirstQueryCandidates = candidates,
                FirstQueryVisitedNodes = visitedNodes,
            };
        }
    }
}
