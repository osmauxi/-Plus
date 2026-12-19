using ProjectGame.Core.Navigation;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace ProjectGame.Core.Monsters
{
    /// <summary>
    /// 怪物预移动阶段的空间占用快照原生构建 Job（串行 IJob）。
    /// 
    /// 为什么使用单次串行 IJob 而不是 IJobParallelFor：
    /// 1. 需要对每个细导航格统计 FineCellCounts[cellIndex]++；
    /// 2. 需要按头插法建立每个 3m 分离桶的单链表（BucketHeads[bucket] 与 NextStorageIndex[i]），并收集非空桶列表 ActiveBuckets。
    /// 若强行并行会引入大量原子争抢且打乱桶内链表确定性；在 Burst 下单趟线性遍历 10024 怪 + 22KB L1 缓存清零耗时极短。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct MonsterOccupancyBuildJob : IJob
    {
        public int StorageCount;
        public int FineWidth;
        public int FineHeight;
        public RoomGridTransformData GridTransform;

        public float2 BucketOrigin;
        public float2 BucketMax;
        public float InverseBucketSize;
        public int BucketWidth;
        public int BucketHeight;

        [ReadOnly] public NativeArray<MonsterMotionData> Motion;

        // 提取紧凑二维坐标供后续分离力阶段高频读取，避免跨 20 字节结构体步进。
        [WriteOnly] public NativeArray<float2> Positions;
        [WriteOnly] public NativeArray<int> FineCellOfStorageIndex;
        public NativeArray<int> FineCellCounts;
        public NativeArray<int> BucketHeads;
        [WriteOnly] public NativeArray<int> ActiveBuckets;
        [WriteOnly] public NativeArray<int> NextStorageIndex;
        [WriteOnly] public NativeReference<int> ActiveBucketCount;

        public void Execute()
        {
            int fineCellTotal = FineWidth * FineHeight;
            for (int i = 0; i < fineCellTotal; i++)
                FineCellCounts[i] = 0;

            int bucketTotal = BucketWidth * BucketHeight;
            for (int i = 0; i < bucketTotal; i++)
                BucketHeads[i] = -1;

            int activeBuckets = 0;
            for (int storageIndex = 0; storageIndex < StorageCount; storageIndex++)
            {
                Vector2 posVec = Motion[storageIndex].Position;
                float2 pos = new float2(posVec.x, posVec.y);
                Positions[storageIndex] = pos;

                Vector2 local = GridTransform.WorldToLocalPosition(posVec);
                if (GridTransform.TryGetCell(local, FineWidth, FineHeight, out int cellIndex))
                {
                    FineCellOfStorageIndex[storageIndex] = cellIndex;
                    FineCellCounts[cellIndex] = FineCellCounts[cellIndex] + 1;
                }
                else
                {
                    FineCellOfStorageIndex[storageIndex] = -1;
                }

                int bucket = GetBucketIndex(pos);
                if (bucket < 0)
                {
                    NextStorageIndex[storageIndex] = -1;
                    continue;
                }

                int previousHead = BucketHeads[bucket];
                if (previousHead < 0)
                    ActiveBuckets[activeBuckets++] = bucket;

                NextStorageIndex[storageIndex] = previousHead;
                BucketHeads[bucket] = storageIndex;
            }

            ActiveBucketCount.Value = activeBuckets;
        }

        private int GetBucketIndex(float2 position)
        {
            if (position.x < BucketOrigin.x ||
                position.x > BucketMax.x ||
                position.y < BucketOrigin.y ||
                position.y > BucketMax.y)
                return -1;

            int x = (int)((position.x - BucketOrigin.x) * InverseBucketSize);
            int y = (int)((position.y - BucketOrigin.y) * InverseBucketSize);
            if (x >= BucketWidth)
                x = BucketWidth - 1;
            if (y >= BucketHeight)
                y = BucketHeight - 1;
            return y * BucketWidth + x;
        }
    }
}
