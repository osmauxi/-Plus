using System;
using ProjectGame.Core.Spatial;
using Unity.Profiling;
using UnityEngine;

namespace ProjectGame.HotFix.Gameplay.Monsters
{
    public readonly struct MonsterSpatialNodeDebugData
    {
        public readonly Vector2 Center;
        public readonly float Size;
        public readonly byte Depth;
        public readonly int MonsterCount;
        public readonly bool IsLeaf;
        public readonly uint MortonCode;

        public MonsterSpatialNodeDebugData(
            Vector2 center,
            float size,
            byte depth,
            int monsterCount,
            bool isLeaf,
            uint mortonCode)
        {
            Center = center;
            Size = size;
            Depth = depth;
            MonsterCount = monsterCount;
            IsLeaf = isLeaf;
            MortonCode = mortonCode;
        }
    }

    public readonly struct MonsterSpatialIndexDiagnostics
    {
        public readonly int BuildCount;
        public readonly int QueryCount;
        public readonly long TotalCandidateCount;
        public readonly long TotalVisitedNodeCount;
        public readonly int P50CandidateCount;
        public readonly int P95CandidateCount;
        public readonly int MaximumCandidateCount;
        public readonly int P50VisitedNodeCount;
        public readonly int P95VisitedNodeCount;
        public readonly int MaximumVisitedNodeCount;

        public MonsterSpatialIndexDiagnostics(
            int buildCount,
            int queryCount,
            long totalCandidateCount,
            long totalVisitedNodeCount,
            int p50CandidateCount,
            int p95CandidateCount,
            int maximumCandidateCount,
            int p50VisitedNodeCount,
            int p95VisitedNodeCount,
            int maximumVisitedNodeCount)
        {
            BuildCount = buildCount;
            QueryCount = queryCount;
            TotalCandidateCount = totalCandidateCount;
            TotalVisitedNodeCount = totalVisitedNodeCount;
            P50CandidateCount = p50CandidateCount;
            P95CandidateCount = p95CandidateCount;
            MaximumCandidateCount = maximumCandidateCount;
            P50VisitedNodeCount = p50VisitedNodeCount;
            P95VisitedNodeCount = p95VisitedNodeCount;
            MaximumVisitedNodeCount = maximumVisitedNodeCount;
        }
    }

    /// <summary>
    /// 房间级空间索引适配器。HotFix 负责 MonsterWorld、生命周期和诊断，
    /// 纯四叉树数组与紧密循环由 AOT Kernel 执行。
    /// </summary>
    public sealed class MonsterSpatialIndex
    {
        public const int BaseDepth = MonsterQuadTreeKernel.BaseDepth;
        public const int MaxDepth = MonsterQuadTreeKernel.MaxDepth;
        public const int SplitThreshold = MonsterQuadTreeKernel.SplitThreshold;

        private static readonly ProfilerMarker BuildMarker =
            new("Monster.SpatialIndex.Build");
        private static readonly ProfilerMarker QueryMarker =
            new("Monster.SpatialIndex.Query");

        // 四叉树内核，负责索引构建和查询
        private readonly MonsterQuadTreeKernel _kernel;
        // 原生非托管四叉树，供弹丸 Burst 窄相直接借用只读视图
        private readonly MonsterNativeQuadTree _nativeTree;
        //保存每个slot的位置
        private Vector2[] _spatialPositions;
        private bool _isBuilt;
        private bool _isNativeBuilt;
        private bool _performanceDiagnosticsEnabled;
        private int[] _candidateCountHistogram;
        private int[] _visitedNodeCountHistogram;
        private int _diagnosticBuildCount;
        private int _diagnosticQueryCount;
        private long _diagnosticTotalCandidateCount;
        private long _diagnosticTotalVisitedNodeCount;
        private int _diagnosticMaximumCandidateCount;
        private int _diagnosticMaximumVisitedNodeCount;

        public bool IsBuilt => _isBuilt || _isNativeBuilt;
        public bool IsPerformanceDiagnosticsEnabled => _performanceDiagnosticsEnabled;
        public int BuildVersion { get; private set; }
        public int RelocateVersion { get; private set; }
        public int NodeCount => _isNativeBuilt && !_isBuilt ? _nativeTree.NodeCount : _kernel.NodeCount;
        public Vector2 RootCenter => _kernel.RootCenter;
        public float RootSize => _kernel.RootSize;
        internal float BaseRegionHalfSize => _kernel.BaseRegionHalfSize;
        public Vector2 LastQueryStart { get; private set; }
        public Vector2 LastQueryEnd { get; private set; }
        public float LastQueryRadius { get; private set; }
        public int LastQueryCandidateCount { get; private set; }
        public int LastQueryVisitedNodeCount { get; private set; }
        public bool HasQueryDebugData { get; private set; }

        public MonsterSpatialIndex(Transform roomRoot, float roomHalfSize, int initialMonsterCapacity)
        {
            CalculateWorldBounds(roomRoot, roomHalfSize, out Vector2 min, out Vector2 max);
            Vector2 rootCenter = (min + max) * 0.5f;
            float rootHalfSize = Mathf.Max(max.x - min.x, max.y - min.y) * 0.5f;
            //AOT内核不直接绑定到MonsterWorld，而是通过HotFix层传入位置数组
            _spatialPositions = new Vector2[initialMonsterCapacity];
            _kernel = new MonsterQuadTreeKernel(rootCenter, rootHalfSize, initialMonsterCapacity);
            _kernel.SetPositionBuffer(_spatialPositions);
            _nativeTree = new MonsterNativeQuadTree(rootCenter, rootHalfSize, initialMonsterCapacity);
        }

        public void Invalidate()
        {
            _isBuilt = false;
            _isNativeBuilt = false;
            RelocateVersion = 0;
        }

        /// <summary>
        /// Editor Gizmo 绘制入口。若当前帧已建好原生四叉树则直接复用其节点，仅在两棵树均未构建时按需补建。
        /// </summary>
        public void EnsureBuiltForDebug(MonsterWorld world)
        {
            if (_isNativeBuilt)
                return;
            EnsureBuilt(world);
        }

        public void BeginPerformanceDiagnostics()
        {
            _candidateCountHistogram = new int[_spatialPositions.Length + 1];
            _visitedNodeCountHistogram = new int[_kernel.NodeCapacity + 1];
            _diagnosticBuildCount = 0;
            _diagnosticQueryCount = 0;
            _diagnosticTotalCandidateCount = 0L;
            _diagnosticTotalVisitedNodeCount = 0L;
            _diagnosticMaximumCandidateCount = 0;
            _diagnosticMaximumVisitedNodeCount = 0;
            _performanceDiagnosticsEnabled = true;
        }

        public MonsterSpatialIndexDiagnostics EndPerformanceDiagnostics()
        {
            _performanceDiagnosticsEnabled = false;
            return new MonsterSpatialIndexDiagnostics(
                _diagnosticBuildCount,
                _diagnosticQueryCount,
                _diagnosticTotalCandidateCount,
                _diagnosticTotalVisitedNodeCount,
                Percentile(_candidateCountHistogram, _diagnosticQueryCount, 0.50f),
                Percentile(_candidateCountHistogram, _diagnosticQueryCount, 0.95f),
                _diagnosticMaximumCandidateCount,
                Percentile(_visitedNodeCountHistogram, _diagnosticQueryCount, 0.50f),
                Percentile(_visitedNodeCountHistogram, _diagnosticQueryCount, 0.95f),
                _diagnosticMaximumVisitedNodeCount);
        }

        public void Clear()
        {
            _kernel.Clear();
            _nativeTree.Clear();
            _isBuilt = false;
            _isNativeBuilt = false;
            HasQueryDebugData = false;
            LastQueryCandidateCount = 0;
            LastQueryVisitedNodeCount = 0;
        }

        public void EnsureDisposed()
        {
            Clear();
            _nativeTree.Dispose();
        }

        public void Add(MonsterWorld world, int storageIndex)
        {
            if (_isBuilt)
            {
                Vector2 position = world.Motion[storageIndex].Position;
                _spatialPositions[storageIndex] = position;
                _kernel.Add(storageIndex, position);
            }

            if (_isNativeBuilt)
            {
                _nativeTree.Add(
                    storageIndex,
                    world.Motion[storageIndex],
                    world.Meta[storageIndex],
                    world.GetEntityId(storageIndex));
                RelocateVersion++;
            }
        }

        public void Remove(int storageIndex)
        {
            if (_isBuilt)
                _kernel.Remove(storageIndex);

            if (_isNativeBuilt)
                _nativeTree.MarkDeadAndRemove(storageIndex);
        }

        public void Relocate(MonsterWorld world, int storageIndex)
        {
            if (_isBuilt)
            {
                Vector2 position = world.Motion[storageIndex].Position;
                _spatialPositions[storageIndex] = position;
                _kernel.Relocate(storageIndex, position);
            }

            if (_isNativeBuilt)
            {
                _nativeTree.Relocate(storageIndex, world.Motion[storageIndex]);
                RelocateVersion++;
            }
        }
        /// <summary>
        /// 子弹使用的查询接口，查询从 start 到 end 的圆形扫掠区域内的所有怪物索引
        /// 结果存储在results数组中，返回结果数量
        /// </summary>
        public int QuerySweptCircle(
            MonsterWorld world,
            Vector2 start,
            Vector2 end,
            float radius,
            int[] results)
        {
            //没有活着的怪物时，直接返回0
            if (world.AliveCount == 0)
            {
                LastQueryStart = start;
                LastQueryEnd = end;
                LastQueryRadius = radius;
                LastQueryCandidateCount = 0;
                LastQueryVisitedNodeCount = 0;
                HasQueryDebugData = true;
                return 0;
            }

            // 当本帧弹丸 Burst 窄相已建好原生四叉树时，直接复用原生树执行候选查询，避免范围特殊效果重复构建第二棵托管四叉树。
            if (_isNativeBuilt)
                return QuerySweptCircleNative(world, start, end, radius, results);

            EnsureBuilt(world);

            using (QueryMarker.Auto())
            {
                LastQueryStart = start;
                LastQueryEnd = end;
                LastQueryRadius = radius;
                HasQueryDebugData = true;

                int resultCount = _kernel.QuerySweptCircle(start, end, radius, results);
                int visitedNodeCount = _kernel.LastQueryVisitedNodeCount;
                LastQueryCandidateCount = resultCount;
                LastQueryVisitedNodeCount = visitedNodeCount;
                if (_performanceDiagnosticsEnabled)
                {
                    _diagnosticQueryCount++;
                    _diagnosticTotalCandidateCount += resultCount;
                    _diagnosticTotalVisitedNodeCount += visitedNodeCount;
                    _diagnosticMaximumCandidateCount = Math.Max(_diagnosticMaximumCandidateCount, resultCount);
                    _diagnosticMaximumVisitedNodeCount = Math.Max(_diagnosticMaximumVisitedNodeCount, visitedNodeCount);
                    _candidateCountHistogram[resultCount]++;
                    _visitedNodeCountHistogram[visitedNodeCount]++;
                }
                return resultCount;
            }
        }

        /// <summary>
        /// 原生四叉树候选查询入口（供范围特殊效果及 Burst 房间模式统一复用当帧原生树，每 Tick 最多构建一次）。
        /// </summary>
        public int QuerySweptCircleNative(
            MonsterWorld world,
            Vector2 start,
            Vector2 end,
            float radius,
            int[] results)
        {
            if (world.AliveCount == 0)
            {
                LastQueryStart = start;
                LastQueryEnd = end;
                LastQueryRadius = radius;
                LastQueryCandidateCount = 0;
                LastQueryVisitedNodeCount = 0;
                HasQueryDebugData = true;
                return 0;
            }

            EnsureNativeBuilt(world);

            using (QueryMarker.Auto())
            {
                LastQueryStart = start;
                LastQueryEnd = end;
                LastQueryRadius = radius;
                HasQueryDebugData = true;

                int resultCount = _nativeTree.QuerySweptCircle(start, end, radius, results, out int visitedNodeCount);
                LastQueryCandidateCount = resultCount;
                LastQueryVisitedNodeCount = visitedNodeCount;
                if (_performanceDiagnosticsEnabled)
                    RecordNativeQueryDiagnostics(resultCount, visitedNodeCount);
                return resultCount;
            }
        }

        public bool TryGetDebugNode(int nodeIndex, out MonsterSpatialNodeDebugData data)
        {
            if (_isNativeBuilt && !_isBuilt)
            {
                if (!_nativeTree.TryGetNode(nodeIndex, out MonsterNativeQuadNode nativeNode))
                {
                    data = default;
                    return false;
                }

                data = new MonsterSpatialNodeDebugData(
                    nativeNode.Center,
                    nativeNode.HalfSize * 2f,
                    nativeNode.Depth,
                    nativeNode.Count,
                    nativeNode.FirstChild < 0,
                    nativeNode.MortonCode);
                return true;
            }

            if (!_kernel.TryGetNode(nodeIndex, out MonsterQuadTreeNodeData node))
            {
                data = default;
                return false;
            }

            data = new MonsterSpatialNodeDebugData(
                node.Center,
                node.Size,
                node.Depth,
                node.MonsterCount,
                node.IsLeaf,
                node.MortonCode);
            return true;
        }
        /// <summary>
        /// 查询前确保索引已构建，且是最新的
        /// </summary>
        internal void EnsureBuilt(MonsterWorld world)
        {
            if (_isBuilt)
                return;

            using (BuildMarker.Auto())
            {
                for (int storageIndex = 0; storageIndex < world.StorageCount; storageIndex++)
                    _spatialPositions[storageIndex] = world.Motion[storageIndex].Position;

                _kernel.Build(_spatialPositions, world.StorageCount);
                _isBuilt = true;
                BuildVersion++;
                if (_performanceDiagnosticsEnabled)
                    _diagnosticBuildCount++;
            }
        }

        public MonsterNativeQuadTreeReadOnlyView EnsureNativeView(MonsterWorld world, float monsterHitRadius)
        {
            if (world.AliveCount == 0)
                return default;

            EnsureNativeBuilt(world);
            return _nativeTree.CreateReadOnlyView(monsterHitRadius);
        }

        private void EnsureNativeBuilt(MonsterWorld world)
        {
            if (_isNativeBuilt)
                return;

            using (BuildMarker.Auto())
            {
                _nativeTree.Build(world.Motion, world.Meta, world.EntityIds, world.StorageCount);
                _isNativeBuilt = true;
                BuildVersion++;
                if (_performanceDiagnosticsEnabled)
                    _diagnosticBuildCount++;
            }
        }

        public void RecordNativeQueryDiagnostics(int candidateCount, int visitedNodeCount)
        {
            if (!_performanceDiagnosticsEnabled)
                return;

            _diagnosticQueryCount++;
            _diagnosticTotalCandidateCount += candidateCount;
            _diagnosticTotalVisitedNodeCount += visitedNodeCount;
            _diagnosticMaximumCandidateCount = Math.Max(_diagnosticMaximumCandidateCount, candidateCount);
            _diagnosticMaximumVisitedNodeCount = Math.Max(_diagnosticMaximumVisitedNodeCount, visitedNodeCount);

            if (_candidateCountHistogram != null && _candidateCountHistogram.Length > 0)
            {
                int candidateBin = Math.Clamp(candidateCount, 0, _candidateCountHistogram.Length - 1);
                _candidateCountHistogram[candidateBin]++;
            }

            if (_visitedNodeCountHistogram != null && _visitedNodeCountHistogram.Length > 0)
            {
                int visitedBin = Math.Clamp(visitedNodeCount, 0, _visitedNodeCountHistogram.Length - 1);
                _visitedNodeCountHistogram[visitedBin]++;
            }
        }

        internal uint GetBaseRegionCode(Vector2 position) => _kernel.GetBaseRegionCode(position);

        internal Vector2 GetBaseRegionCenter(uint regionCode) => _kernel.GetBaseRegionCenter(regionCode);

        public void EnsureCapacity(int count)
        {
            _nativeTree.EnsureCapacity(count);
            if (_spatialPositions.Length >= count)
                return;

            int previousCapacity = _spatialPositions.Length;
            int capacity = Math.Max(count, previousCapacity == 0 ? 64 : previousCapacity * 2);
            Array.Resize(ref _spatialPositions, capacity);
            _kernel.EnsureCapacity(capacity);
            _kernel.SetPositionBuffer(_spatialPositions);
        }

        private static int Percentile(int[] histogram, int sampleCount, float percentile)
        {
            if (sampleCount == 0)
                return 0;

            int target = Mathf.CeilToInt(sampleCount * percentile);
            int accumulated = 0;
            for (int value = 0; value < histogram.Length; value++)
            {
                accumulated += histogram[value];
                if (accumulated >= target)
                    return value;
            }
            return histogram.Length - 1;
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
