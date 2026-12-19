using System;
using ProjectGame.Core.Monsters;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace ProjectGame.Core.Spatial
{
    public struct MonsterNativeQuadNode
    {
        public Vector2 Center;
        public float HalfSize;
        public int FirstChild;
        public int HeadStorageIndex;
        public int Count;
        public byte Depth;
        public uint MortonCode;
    }

    /// <summary>
    /// 供弹丸 Burst 窄相直接读取的只读原生四叉树快照视图。
    /// 只借用 MonsterNativeQuadTree 持有的持久 NativeArray，自身不拥有生命周期。
    /// </summary>
    public struct MonsterNativeQuadTreeReadOnlyView
    {
        public byte IsValid;
        public int MonsterCount;
        public float MonsterHitRadius;
        [ReadOnly] public NativeArray<MonsterNativeQuadNode> Nodes;
        [ReadOnly] public NativeArray<int> NextStorageIndex;
        [ReadOnly] public NativeArray<MonsterMotionData> MonsterMotion;
        [ReadOnly] public NativeArray<MonsterMetaData> MonsterMeta;
        [ReadOnly] public NativeArray<ulong> MonsterEntityIds;
    }

    /// <summary>
    /// 原生四叉树批量构建 Job（串行 IJob，零递归实现以利 Burst 内联优化）。
    /// 在同一套空间边界与分裂阈值（BaseDepth=4, MaxDepth=6, SplitThreshold=16）下构建与 MonsterQuadTreeKernel 完全同构的树。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct MonsterQuadTreeBuildJob : IJob
    {
        public Vector2 RootCenter;
        public float RootHalfSize;
        public int StorageCount;

        [ReadOnly] public NativeArray<MonsterMotionData> MonsterMotion;

        public NativeArray<MonsterNativeQuadNode> Nodes;
        public NativeArray<int> NextStorageIndex;
        public NativeArray<int> PreviousStorageIndex;
        public NativeArray<int> LeafByStorageIndex;
        [WriteOnly] public NativeReference<int> NodeCount;

        public void Execute()
        {
            for (int i = 0; i < StorageCount; i++)
            {
                NextStorageIndex[i] = MonsterNativeQuadTree.Unlinked;
                PreviousStorageIndex[i] = MonsterNativeQuadTree.Unlinked;
                LeafByStorageIndex[i] = MonsterNativeQuadTree.Unlinked;
            }

            int nodeCount = 0;
            MonsterNativeQuadTreeOps.CreateNode(Nodes, ref nodeCount, RootCenter, RootHalfSize, 0, 0u);

            // BaseDepth = 4 时，深度 0..3 共 1 + 4 + 16 + 64 = 85 个内部节点，按层序展开直接建好完整基础四叉树，无需递归。
            int baseInternalNodes = MonsterNativeQuadTree.BaseInternalNodeCount;
            for (int parent = 0; parent < baseInternalNodes; parent++)
                MonsterNativeQuadTreeOps.CreateChildren(Nodes, ref nodeCount, parent);

            for (int storageIndex = 0; storageIndex < StorageCount; storageIndex++)
            {
                MonsterNativeQuadTreeOps.InsertIterative(
                    Nodes,
                    ref nodeCount,
                    NextStorageIndex,
                    PreviousStorageIndex,
                    LeafByStorageIndex,
                    MonsterMotion,
                    storageIndex,
                    MonsterMotion[storageIndex].Position,
                    0);
            }

            NodeCount.Value = nodeCount;
        }
    }

    /// <summary>
    /// 原生四叉树通用扫掠圆/圆形范围候选收集 Job（串行 IJob，供冲击波、闪电链、持续伤害区域等范围效果直接复用已建好的原生四叉树）。
    /// 避免范围特殊效果在弹丸窄相已建好原生树后再次触发旧托管四叉树重复建树。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct MonsterQuadTreeQuerySweptCircleJob : IJob
    {
        public Vector2 Start;
        public Vector2 End;
        public float Radius;
        public int MaxResults;

        [ReadOnly] public NativeArray<MonsterNativeQuadNode> Nodes;
        [ReadOnly] public NativeArray<int> NextStorageIndex;

        [WriteOnly] public NativeArray<int> Results;
        [WriteOnly] public NativeReference<int2> Counts;

        public void Execute()
        {
            int resultCount = 0;
            int visitedNodeCount = 0;

            FixedList512Bytes<int> stack = default;
            stack.Add(0);

            while (stack.Length > 0)
            {
                int lastIdx = stack.Length - 1;
                int nodeIndex = stack[lastIdx];
                stack.Length = lastIdx;

                MonsterNativeQuadNode node = Nodes[nodeIndex];
                visitedNodeCount++;
                if (!MonsterNativeQuadTreeOps.SegmentIntersectsExpandedNode(Start, End, Radius, node))
                    continue;

                if (node.FirstChild >= 0)
                {
                    stack.Add(node.FirstChild);
                    stack.Add(node.FirstChild + 1);
                    stack.Add(node.FirstChild + 2);
                    stack.Add(node.FirstChild + 3);
                    continue;
                }

                for (int storageIndex = node.HeadStorageIndex;
                     storageIndex >= 0;
                     storageIndex = NextStorageIndex[storageIndex])
                {
                    if (resultCount < MaxResults)
                        Results[resultCount] = storageIndex;
                    resultCount++;
                }
            }

            Counts.Value = new int2(resultCount, visitedNodeCount);
        }
    }

    /// <summary>
    /// 原生非托管怪物四叉树容器与内联窄相算法。
    /// 
    /// 解决的原链路痛点：
    /// 1. 消除 EnsureBuilt 时在热更层逐只拷贝 10024 怪位置的循环，改为整块 memcpy + Burst 构建；
    /// 2. 消除先把叶节点链表拍平导出到 int[] _monsterCandidates 再回热更层二次遍历做窄相的两趟开销；
    /// 3. 遍历栈采用线程栈上的 FixedList512Bytes&lt;int&gt;（容量 126，深度 6 四叉树理论栈深上限仅 19），
    ///    在无需 unsafe 代码的前提下让多线程 IJobParallelFor 完全无锁并发查询。
    /// </summary>
    public sealed class MonsterNativeQuadTree : IDisposable
    {
        public const int BaseDepth = MonsterQuadTreeKernel.BaseDepth;
        public const int MaxDepth = MonsterQuadTreeKernel.MaxDepth;
        public const int SplitThreshold = MonsterQuadTreeKernel.SplitThreshold;
        public const int Unlinked = -1;

        // FullTreeNodeCount(3) = 1 + 4 + 16 + 64 = 85；FullTreeNodeCount(6) = 5461
        public const int BaseInternalNodeCount = 85;
        public const int MaximumNodeCount = 5461;

        private readonly Vector2 _rootCenter;
        private readonly float _rootHalfSize;

        private NativeArray<MonsterNativeQuadNode> _nodes;
        private NativeReference<int> _nodeCount;
        private NativeReference<int2> _queryCounts;
        private NativeArray<MonsterMotionData> _monsterMotion;
        private NativeArray<MonsterMetaData> _monsterMeta;
        private NativeArray<ulong> _monsterEntityIds;
        private NativeArray<int> _nextStorageIndex;
        private NativeArray<int> _previousStorageIndex;
        private NativeArray<int> _leafByStorageIndex;
        private NativeArray<int> _queryResults;
        private int _monsterCapacity;
        private int _requestedCapacity;
        private int _builtStorageCount;
        private bool _disposed;

        public int NodeCount => _nodeCount.IsCreated ? _nodeCount.Value : 0;
        public int BuiltStorageCount => _builtStorageCount;

        public MonsterNativeQuadTree(Vector2 rootCenter, float rootHalfSize, int initialCapacity)
        {
            _rootCenter = rootCenter;
            _rootHalfSize = rootHalfSize;
            _requestedCapacity = Math.Max(64, initialCapacity);
        }

        public void EnsureCapacity(int count)
        {
            if (count > _requestedCapacity)
                _requestedCapacity = count;

            if (!_nodes.IsCreated || count <= _monsterCapacity)
                return;

            AllocateMonsterBuffers(count);
        }

        private void EnsureAllocated(int requiredCount)
        {
            if (!_nodes.IsCreated)
            {
                _nodes = new NativeArray<MonsterNativeQuadNode>(MaximumNodeCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                _nodeCount = new NativeReference<int>(Allocator.Persistent);
                _queryCounts = new NativeReference<int2>(Allocator.Persistent);
            }

            int target = Math.Max(_requestedCapacity, requiredCount);
            if (target > _monsterCapacity)
                AllocateMonsterBuffers(target);
        }

        private void AllocateMonsterBuffers(int count)
        {
            int next = Math.Max(64, _monsterCapacity);
            while (next < count)
                next *= 2;

            DisposeMonsterBuffers();
            _monsterMotion = new NativeArray<MonsterMotionData>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _monsterMeta = new NativeArray<MonsterMetaData>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _monsterEntityIds = new NativeArray<ulong>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nextStorageIndex = new NativeArray<int>(next, Allocator.Persistent);
            _previousStorageIndex = new NativeArray<int>(next, Allocator.Persistent);
            _leafByStorageIndex = new NativeArray<int>(next, Allocator.Persistent);
            _queryResults = new NativeArray<int>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            for (int i = 0; i < next; i++)
            {
                _nextStorageIndex[i] = Unlinked;
                _previousStorageIndex[i] = Unlinked;
                _leafByStorageIndex[i] = Unlinked;
            }

            _monsterCapacity = next;
        }

        public void Clear()
        {
            _builtStorageCount = 0;
            if (_nodeCount.IsCreated)
                _nodeCount.Value = 0;
        }

        public void Build(
            MonsterMotionData[] motion,
            MonsterMetaData[] meta,
            ulong[] entityIds,
            int storageCount)
        {
            EnsureAllocated(storageCount);

            _builtStorageCount = storageCount;
            if (storageCount > 0)
            {
                NativeArray<MonsterMotionData>.Copy(motion, 0, _monsterMotion, 0, storageCount);
                NativeArray<MonsterMetaData>.Copy(meta, 0, _monsterMeta, 0, storageCount);
                NativeArray<ulong>.Copy(entityIds, 0, _monsterEntityIds, 0, storageCount);
            }

            new MonsterQuadTreeBuildJob
            {
                RootCenter = _rootCenter,
                RootHalfSize = _rootHalfSize,
                StorageCount = storageCount,
                MonsterMotion = _monsterMotion,
                Nodes = _nodes,
                NextStorageIndex = _nextStorageIndex,
                PreviousStorageIndex = _previousStorageIndex,
                LeafByStorageIndex = _leafByStorageIndex,
                NodeCount = _nodeCount,
            }.Run();
        }

        /// <summary>
        /// 战斗期新增怪物（仅在当前 Tick 原生树已构建且无并行 Job 运行时由主线程增量同步）。
        /// </summary>
        public void Add(int storageIndex, in MonsterMotionData motion, in MonsterMetaData meta, ulong entityId)
        {
            EnsureAllocated(storageIndex + 1);

            _monsterMotion[storageIndex] = motion;
            _monsterMeta[storageIndex] = meta;
            _monsterEntityIds[storageIndex] = entityId;
            _nextStorageIndex[storageIndex] = Unlinked;
            _previousStorageIndex[storageIndex] = Unlinked;
            _leafByStorageIndex[storageIndex] = Unlinked;
            if (storageIndex >= _builtStorageCount)
                _builtStorageCount = storageIndex + 1;

            int nodeCount = _nodeCount.Value;
            if (nodeCount <= 0)
                return;

            MonsterNativeQuadTreeOps.InsertIterative(
                _nodes,
                ref nodeCount,
                _nextStorageIndex,
                _previousStorageIndex,
                _leafByStorageIndex,
                _monsterMotion,
                storageIndex,
                motion.Position,
                0);
            _nodeCount.Value = nodeCount;
        }

        /// <summary>
        /// 战斗期主线程击杀怪物后同步将其标记为死亡并从叶节点双向链表 O(1) 摘除，防止同 Tick 后续穿透子步或特殊技能鞭尸。
        /// </summary>
        public void MarkDeadAndRemove(int storageIndex)
        {
            if ((uint)storageIndex >= (uint)_builtStorageCount)
                return;

            MonsterMetaData meta = _monsterMeta[storageIndex];
            meta.IsActive = false;
            _monsterMeta[storageIndex] = meta;

            int leaf = _leafByStorageIndex[storageIndex];
            if (leaf != Unlinked)
            {
                MonsterNativeQuadTreeOps.Unlink(
                    _nodes,
                    _nextStorageIndex,
                    _previousStorageIndex,
                    _leafByStorageIndex,
                    storageIndex,
                    leaf);
            }
        }

        /// <summary>
        /// 战斗期主线程冲击波等击退怪物后同步重定位原生四叉树节点。
        /// </summary>
        public void Relocate(int storageIndex, in MonsterMotionData motion)
        {
            if ((uint)storageIndex >= (uint)_builtStorageCount)
                return;

            _monsterMotion[storageIndex] = motion;
            int leaf = _leafByStorageIndex[storageIndex];
            if (leaf != Unlinked)
            {
                MonsterNativeQuadTreeOps.Unlink(
                    _nodes,
                    _nextStorageIndex,
                    _previousStorageIndex,
                    _leafByStorageIndex,
                    storageIndex,
                    leaf);
            }

            int nodeCount = _nodeCount.Value;
            if (nodeCount <= 0)
                return;

            MonsterNativeQuadTreeOps.InsertIterative(
                _nodes,
                ref nodeCount,
                _nextStorageIndex,
                _previousStorageIndex,
                _leafByStorageIndex,
                _monsterMotion,
                storageIndex,
                motion.Position,
                0);
            _nodeCount.Value = nodeCount;
        }

        public MonsterNativeQuadTreeReadOnlyView CreateReadOnlyView(float monsterHitRadius)
        {
            bool valid = _builtStorageCount > 0 && _nodeCount.IsCreated && _nodeCount.Value > 0;
            return new MonsterNativeQuadTreeReadOnlyView
            {
                IsValid = (byte)(valid ? 1 : 0),
                MonsterCount = _builtStorageCount,
                MonsterHitRadius = monsterHitRadius,
                Nodes = _nodes,
                NextStorageIndex = _nextStorageIndex,
                MonsterMotion = _monsterMotion,
                MonsterMeta = _monsterMeta,
                MonsterEntityIds = _monsterEntityIds,
            };
        }

        /// <summary>
        /// 在已构建的原生四叉树上执行 Burst 扫掠圆/圆形候选收集，并将紧凑候选下标段整块拷贝至托管缓冲区。
        /// </summary>
        public int QuerySweptCircle(
            Vector2 start,
            Vector2 end,
            float radius,
            int[] results,
            out int visitedNodeCount)
        {
            if (_builtStorageCount <= 0 || !_nodeCount.IsCreated || _nodeCount.Value <= 0)
            {
                visitedNodeCount = 0;
                return 0;
            }

            int maxResults = results != null ? Math.Min(results.Length, _queryResults.Length) : 0;
            new MonsterQuadTreeQuerySweptCircleJob
            {
                Start = start,
                End = end,
                Radius = radius,
                MaxResults = maxResults,
                Nodes = _nodes,
                NextStorageIndex = _nextStorageIndex,
                Results = _queryResults,
                Counts = _queryCounts,
            }.Run();

            int2 counts = _queryCounts.Value;
            int resultCount = counts.x;
            visitedNodeCount = counts.y;

            int copyCount = Math.Min(resultCount, maxResults);
            if (copyCount > 0)
                NativeArray<int>.Copy(_queryResults, 0, results, 0, copyCount);

            return copyCount;
        }

        public bool TryGetNode(int nodeIndex, out MonsterNativeQuadNode node)
        {
            if (!_nodeCount.IsCreated || (uint)nodeIndex >= (uint)_nodeCount.Value)
            {
                node = default;
                return false;
            }

            node = _nodes[nodeIndex];
            return true;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            DisposeMonsterBuffers();
            if (_nodes.IsCreated)
            {
                _nodes.Dispose();
                _nodes = default;
            }

            if (_nodeCount.IsCreated)
            {
                _nodeCount.Dispose();
                _nodeCount = default;
            }

            if (_queryCounts.IsCreated)
            {
                _queryCounts.Dispose();
                _queryCounts = default;
            }
        }

        private void DisposeMonsterBuffers()
        {
            if (_monsterMotion.IsCreated) _monsterMotion.Dispose();
            if (_monsterMeta.IsCreated) _monsterMeta.Dispose();
            if (_monsterEntityIds.IsCreated) _monsterEntityIds.Dispose();
            if (_nextStorageIndex.IsCreated) _nextStorageIndex.Dispose();
            if (_previousStorageIndex.IsCreated) _previousStorageIndex.Dispose();
            if (_leafByStorageIndex.IsCreated) _leafByStorageIndex.Dispose();
            if (_queryResults.IsCreated) _queryResults.Dispose();
            _monsterMotion = default;
            _monsterMeta = default;
            _monsterEntityIds = default;
            _nextStorageIndex = default;
            _previousStorageIndex = default;
            _leafByStorageIndex = default;
            _queryResults = default;
        }
    }

    /// <summary>
    /// 四叉树底层节点构建与内联扫掠圆窄相纯值运算（均可直接被 Burst 编译内联）。
    /// </summary>
    public static class MonsterNativeQuadTreeOps
    {
        public static int CreateNode(
            NativeArray<MonsterNativeQuadNode> nodes,
            ref int nodeCount,
            Vector2 center,
            float halfSize,
            byte depth,
            uint mortonCode)
        {
            int index = nodeCount++;
            nodes[index] = new MonsterNativeQuadNode
            {
                Center = center,
                HalfSize = halfSize,
                FirstChild = MonsterNativeQuadTree.Unlinked,
                HeadStorageIndex = MonsterNativeQuadTree.Unlinked,
                Count = 0,
                Depth = depth,
                MortonCode = mortonCode,
            };
            return index;
        }

        public static int CreateChildren(
            NativeArray<MonsterNativeQuadNode> nodes,
            ref int nodeCount,
            int parentIndex)
        {
            MonsterNativeQuadNode parent = nodes[parentIndex];
            float childHalfSize = parent.HalfSize * 0.5f;
            int firstChild = nodeCount;
            byte childDepth = (byte)(parent.Depth + 1);
            uint childMorton = parent.MortonCode << 2;

            CreateNode(nodes, ref nodeCount, GetChildCenter(parent.Center, childHalfSize, 0), childHalfSize, childDepth, childMorton);
            CreateNode(nodes, ref nodeCount, GetChildCenter(parent.Center, childHalfSize, 1), childHalfSize, childDepth, childMorton | 1u);
            CreateNode(nodes, ref nodeCount, GetChildCenter(parent.Center, childHalfSize, 2), childHalfSize, childDepth, childMorton | 2u);
            CreateNode(nodes, ref nodeCount, GetChildCenter(parent.Center, childHalfSize, 3), childHalfSize, childDepth, childMorton | 3u);

            parent.FirstChild = firstChild;
            nodes[parentIndex] = parent;
            return firstChild;
        }

        /// <summary>
        /// 无递归插入与按阈值迭代分裂，确保 Burst 能够完全内联。
        /// </summary>
        public static void InsertIterative(
            NativeArray<MonsterNativeQuadNode> nodes,
            ref int nodeCount,
            NativeArray<int> nextStorage,
            NativeArray<int> prevStorage,
            NativeArray<int> leafByStorage,
            NativeArray<MonsterMotionData> motion,
            int storageIndex,
            Vector2 position,
            int startNodeIndex)
        {
            if (!Contains(nodes[0], position))
                return;

            int nodeIndex = DescendToLeaf(nodes, startNodeIndex, position);
            LinkAtHead(nodes, nextStorage, prevStorage, leafByStorage, storageIndex, nodeIndex);

            // 若当前叶节点超出阈值且尚未达到最大深度，则迭代向下分裂（最多从 BaseDepth=4 分裂到 MaxDepth=6 共两层）。
            while (nodes[nodeIndex].Count > MonsterNativeQuadTree.SplitThreshold &&
                   nodes[nodeIndex].Depth < MonsterNativeQuadTree.MaxDepth)
            {
                MonsterNativeQuadNode splitNode = nodes[nodeIndex];
                int detachedHead = splitNode.HeadStorageIndex;
                splitNode.HeadStorageIndex = MonsterNativeQuadTree.Unlinked;
                splitNode.Count = 0;
                nodes[nodeIndex] = splitNode;

                CreateChildren(nodes, ref nodeCount, nodeIndex);

                int deepestOverfullChild = -1;
                while (detachedHead >= 0)
                {
                    int current = detachedHead;
                    detachedHead = nextStorage[current];
                    nextStorage[current] = MonsterNativeQuadTree.Unlinked;
                    prevStorage[current] = MonsterNativeQuadTree.Unlinked;
                    leafByStorage[current] = MonsterNativeQuadTree.Unlinked;

                    int childLeaf = DescendToLeaf(nodes, nodeIndex, motion[current].Position);
                    LinkAtHead(nodes, nextStorage, prevStorage, leafByStorage, current, childLeaf);
                    if (nodes[childLeaf].Count > MonsterNativeQuadTree.SplitThreshold &&
                        nodes[childLeaf].Depth < MonsterNativeQuadTree.MaxDepth)
                    {
                        deepestOverfullChild = childLeaf;
                    }
                }

                if (deepestOverfullChild < 0)
                    break;
                nodeIndex = deepestOverfullChild;
            }
        }

        public static void LinkAtHead(
            NativeArray<MonsterNativeQuadNode> nodes,
            NativeArray<int> nextStorage,
            NativeArray<int> prevStorage,
            NativeArray<int> leafByStorage,
            int storageIndex,
            int leafIndex)
        {
            MonsterNativeQuadNode leaf = nodes[leafIndex];
            int head = leaf.HeadStorageIndex;
            prevStorage[storageIndex] = MonsterNativeQuadTree.Unlinked;
            nextStorage[storageIndex] = head;
            if (head >= 0)
                prevStorage[head] = storageIndex;

            leaf.HeadStorageIndex = storageIndex;
            leaf.Count++;
            nodes[leafIndex] = leaf;
            leafByStorage[storageIndex] = leafIndex;
        }

        public static void Unlink(
            NativeArray<MonsterNativeQuadNode> nodes,
            NativeArray<int> nextStorage,
            NativeArray<int> prevStorage,
            NativeArray<int> leafByStorage,
            int storageIndex,
            int leafIndex)
        {
            MonsterNativeQuadNode leaf = nodes[leafIndex];
            int previous = prevStorage[storageIndex];
            int next = nextStorage[storageIndex];
            if (previous >= 0)
                nextStorage[previous] = next;
            else
                leaf.HeadStorageIndex = next;

            if (next >= 0)
                prevStorage[next] = previous;

            leaf.Count--;
            nodes[leafIndex] = leaf;

            nextStorage[storageIndex] = MonsterNativeQuadTree.Unlinked;
            prevStorage[storageIndex] = MonsterNativeQuadTree.Unlinked;
            leafByStorage[storageIndex] = MonsterNativeQuadTree.Unlinked;
        }

        /// <summary>
        /// 在只读原生四叉树数据列上直接完成“宽相叶节点裁剪 + 历史命中过滤 + 扫掠圆最近交点求交”。
        /// 使用栈上 FixedList512Bytes&lt;int&gt; 作为局部 DFS 遍历栈，多线程并发调用零共享状态；
        /// 同时在寄存器内顺带统计与 MonsterQuadTreeKernel 同口径的候选数与访问节点数，供基准压测诊断使用。
        /// </summary>
        public static bool TryFindNearestMonsterContact(
            byte treeIsValid,
            float monsterHitRadius,
            [ReadOnly] NativeArray<MonsterNativeQuadNode> treeNodes,
            [ReadOnly] NativeArray<int> treeNextStorageIndex,
            [ReadOnly] NativeArray<MonsterMotionData> monsterMotion,
            [ReadOnly] NativeArray<MonsterMetaData> monsterMeta,
            [ReadOnly] NativeArray<ulong> monsterEntityIds,
            Vector3 origin,
            Vector3 direction,
            float projectileRadius,
            float maxDistance,
            bool initialOverlap,
            ulong ownerEntityId,
            [ReadOnly] NativeArray<ulong> hitHistoryEntityIds,
            int hitHistoryOffset,
            int hitHistoryCount,
            out int bestStorageIndex,
            out Vector3 hitPoint,
            out Vector3 hitNormal,
            out float hitDistance,
            out int candidateCount,
            out int visitedNodeCount)
        {
            bestStorageIndex = -1;
            hitPoint = default;
            hitNormal = default;
            hitDistance = float.PositiveInfinity;
            candidateCount = 0;
            visitedNodeCount = 0;

            if (treeIsValid == 0)
                return false;

            Vector2 start = new Vector2(origin.x, origin.z);
            Vector2 planarDirection = new Vector2(direction.x, direction.z);
            Vector2 queryEnd = initialOverlap ? start : start + planarDirection * maxDistance;
            float combinedRadius = projectileRadius + monsterHitRadius;
            float combinedRadiusSq = combinedRadius * combinedRadius;
            float nearest = float.PositiveInfinity;
            int nearestStorage = -1;
            Vector2 nearestCenter = default;

            FixedList512Bytes<int> stack = default;
            stack.Add(0);

            while (stack.Length > 0)
            {
                int lastIdx = stack.Length - 1;
                int nodeIndex = stack[lastIdx];
                stack.Length = lastIdx;

                MonsterNativeQuadNode node = treeNodes[nodeIndex];
                visitedNodeCount++;
                if (!SegmentIntersectsExpandedNode(start, queryEnd, combinedRadius, node))
                    continue;

                if (node.FirstChild >= 0)
                {
                    stack.Add(node.FirstChild);
                    stack.Add(node.FirstChild + 1);
                    stack.Add(node.FirstChild + 2);
                    stack.Add(node.FirstChild + 3);
                    continue;
                }

                for (int storageIndex = node.HeadStorageIndex;
                     storageIndex >= 0;
                     storageIndex = treeNextStorageIndex[storageIndex])
                {
                    candidateCount++;
                    if (!monsterMeta[storageIndex].IsActive)
                        continue;

                    ulong entityId = monsterEntityIds[storageIndex];
                    if (entityId == ownerEntityId ||
                        ContainsHitHistory(hitHistoryEntityIds, hitHistoryOffset, hitHistoryCount, entityId))
                        continue;

                    Vector2 center = monsterMotion[storageIndex].Position;
                    Vector2 toCenter = center - start;
                    float toCenterSqr = toCenter.sqrMagnitude;
                    float pathDistance;

                    if (initialOverlap)
                    {
                        if (toCenterSqr > combinedRadiusSq)
                            continue;
                        pathDistance = 0f;
                    }
                    else
                    {
                        if (toCenterSqr <= combinedRadiusSq)
                        {
                            pathDistance = 0f;
                        }
                        else
                        {
                            float projection = Vector2.Dot(toCenter, planarDirection);
                            float discriminant = projection * projection - (toCenterSqr - combinedRadiusSq);
                            if (projection < 0f || discriminant < 0f)
                                continue;

                            float horizontalDistance = projection - math.sqrt(discriminant);
                            if (horizontalDistance < 0f || horizontalDistance > maxDistance)
                                continue;

                            pathDistance = horizontalDistance;
                        }
                    }

                    if (pathDistance >= nearest)
                        continue;

                    nearest = pathDistance;
                    nearestStorage = storageIndex;
                    nearestCenter = center;
                }
            }

            if (nearestStorage < 0)
                return false;

            Vector3 projectileAtHit = origin + direction * nearest;
            Vector2 normal2 = new Vector2(
                projectileAtHit.x - nearestCenter.x,
                projectileAtHit.z - nearestCenter.y);
            float normalSqr = normal2.sqrMagnitude;
            if (normalSqr > 0.0001f)
                normal2 /= math.sqrt(normalSqr);
            else
                normal2 = -planarDirection;

            bestStorageIndex = nearestStorage;
            hitPoint = new Vector3(
                nearestCenter.x + normal2.x * monsterHitRadius,
                projectileAtHit.y,
                nearestCenter.y + normal2.y * monsterHitRadius);
            hitNormal = new Vector3(normal2.x, 0f, normal2.y);
            hitDistance = nearest;
            return true;
        }

        private static bool ContainsHitHistory(
            [ReadOnly] NativeArray<ulong> hitHistoryEntityIds,
            int offset,
            int count,
            ulong entityId)
        {
            for (int i = 0; i < count; i++)
            {
                if (hitHistoryEntityIds[offset + i] == entityId)
                    return true;
            }
            return false;
        }

        private static int DescendToLeaf(
            NativeArray<MonsterNativeQuadNode> nodes,
            int nodeIndex,
            Vector2 position)
        {
            while (nodes[nodeIndex].FirstChild >= 0)
            {
                MonsterNativeQuadNode node = nodes[nodeIndex];
                nodeIndex = node.FirstChild + GetQuadrant(node.Center, position);
            }
            return nodeIndex;
        }

        private static int GetQuadrant(Vector2 center, Vector2 position) =>
            (position.x >= center.x ? 1 : 0) | (position.y >= center.y ? 2 : 0);

        private static Vector2 GetChildCenter(Vector2 center, float childHalfSize, int quadrant) =>
            center + new Vector2(
                (quadrant & 1) == 0 ? -childHalfSize : childHalfSize,
                (quadrant & 2) == 0 ? -childHalfSize : childHalfSize);

        private static bool Contains(in MonsterNativeQuadNode node, Vector2 point) =>
            point.x >= node.Center.x - node.HalfSize &&
            point.x <= node.Center.x + node.HalfSize &&
            point.y >= node.Center.y - node.HalfSize &&
            point.y <= node.Center.y + node.HalfSize;

        public static bool SegmentIntersectsExpandedNode(
            Vector2 start,
            Vector2 end,
            float radius,
            in MonsterNativeQuadNode node)
        {
            float halfSize = node.HalfSize + radius;
            Vector2 min = node.Center - new Vector2(halfSize, halfSize);
            Vector2 max = node.Center + new Vector2(halfSize, halfSize);
            Vector2 delta = end - start;
            float enter = 0f;
            float exit = 1f;

            if (!ClipAxis(start.x, delta.x, min.x, max.x, ref enter, ref exit))
                return false;
            return ClipAxis(start.y, delta.y, min.y, max.y, ref enter, ref exit);
        }

        private static bool ClipAxis(
            float origin,
            float delta,
            float min,
            float max,
            ref float enter,
            ref float exit)
        {
            if (math.abs(delta) < 0.000001f)
                return origin >= min && origin <= max;

            float inverse = 1f / delta;
            float near = (min - origin) * inverse;
            float far = (max - origin) * inverse;
            if (near > far)
            {
                float swap = near;
                near = far;
                far = swap;
            }

            if (near > enter) enter = near;
            if (far < exit) exit = far;
            return enter <= exit;
        }
    }
}
