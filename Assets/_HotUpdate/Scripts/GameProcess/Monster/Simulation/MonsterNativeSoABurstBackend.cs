using System;
using System.Collections.Generic;
using ProjectGame.Core.Monsters;
using ProjectGame.Core.Navigation;
using ProjectGame.HotFix.Gameplay.Map;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;

namespace ProjectGame.HotFix.Gameplay.Monsters
{
    /// <summary>
    /// 怪物模拟的 Manual Native SoA + Job/Burst 策略后端。
    /// 
    /// 职责与生命周期边界：
    /// 1. 房间创建时固化一次实例，持有全部 Allocator.Persistent 原生容器，并在 EndRoom -> Dispose 时确定性释放；
    /// 2. 普通 Tick 内零原生内存分配、零热更层逐怪/逐格循环；
    /// 3. Tick 返回前必须 Complete 所有已调度 Job，并把更新后的 Motion/Status/Attack/Presentation 整块写回 MonsterWorld，
    ///    使下游 PhysicsSync、MeleeCombat、CombatSimulation 与 Replication 完全无感切换。
    /// </summary>
    public sealed class MonsterNativeSoABurstBackend : IMonsterSimulationBackend
    {
        public const int DefaultParallelThreshold = 256;
        private const int ParallelBatchSize = 64;

        private const int DensityRadiusCells = 2;
        private const int CostPerInfluence = 2;
        private const int MaxDensityCost = 40;
        private const uint DensityUpdateIntervalTicks = 6;
        private const float DensitySmoothFactor = 0.25f;

        private const float SeparationRadius = 3f;
        private const float SeparationStrength = 4f;

        private const uint SourceRebuildIntervalTicks = 6;
        private const uint SourceMaxStaleTicks = 12;
        private const int SourceRebuildDistanceCells = 1;
        private const uint CostRebuildIntervalTicks = 30;

        private static readonly ProfilerMarker OccupancySnapshotBuildMarker =
            new("Monster.OccupancySnapshot.Build");
        private static readonly ProfilerMarker TopologyRebuildMarker =
            new("Monster.FlowField.Rebuild.Topology");
        private static readonly ProfilerMarker SourceRebuildMarker =
            new("Monster.FlowField.Rebuild.Source");
        private static readonly ProfilerMarker CostRebuildMarker =
            new("Monster.FlowField.Rebuild.Cost");
        private static readonly ProfilerMarker FlowFieldBuildMarker =
            new("Monster.FlowField.Build");
        private static readonly ProfilerMarker TopologyReferenceBuildMarker =
            new("Monster.FlowField.Build.TopologyReference");
        private static readonly ProfilerMarker TopologyReferenceGetKernelDataMarker =
            new("Monster.FlowField.Build.TopologyReference.GetKernelData");
        private static readonly ProfilerMarker TopologyReferenceSolveMarker =
            new("Monster.FlowField.Build.TopologyReference.Solve");
        private static readonly ProfilerMarker AcceptSourcesMarker =
            new("Monster.FlowField.Rebuild.AcceptSources");
        private static readonly ProfilerMarker BuildSourcesMarker =
            new("Monster.FlowField.Rebuild.BuildSources");
        private static readonly ProfilerMarker GetKernelDataMarker =
            new("Monster.FlowField.Build.GetKernelData");
        private static readonly ProfilerMarker SolveMarker =
            new("Monster.FlowField.Build.Solve");
        private static readonly ProfilerMarker DensityUpdateMarker =
            new("Monster.Simulation.DensityUpdate");
        private static readonly ProfilerMarker DensityKernelMarker =
            new("Monster.Density.Kernel");
        private static readonly ProfilerMarker FlowFieldUpdateMarker =
            new("Monster.Simulation.FlowFieldUpdate");
        private static readonly ProfilerMarker SeparationBuildMarker =
            new("Monster.Simulation.SeparationBuild");
        private static readonly ProfilerMarker EntityTargetCacheMarker =
            new("Monster.Simulation.EntityTick.Target.Cache");
        private static readonly ProfilerMarker EntityTargetRecoveryMarker =
            new("Monster.Simulation.EntityTick.Target.Recovery");
        private static readonly ProfilerMarker EntityTickMarker =
            new("Monster.Simulation.EntityTick");

        private static readonly Vector2Int[] FlowGoalOffsets =
        {
            new(-1, -1), new(0, -1), new(1, -1),
            new(-1,  0),             new(1,  0),
            new(-1,  1), new(0,  1), new(1,  1)
        };

        private static readonly Vector2Int[] HalfNeighborBuckets =
        {
            new(1, 0),
            new(0, 1),
            new(1, 1),
            new(-1, 1)
        };

        private readonly RuntimeNavigationGrid _navigationGrid;
        private readonly Transform _roomRoot;
        private readonly BurstJobScheduleMode _scheduleMode;

        private readonly MultiSourceFlowField _flowField;
        private readonly MultiSourceFlowField _topologyReferenceFlowField;
        private readonly List<FlowFieldSource> _flowSources = new(MonsterPlayerTargetBuffer.MaximumCapacity);
        private readonly Vector2Int[] _currentSourceCells = new Vector2Int[MonsterPlayerTargetBuffer.MaximumCapacity];
        private readonly bool[] _currentSourceValid = new bool[MonsterPlayerTargetBuffer.MaximumCapacity];
        private readonly Vector2Int[] _acceptedSourceCells = new Vector2Int[MonsterPlayerTargetBuffer.MaximumCapacity];
        private readonly bool[] _acceptedSourceValid = new bool[MonsterPlayerTargetBuffer.MaximumCapacity];
        private readonly ushort[] _densityOutputScratch;
        private MonsterAttackRequestData[] _pendingMeleeAttacks = new MonsterAttackRequestData[64];

        private int _lastTopologyVersion = -1;
        private int _lastCostVersion = -1;
        private int _lastTopologyReferenceCostVersion = -1;
        private int _cachedWalkableTopologyVersion = -1;
        private uint _nextDensityUpdateTick;
        private uint _nextSourceRebuildTick;
        private uint _nextCostRebuildTick;
        private int _acceptedSourceCount;
        private int _flowFieldDataVersion;
        private int _flowCellCacheVersion = -1;
        private bool _sourcePending;
        private uint _sourceDirtySinceTick;
        private bool _hasFlowField;
        private bool _hasTopologyReferenceFlowField;
        private RoomGridTransformData _gridTransform;

        private readonly float2 _bucketOrigin;
        private readonly float2 _bucketMax;
        private readonly float _inverseBucketSize;
        private readonly int _bucketWidth;
        private readonly int _bucketHeight;

        // 房间级固定长度原生容器（构造时一次分配，Dispose 释放）
        private NativeArray<MonsterSimulationConfig> _nativeConfigs;
        private NativeArray<Vector2> _nativePlayerPositions;
        private NativeArray<byte> _nativePlayerWalkable;
        private NativeArray<byte> _nativeWalkableCells;
        private NativeArray<int> _nativeFineCellCounts;
        private NativeArray<int> _nativeBucketHeads;
        private NativeArray<int> _nativeActiveBuckets;
        private NativeArray<int> _nativeNeighborBucketIndices;
        private NativeReference<int> _nativeActiveBucketCount;

        private NativeArray<sbyte> _nativeDensityKernelX;
        private NativeArray<sbyte> _nativeDensityKernelY;
        private NativeArray<byte> _nativeDensityKernelWeight;
        private NativeArray<int> _nativeDensityInfluence;
        private NativeArray<float> _nativeDensitySmoothedCost;
        private NativeArray<ushort> _nativeDensityOutputCost;

        private NativeArray<int> _nativeFlowCosts;
        private NativeArray<Vector2> _nativeFlowDirections;
        private NativeArray<int> _nativeFlowSourceIndices;
        private NativeArray<int> _nativeTopoFlowCosts;
        private NativeArray<Vector2> _nativeTopoFlowDirections;
        private NativeArray<int> _nativeTopoFlowSourceIndices;
        private NativeArray<FlowTargetCellData> _nativeFlowCellData;
        private NativeArray<int> _nativeRecoveryCacheVersions;
        private NativeReference<int> _nativeAttackRequestCount;

        // 随怪物容量增长的原生列（仅扩容时重分配，Dispose 释放）
        private int _monsterCapacity;
        private NativeArray<MonsterMetaData> _nativeMeta;
        private NativeArray<MonsterMotionData> _nativeMotion;
        private NativeArray<MonsterStatusData> _nativeStatus;
        private NativeArray<MonsterAttackData> _nativeAttack;
        private NativeArray<MonsterPresentationData> _nativePresentation;
        private NativeArray<float2> _nativePositions;
        private NativeArray<int> _nativeFineCellOfStorage;
        private NativeArray<int> _nativeNextStorageIndex;
        private NativeArray<float2> _nativeSeparation;
        private NativeArray<byte> _nativeAttackTriggered;
        private NativeArray<MonsterAttackRequestData> _nativeAttackRequests;

        private bool _disposed;

        public bool HasFlowField => _hasFlowField;
        public int TopologyRebuildCount { get; private set; }
        public int SourceRebuildCount { get; private set; }
        public int CostRebuildCount { get; private set; }
        public uint LastRebuildTick { get; private set; }

        public MonsterNativeSoABurstBackend(
            MonsterRuntimeCatalog configs,
            RuntimeNavigationGrid navigationGrid,
            Transform roomRoot,
            BurstJobScheduleMode scheduleMode = BurstJobScheduleMode.AutoThreshold)
        {
            _navigationGrid = navigationGrid;
            _roomRoot = roomRoot;
            _scheduleMode = scheduleMode;

            int width = _navigationGrid.Width;
            int height = _navigationGrid.Height;
            int cellCount = width * height;

            _flowField = new MultiSourceFlowField(width, height);
            _topologyReferenceFlowField = new MultiSourceFlowField(width, height);
            _densityOutputScratch = new ushort[cellCount];

            CalculateWorldBounds(roomRoot, RoomSpatialData.HalfSize, out Vector2 min, out Vector2 max);
            _bucketOrigin = new float2(min.x, min.y);
            _bucketMax = new float2(max.x, max.y);
            _inverseBucketSize = 1f / SeparationRadius;
            _bucketWidth = Mathf.Max(1, Mathf.CeilToInt((max.x - min.x) * _inverseBucketSize));
            _bucketHeight = Mathf.Max(1, Mathf.CeilToInt((max.y - min.y) * _inverseBucketSize));
            int bucketCount = _bucketWidth * _bucketHeight;

            _nativeConfigs = new NativeArray<MonsterSimulationConfig>(configs.SimulationItems, Allocator.Persistent);
            _nativePlayerPositions = new NativeArray<Vector2>(MonsterPlayerTargetBuffer.MaximumCapacity, Allocator.Persistent);
            _nativePlayerWalkable = new NativeArray<byte>(MonsterPlayerTargetBuffer.MaximumCapacity, Allocator.Persistent);
            _nativeWalkableCells = new NativeArray<byte>(cellCount, Allocator.Persistent);
            _nativeFineCellCounts = new NativeArray<int>(cellCount, Allocator.Persistent);
            _nativeBucketHeads = new NativeArray<int>(bucketCount, Allocator.Persistent);
            _nativeActiveBuckets = new NativeArray<int>(bucketCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeNeighborBucketIndices = new NativeArray<int>(
                bucketCount * MonsterSeparationSymmetricJob.NeighborBucketCount,
                Allocator.Persistent);
            _nativeActiveBucketCount = new NativeReference<int>(Allocator.Persistent);
            BuildNeighborBucketLookup();

            BuildDensityKernelArrays();
            _nativeDensityInfluence = new NativeArray<int>(cellCount, Allocator.Persistent);
            _nativeDensitySmoothedCost = new NativeArray<float>(cellCount, Allocator.Persistent);
            _nativeDensityOutputCost = new NativeArray<ushort>(cellCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);

            _nativeFlowCosts = new NativeArray<int>(cellCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeFlowDirections = new NativeArray<Vector2>(cellCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeFlowSourceIndices = new NativeArray<int>(cellCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeTopoFlowCosts = new NativeArray<int>(cellCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeTopoFlowDirections = new NativeArray<Vector2>(cellCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeTopoFlowSourceIndices = new NativeArray<int>(cellCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeFlowCellData = new NativeArray<FlowTargetCellData>(cellCount, Allocator.Persistent);
            _nativeRecoveryCacheVersions = new NativeArray<int>(cellCount, Allocator.Persistent);
            FillIntArray(_nativeRecoveryCacheVersions, -1);

            _nativeAttackRequestCount = new NativeReference<int>(Allocator.Persistent);
            EnsureCapacity(64);
        }

        public void BeginRoom(float groundY)
        {
            _gridTransform = new RoomGridTransformData(
                _roomRoot.worldToLocalMatrix,
                _roomRoot.localToWorldMatrix,
                groundY,
                RoomSpatialData.HalfSize,
                RoomSpatialData.CellSize);
            TopologyRebuildCount = 0;
            SourceRebuildCount = 0;
            CostRebuildCount = 0;
            LastRebuildTick = 0;
            _lastTopologyVersion = -1;
            _lastCostVersion = -1;
            _lastTopologyReferenceCostVersion = -1;
            _cachedWalkableTopologyVersion = -1;
            _nextDensityUpdateTick = 0;
            _nextSourceRebuildTick = 0;
            _nextCostRebuildTick = 0;
            _acceptedSourceCount = 0;
            _sourcePending = false;
            _hasFlowField = false;
            _hasTopologyReferenceFlowField = false;
            _flowFieldDataVersion++;
            _flowCellCacheVersion = -1;

            for (int i = 0; i < _nativeDensitySmoothedCost.Length; i++)
                _nativeDensitySmoothedCost[i] = 0f;
            FillIntArray(_nativeRecoveryCacheVersions, -1);
        }

        public void EnsureCapacity(int capacity)
        {
            if (capacity <= _monsterCapacity)
                return;

            int next = Math.Max(64, _monsterCapacity);
            while (next < capacity)
                next *= 2;

            DisposeMonsterColumns();

            _nativeMeta = new NativeArray<MonsterMetaData>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeMotion = new NativeArray<MonsterMotionData>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeStatus = new NativeArray<MonsterStatusData>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeAttack = new NativeArray<MonsterAttackData>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativePresentation = new NativeArray<MonsterPresentationData>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativePositions = new NativeArray<float2>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeFineCellOfStorage = new NativeArray<int>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeNextStorageIndex = new NativeArray<int>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeSeparation = new NativeArray<float2>(next, Allocator.Persistent);
            _nativeAttackTriggered = new NativeArray<byte>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nativeAttackRequests = new NativeArray<MonsterAttackRequestData>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);

            if (_pendingMeleeAttacks.Length < next)
                Array.Resize(ref _pendingMeleeAttacks, next);

            _monsterCapacity = next;
        }

        public MonsterSimulationTickOutput Tick(in MonsterSimulationTickInput input)
        {
            MonsterWorld world = input.World;
            MonsterPlayerTargetBuffer players = input.Players;
            uint tick = input.Tick;
            float deltaTime = input.DeltaTime;
            float groundY = input.GroundY;
            int storageCount = world.StorageCount;

            _gridTransform = new RoomGridTransformData(
                _roomRoot.worldToLocalMatrix,
                _roomRoot.localToWorldMatrix,
                groundY,
                RoomSpatialData.HalfSize,
                RoomSpatialData.CellSize);

            if (storageCount > _monsterCapacity)
                EnsureCapacity(storageCount);

            // 1. 拷贝权威怪物列到持久 NativeArray，并在 Burst 内直接构建空间占用快照
            using (OccupancySnapshotBuildMarker.Auto())
            {
                if (storageCount > 0)
                {
                    NativeArray<MonsterMetaData>.Copy(world.Meta, 0, _nativeMeta, 0, storageCount);
                    NativeArray<MonsterMotionData>.Copy(world.Motion, 0, _nativeMotion, 0, storageCount);
                    NativeArray<MonsterStatusData>.Copy(world.Status, 0, _nativeStatus, 0, storageCount);
                    NativeArray<MonsterAttackData>.Copy(world.Attack, 0, _nativeAttack, 0, storageCount);
                    NativeArray<MonsterPresentationData>.Copy(world.Presentation, 0, _nativePresentation, 0, storageCount);
                }

                new MonsterOccupancyBuildJob
                {
                    StorageCount = storageCount,
                    FineWidth = _navigationGrid.Width,
                    FineHeight = _navigationGrid.Height,
                    GridTransform = _gridTransform,
                    BucketOrigin = _bucketOrigin,
                    BucketMax = _bucketMax,
                    InverseBucketSize = _inverseBucketSize,
                    BucketWidth = _bucketWidth,
                    BucketHeight = _bucketHeight,
                    Motion = _nativeMotion,
                    Positions = _nativePositions,
                    FineCellOfStorageIndex = _nativeFineCellOfStorage,
                    FineCellCounts = _nativeFineCellCounts,
                    BucketHeads = _nativeBucketHeads,
                    ActiveBuckets = _nativeActiveBuckets,
                    NextStorageIndex = _nativeNextStorageIndex,
                    ActiveBucketCount = _nativeActiveBucketCount,
                }.Run();
            }

            // 2. 按间隔更新导航密度代价
            using (DensityUpdateMarker.Auto())
                UpdateDensityIfDue(tick);

            // 3. 检查并更新多源流场
            using (FlowFieldUpdateMarker.Auto())
                UpdateFlowField(players, tick, groundY);

            if (storageCount == 0)
                return new MonsterSimulationTickOutput(_pendingMeleeAttacks, 0);

            // 4. 同步本 Tick 玩家目标（最多 4 名玩家）并刷新流场格缓存与脱困格恢复
            if (players.Count > 0)
            {
                NativeArray<Vector2>.Copy(players.Positions, 0, _nativePlayerPositions, 0, players.Count);
                NativeArray<byte>.Copy(players.CellWalkable, 0, _nativePlayerWalkable, 0, players.Count);
            }

            EnsureNativeWalkableSynced();
            RefreshFlowCellCacheNative();

            using (EntityTargetRecoveryMarker.Auto())
            {
                new MonsterFlowRecoveryJob
                {
                    StorageCount = storageCount,
                    Width = _navigationGrid.Width,
                    Height = _navigationGrid.Height,
                    HasFlowField = (byte)(_hasFlowField ? 1 : 0),
                    FlowFieldDataVersion = _flowFieldDataVersion,
                    GridTransform = _gridTransform,
                    FineCellOfStorageIndex = _nativeFineCellOfStorage,
                    WalkableCells = _nativeWalkableCells,
                    FlowCosts = _nativeFlowCosts,
                    FlowSourceIndices = _nativeFlowSourceIndices,
                    FlowCellData = _nativeFlowCellData,
                    RecoveryCacheVersions = _nativeRecoveryCacheVersions,
                }.Run();
            }

            // 5. 根据规模或显式配置选择同步 BurstRun 或多核并行依赖链 BurstSchedule
            bool scheduleParallel = ShouldScheduleParallel(storageCount);

            var stepJob = new MonsterEntityStepJob
            {
                GridWidth = _navigationGrid.Width,
                GridHeight = _navigationGrid.Height,
                Tick = tick,
                DeltaTime = deltaTime,
                GridTransform = _gridTransform,
                Meta = _nativeMeta,
                Configs = _nativeConfigs,
                FineCellOfStorageIndex = _nativeFineCellOfStorage,
                FlowCellData = _nativeFlowCellData,
                PlayerPositions = _nativePlayerPositions,
                PlayerWalkable = _nativePlayerWalkable,
                Separation = _nativeSeparation,
                WalkableCells = _nativeWalkableCells,
                Motion = _nativeMotion,
                Status = _nativeStatus,
                Attack = _nativeAttack,
                Presentation = _nativePresentation,
                AttackTriggered = _nativeAttackTriggered,
            };

            var collectJob = new MonsterAttackCollectJob
            {
                StorageCount = storageCount,
                AttackTriggered = _nativeAttackTriggered,
                Meta = _nativeMeta,
                Configs = _nativeConfigs,
                AttackRequests = _nativeAttackRequests,
                RequestCount = _nativeAttackRequestCount,
            };

            if (!scheduleParallel)
            {
                using (SeparationBuildMarker.Auto())
                {
                    new MonsterSeparationSymmetricJob
                    {
                        StorageCount = storageCount,
                        RadiusSqr = SeparationRadius * SeparationRadius,
                        InverseRadius = 1f / SeparationRadius,
                        Strength = SeparationStrength,
                        Positions = _nativePositions,
                        BucketHeads = _nativeBucketHeads,
                        ActiveBuckets = _nativeActiveBuckets,
                        ActiveBucketCount = _nativeActiveBucketCount,
                        NextStorageIndex = _nativeNextStorageIndex,
                        NeighborBucketIndices = _nativeNeighborBucketIndices,
                        Separation = _nativeSeparation,
                    }.Run();
                }

                using (EntityTickMarker.Auto())
                {
                    stepJob.Run(storageCount);
                    collectJob.Run();
                }
            }
            else
            {
                // 并行路径通过 JobHandle 串联 Separation -> EntityStep -> AttackCollect，只在末尾执行一次 Complete()。
                JobHandle separationHandle;
                using (SeparationBuildMarker.Auto())
                {
                    separationHandle = new MonsterSeparationGatherJob
                    {
                        BucketOrigin = _bucketOrigin,
                        BucketMax = _bucketMax,
                        InverseBucketSize = _inverseBucketSize,
                        BucketWidth = _bucketWidth,
                        BucketHeight = _bucketHeight,
                        RadiusSqr = SeparationRadius * SeparationRadius,
                        InverseRadius = 1f / SeparationRadius,
                        Strength = SeparationStrength,
                        Positions = _nativePositions,
                        BucketHeads = _nativeBucketHeads,
                        NextStorageIndex = _nativeNextStorageIndex,
                        Separation = _nativeSeparation,
                    }.Schedule(storageCount, ParallelBatchSize);
                }

                using (EntityTickMarker.Auto())
                {
                    JobHandle stepHandle = stepJob.Schedule(storageCount, ParallelBatchSize, separationHandle);
                    JobHandle collectHandle = collectJob.Schedule(stepHandle);
                    collectHandle.Complete();
                }
            }

            // 6. 在阶段返回前完成整块写回，保持 MonsterWorld 作为外部系统的唯一真相
            NativeArray<MonsterMotionData>.Copy(_nativeMotion, 0, world.Motion, 0, storageCount);
            NativeArray<MonsterStatusData>.Copy(_nativeStatus, 0, world.Status, 0, storageCount);
            NativeArray<MonsterAttackData>.Copy(_nativeAttack, 0, world.Attack, 0, storageCount);
            NativeArray<MonsterPresentationData>.Copy(_nativePresentation, 0, world.Presentation, 0, storageCount);

            int meleeAttackCount = _nativeAttackRequestCount.Value;
            if (meleeAttackCount > 0)
                NativeArray<MonsterAttackRequestData>.Copy(_nativeAttackRequests, 0, _pendingMeleeAttacks, 0, meleeAttackCount);

            return new MonsterSimulationTickOutput(_pendingMeleeAttacks, meleeAttackCount);
        }

        public bool TryGetFlowFieldDebugCell(int x, int y, out FlowFieldCellDebugData cell)
        {
            if (!_hasFlowField)
            {
                cell = default;
                return false;
            }

            return _flowField.TryGetDebugCell(x, y, out cell);
        }

        public bool TryGetTopologyReferenceFlowFieldDebugCell(
            int x,
            int y,
            out FlowFieldCellDebugData cell)
        {
            if (!_hasTopologyReferenceFlowField)
            {
                cell = default;
                return false;
            }

            return _topologyReferenceFlowField.TryGetDebugCell(x, y, out cell);
        }

        public bool IsFlowProgressCorrectionCell(int x, int y)
        {
            if (!_hasFlowField || !_hasTopologyReferenceFlowField ||
                !_flowField.TryGet(x, y, out Vector2 densityDirection, out _) ||
                !_topologyReferenceFlowField.TryGet(x, y, out Vector2 topologyDirection, out _))
            {
                return false;
            }

            return densityDirection.sqrMagnitude > 0.000001f &&
                   topologyDirection.sqrMagnitude > 0.000001f &&
                   Vector2.Dot(densityDirection, topologyDirection) <= 0f;
        }

        public Vector2 GetRawSeparation(int storageIndex)
        {
            if (!_nativeSeparation.IsCreated || (uint)storageIndex >= (uint)_nativeSeparation.Length)
                return Vector2.zero;
            float2 value = _nativeSeparation[storageIndex];
            return new Vector2(value.x, value.y);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            DisposeMonsterColumns();
            DisposeIfCreated(ref _nativeConfigs);
            DisposeIfCreated(ref _nativePlayerPositions);
            DisposeIfCreated(ref _nativePlayerWalkable);
            DisposeIfCreated(ref _nativeWalkableCells);
            DisposeIfCreated(ref _nativeFineCellCounts);
            DisposeIfCreated(ref _nativeBucketHeads);
            DisposeIfCreated(ref _nativeActiveBuckets);
            DisposeIfCreated(ref _nativeNeighborBucketIndices);
            DisposeRefIfCreated(ref _nativeActiveBucketCount);

            DisposeIfCreated(ref _nativeDensityKernelX);
            DisposeIfCreated(ref _nativeDensityKernelY);
            DisposeIfCreated(ref _nativeDensityKernelWeight);
            DisposeIfCreated(ref _nativeDensityInfluence);
            DisposeIfCreated(ref _nativeDensitySmoothedCost);
            DisposeIfCreated(ref _nativeDensityOutputCost);

            DisposeIfCreated(ref _nativeFlowCosts);
            DisposeIfCreated(ref _nativeFlowDirections);
            DisposeIfCreated(ref _nativeFlowSourceIndices);
            DisposeIfCreated(ref _nativeTopoFlowCosts);
            DisposeIfCreated(ref _nativeTopoFlowDirections);
            DisposeIfCreated(ref _nativeTopoFlowSourceIndices);
            DisposeIfCreated(ref _nativeFlowCellData);
            DisposeIfCreated(ref _nativeRecoveryCacheVersions);
            DisposeRefIfCreated(ref _nativeAttackRequestCount);
        }

        private bool ShouldScheduleParallel(int storageCount) =>
            _scheduleMode switch
            {
                BurstJobScheduleMode.SynchronousRun => false,
                BurstJobScheduleMode.ParallelSchedule => true,
                _ => storageCount >= DefaultParallelThreshold,
            };

        private void EnsureNativeWalkableSynced()
        {
            byte[] walkable = _navigationGrid.GetWalkableKernel();
            if (_cachedWalkableTopologyVersion == _navigationGrid.TopologyVersion)
                return;

            NativeArray<byte>.Copy(walkable, 0, _nativeWalkableCells, 0, walkable.Length);
            _cachedWalkableTopologyVersion = _navigationGrid.TopologyVersion;
        }

        private void UpdateDensityIfDue(uint tick)
        {
            if (!MonsterMath.HasReached(tick, _nextDensityUpdateTick))
                return;

            _nextDensityUpdateTick = tick + DensityUpdateIntervalTicks;
            EnsureNativeWalkableSynced();

            using (DensityKernelMarker.Auto())
            {
                new MonsterDensityJob
                {
                    Width = _navigationGrid.Width,
                    Height = _navigationGrid.Height,
                    CostPerInfluence = CostPerInfluence,
                    MaxDensityCost = MaxDensityCost,
                    SmoothFactor = DensitySmoothFactor,
                    MonsterCounts = _nativeFineCellCounts,
                    WalkableCells = _nativeWalkableCells,
                    KernelX = _nativeDensityKernelX,
                    KernelY = _nativeDensityKernelY,
                    KernelWeight = _nativeDensityKernelWeight,
                    Influence = _nativeDensityInfluence,
                    SmoothedCost = _nativeDensitySmoothedCost,
                    OutputCost = _nativeDensityOutputCost,
                }.Run();
            }

            NativeArray<ushort>.Copy(_nativeDensityOutputCost, 0, _densityOutputScratch, 0, _densityOutputScratch.Length);
            _navigationGrid.ReplaceDensityCost(_densityOutputScratch);
        }

        private void RefreshFlowCellCacheNative()
        {
            if (_flowCellCacheVersion == _flowFieldDataVersion)
                return;

            using (EntityTargetCacheMarker.Auto())
            {
                int cellCount = _navigationGrid.Width * _navigationGrid.Height;
                if (_hasFlowField)
                {
                    NativeArray<int>.Copy(_flowField.Costs, 0, _nativeFlowCosts, 0, cellCount);
                    NativeArray<Vector2>.Copy(_flowField.Directions, 0, _nativeFlowDirections, 0, cellCount);
                    NativeArray<int>.Copy(_flowField.SourceIndices, 0, _nativeFlowSourceIndices, 0, cellCount);
                }

                if (_hasTopologyReferenceFlowField)
                {
                    NativeArray<int>.Copy(_topologyReferenceFlowField.Costs, 0, _nativeTopoFlowCosts, 0, cellCount);
                    NativeArray<Vector2>.Copy(_topologyReferenceFlowField.Directions, 0, _nativeTopoFlowDirections, 0, cellCount);
                    NativeArray<int>.Copy(_topologyReferenceFlowField.SourceIndices, 0, _nativeTopoFlowSourceIndices, 0, cellCount);
                }

                new MonsterFlowCellCacheJob
                {
                    Width = _navigationGrid.Width,
                    Height = _navigationGrid.Height,
                    HasFlowField = (byte)(_hasFlowField ? 1 : 0),
                    HasTopologyReferenceFlowField = (byte)(_hasTopologyReferenceFlowField ? 1 : 0),
                    GridTransform = _gridTransform,
                    WalkableCells = _nativeWalkableCells,
                    FlowCosts = _nativeFlowCosts,
                    FlowDirections = _nativeFlowDirections,
                    FlowSourceIndices = _nativeFlowSourceIndices,
                    TopologyFlowCosts = _nativeTopoFlowCosts,
                    TopologyFlowDirections = _nativeTopoFlowDirections,
                    TopologyFlowSourceIndices = _nativeTopoFlowSourceIndices,
                    FlowCellData = _nativeFlowCellData,
                }.Run();

                _flowCellCacheVersion = _flowFieldDataVersion;
            }
        }

        private void UpdateFlowField(MonsterPlayerTargetBuffer players, uint tick, float groundY)
        {
            CaptureCurrentSourceCells(players, groundY);

            bool sourceChanged = EvaluateSourceChange(
                players.Count,
                out bool sourceStructureChanged,
                out bool sourceMovedFarEnough);

            bool topologyChanged = _lastTopologyVersion != _navigationGrid.TopologyVersion;
            bool costChanged = _lastCostVersion != _navigationGrid.CostVersion;
            bool topologyReferenceCostChanged =
                _lastTopologyReferenceCostVersion != _navigationGrid.TopologyReferenceCostVersion;

            if (sourceChanged)
            {
                if (!_sourcePending)
                {
                    _sourcePending = true;
                    _sourceDirtySinceTick = tick;
                }
            }
            else
            {
                _sourcePending = false;
            }

            if (topologyChanged)
            {
                using (TopologyRebuildMarker.Auto())
                    RebuildFlowFieldWithCurrentSources(players.Count, tick, true);
                TopologyRebuildCount++;
                LastRebuildTick = tick;
                return;
            }

            if (sourceStructureChanged)
            {
                using (SourceRebuildMarker.Auto())
                    RebuildFlowFieldWithCurrentSources(players.Count, tick, true);
                SourceRebuildCount++;
                LastRebuildTick = tick;
                return;
            }

            bool sourceIntervalReached = MonsterMath.HasReached(tick, _nextSourceRebuildTick);
            bool sourceMaxStaleReached =
                _sourcePending &&
                MonsterMath.HasReached(tick, _sourceDirtySinceTick + SourceMaxStaleTicks);

            if (sourceChanged &&
                sourceIntervalReached &&
                (sourceMovedFarEnough || sourceMaxStaleReached))
            {
                using (SourceRebuildMarker.Auto())
                    RebuildFlowFieldWithCurrentSources(players.Count, tick, true);
                SourceRebuildCount++;
                LastRebuildTick = tick;
                return;
            }

            if (costChanged && MonsterMath.HasReached(tick, _nextCostRebuildTick))
            {
                using (CostRebuildMarker.Auto())
                    RebuildFlowFieldWithCurrentSources(
                        players.Count,
                        tick,
                        sourceChanged || topologyReferenceCostChanged);
                CostRebuildCount++;
                LastRebuildTick = tick;
            }
        }

        private void CaptureCurrentSourceCells(MonsterPlayerTargetBuffer players, float groundY)
        {
            MonsterPlayerTarget[] items = players.Items;
            for (int i = 0; i < players.Count; i++)
            {
                Vector2 position = items[i].Position;
                Vector3 worldPosition = new Vector3(position.x, groundY, position.y);
                if (RoomSpatialUtility.WorldToCell(_roomRoot, worldPosition, out Vector2Int cell))
                {
                    _currentSourceCells[i] = cell;
                    _currentSourceValid[i] = true;
                }
                else
                {
                    _currentSourceValid[i] = false;
                }
            }

            for (int i = players.Count; i < MonsterPlayerTargetBuffer.MaximumCapacity; i++)
                _currentSourceValid[i] = false;
        }

        private bool EvaluateSourceChange(int playerCount, out bool structureChanged, out bool movedFarEnough)
        {
            structureChanged = _acceptedSourceCount != playerCount;
            movedFarEnough = false;
            bool changed = structureChanged;
            int count = Mathf.Min(playerCount, _acceptedSourceCount);

            for (int i = 0; i < count; i++)
            {
                if (_currentSourceValid[i] != _acceptedSourceValid[i])
                {
                    structureChanged = true;
                    changed = true;
                    continue;
                }

                if (!_currentSourceValid[i])
                    continue;

                Vector2Int current = _currentSourceCells[i];
                Vector2Int accepted = _acceptedSourceCells[i];
                int dx = Mathf.Abs(current.x - accepted.x);
                int dy = Mathf.Abs(current.y - accepted.y);
                if (dx == 0 && dy == 0)
                    continue;

                changed = true;
                if (Mathf.Max(dx, dy) >= SourceRebuildDistanceCells)
                    movedFarEnough = true;
            }

            return changed;
        }

        private void RebuildFlowFieldWithCurrentSources(
            int playerCount,
            uint tick,
            bool rebuildTopologyReference)
        {
            using (AcceptSourcesMarker.Auto())
                AcceptCurrentSources(playerCount);

            using (BuildSourcesMarker.Auto())
                BuildAcceptedFlowSources();

            RebuildFlowField(tick, rebuildTopologyReference);
        }

        private void AcceptCurrentSources(int playerCount)
        {
            int oldCount = _acceptedSourceCount;
            _acceptedSourceCount = playerCount;
            for (int i = 0; i < playerCount; i++)
            {
                _acceptedSourceCells[i] = _currentSourceCells[i];
                _acceptedSourceValid[i] = _currentSourceValid[i];
            }

            for (int i = playerCount; i < oldCount; i++)
                _acceptedSourceValid[i] = false;

            _sourcePending = false;
        }

        private void BuildAcceptedFlowSources()
        {
            _flowSources.Clear();
            for (int i = 0; i < _acceptedSourceCount; i++)
            {
                if (_acceptedSourceValid[i])
                    AddPlayerFlowSources(_acceptedSourceCells[i], i);
            }
        }

        private void RebuildFlowField(uint tick, bool rebuildTopologyReference)
        {
            using (FlowFieldBuildMarker.Auto())
            {
                NavigationGridKernelData kernelData;
                using (GetKernelDataMarker.Auto())
                    kernelData = _navigationGrid.GetKernelData();

                using (SolveMarker.Auto())
                    _hasFlowField = _flowField.Build(kernelData, _flowSources);
            }

            if (rebuildTopologyReference)
            {
                using (TopologyReferenceBuildMarker.Auto())
                {
                    NavigationGridKernelData kernelData;
                    using (TopologyReferenceGetKernelDataMarker.Auto())
                        kernelData = _navigationGrid.GetTopologyReferenceKernelData();

                    using (TopologyReferenceSolveMarker.Auto())
                        _hasTopologyReferenceFlowField = _topologyReferenceFlowField.Build(kernelData, _flowSources);
                }
            }

            _lastTopologyVersion = _navigationGrid.TopologyVersion;
            _lastCostVersion = _navigationGrid.CostVersion;
            if (rebuildTopologyReference)
                _lastTopologyReferenceCostVersion = _navigationGrid.TopologyReferenceCostVersion;

            _nextSourceRebuildTick = tick + SourceRebuildIntervalTicks;
            _nextCostRebuildTick = tick + CostRebuildIntervalTicks;
            _flowFieldDataVersion++;
        }

        private void AddPlayerFlowSources(Vector2Int playerCell, int sourceIndex)
        {
            bool added = false;
            for (int i = 0; i < FlowGoalOffsets.Length; i++)
            {
                int x = playerCell.x + FlowGoalOffsets[i].x;
                int y = playerCell.y + FlowGoalOffsets[i].y;
                if ((uint)x >= RoomSpatialData.GridSize ||
                    (uint)y >= RoomSpatialData.GridSize ||
                    !_navigationGrid.IsWalkable(x, y))
                    continue;

                _flowSources.Add(new FlowFieldSource(x, y, sourceIndex));
                added = true;
            }

            if (!added && TryResolveWalkableCell(playerCell, out Vector2Int fallback))
                _flowSources.Add(new FlowFieldSource(fallback.x, fallback.y, sourceIndex));
        }

        private bool TryResolveWalkableCell(Vector2Int source, out Vector2Int result)
        {
            if (_navigationGrid.IsWalkable(source.x, source.y))
            {
                result = source;
                return true;
            }

            for (int radius = 1; radius < RoomSpatialData.GridSize; radius++)
            {
                int minX = Mathf.Max(0, source.x - radius);
                int maxX = Mathf.Min(RoomSpatialData.GridSize - 1, source.x + radius);
                int minY = Mathf.Max(0, source.y - radius);
                int maxY = Mathf.Min(RoomSpatialData.GridSize - 1, source.y + radius);

                int bestDistanceSqr = int.MaxValue;
                Vector2Int best = default;
                bool found = false;

                for (int y = minY; y <= maxY; y++)
                {
                    for (int x = minX; x <= maxX; x++)
                    {
                        if (x != minX && x != maxX && y != minY && y != maxY)
                            continue;
                        if (!_navigationGrid.IsWalkable(x, y))
                            continue;

                        int dx = x - source.x;
                        int dy = y - source.y;
                        int distanceSqr = dx * dx + dy * dy;
                        if (distanceSqr >= bestDistanceSqr)
                            continue;

                        bestDistanceSqr = distanceSqr;
                        best = new Vector2Int(x, y);
                        found = true;
                    }
                }

                if (found)
                {
                    result = best;
                    return true;
                }
            }

            result = default;
            return false;
        }

        private void BuildNeighborBucketLookup()
        {
            FillIntArray(_nativeNeighborBucketIndices, -1);
            for (int y = 0; y < _bucketHeight; y++)
            {
                for (int x = 0; x < _bucketWidth; x++)
                {
                    int bucket = y * _bucketWidth + x;
                    int start = bucket * MonsterSeparationSymmetricJob.NeighborBucketCount;
                    for (int i = 0; i < MonsterSeparationSymmetricJob.NeighborBucketCount; i++)
                    {
                        int nx = x + HalfNeighborBuckets[i].x;
                        int ny = y + HalfNeighborBuckets[i].y;
                        if ((uint)nx >= (uint)_bucketWidth || (uint)ny >= (uint)_bucketHeight)
                            continue;

                        _nativeNeighborBucketIndices[start + i] = ny * _bucketWidth + nx;
                    }
                }
            }
        }

        private void BuildDensityKernelArrays()
        {
            int size = DensityRadiusCells * 2 + 1;
            int kernelCount = size * size;
            _nativeDensityKernelX = new NativeArray<sbyte>(kernelCount, Allocator.Persistent);
            _nativeDensityKernelY = new NativeArray<sbyte>(kernelCount, Allocator.Persistent);
            _nativeDensityKernelWeight = new NativeArray<byte>(kernelCount, Allocator.Persistent);

            int index = 0;
            for (int y = -DensityRadiusCells; y <= DensityRadiusCells; y++)
            {
                for (int x = -DensityRadiusCells; x <= DensityRadiusCells; x++)
                {
                    int absX = x < 0 ? -x : x;
                    int absY = y < 0 ? -y : y;
                    int distance = absX > absY ? absX : absY;
                    _nativeDensityKernelX[index] = (sbyte)x;
                    _nativeDensityKernelY[index] = (sbyte)y;
                    _nativeDensityKernelWeight[index] = (byte)(DensityRadiusCells + 1 - distance);
                    index++;
                }
            }
        }

        private void DisposeMonsterColumns()
        {
            DisposeIfCreated(ref _nativeMeta);
            DisposeIfCreated(ref _nativeMotion);
            DisposeIfCreated(ref _nativeStatus);
            DisposeIfCreated(ref _nativeAttack);
            DisposeIfCreated(ref _nativePresentation);
            DisposeIfCreated(ref _nativePositions);
            DisposeIfCreated(ref _nativeFineCellOfStorage);
            DisposeIfCreated(ref _nativeNextStorageIndex);
            DisposeIfCreated(ref _nativeSeparation);
            DisposeIfCreated(ref _nativeAttackTriggered);
            DisposeIfCreated(ref _nativeAttackRequests);
        }

        private static void FillIntArray(NativeArray<int> array, int value)
        {
            for (int i = 0; i < array.Length; i++)
                array[i] = value;
        }

        private static void DisposeIfCreated<T>(ref NativeArray<T> array) where T : struct
        {
            if (array.IsCreated)
            {
                array.Dispose();
                array = default;
            }
        }

        private static void DisposeRefIfCreated<T>(ref NativeReference<T> reference) where T : unmanaged
        {
            if (reference.IsCreated)
            {
                reference.Dispose();
                reference = default;
            }
        }

        private static void CalculateWorldBounds(
            Transform roomRoot,
            float halfSize,
            out Vector2 min,
            out Vector2 max)
        {
            Vector3 a = roomRoot.TransformPoint(new Vector3(-halfSize, 0f, -halfSize));
            Vector3 b = roomRoot.TransformPoint(new Vector3(-halfSize, 0f, halfSize));
            Vector3 c = roomRoot.TransformPoint(new Vector3(halfSize, 0f, -halfSize));
            Vector3 d = roomRoot.TransformPoint(new Vector3(halfSize, 0f, halfSize));

            min = new Vector2(
                Mathf.Min(a.x, b.x, c.x, d.x),
                Mathf.Min(a.z, b.z, c.z, d.z));
            max = new Vector2(
                Mathf.Max(a.x, b.x, c.x, d.x),
                Mathf.Max(a.z, b.z, c.z, d.z));
        }
    }
}
