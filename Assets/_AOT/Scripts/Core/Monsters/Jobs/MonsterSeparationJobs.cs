using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace ProjectGame.Core.Monsters
{
    /// <summary>
    /// 串行对称版分离力 Job（IJob，适合同步 BurstRun 或中小规模房间）。
    /// 遍历非空桶及右/上/右上/左上 4 个半邻域桶，每对邻居只做一次距离开方并双向累加排斥力，与 ManagedSoA 逐位对齐。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct MonsterSeparationSymmetricJob : IJob
    {
        public const int NeighborBucketCount = 4;

        public int StorageCount;
        public float RadiusSqr;
        public float InverseRadius;
        public float Strength;

        [ReadOnly] public NativeArray<float2> Positions;
        [ReadOnly] public NativeArray<int> BucketHeads;
        [ReadOnly] public NativeArray<int> ActiveBuckets;
        [ReadOnly] public NativeReference<int> ActiveBucketCount;
        [ReadOnly] public NativeArray<int> NextStorageIndex;
        [ReadOnly] public NativeArray<int> NeighborBucketIndices;

        public NativeArray<float2> Separation;

        public void Execute()
        {
            for (int i = 0; i < StorageCount; i++)
                Separation[i] = float2.zero;

            int activeCount = ActiveBucketCount.Value;
            for (int active = 0; active < activeCount; active++)
            {
                int bucket = ActiveBuckets[active];
                int head = BucketHeads[bucket];

                for (int a = head; a >= 0; a = NextStorageIndex[a])
                {
                    for (int b = NextStorageIndex[a]; b >= 0; b = NextStorageIndex[b])
                        ApplyPair(a, b);
                }

                int neighborStart = bucket * NeighborBucketCount;
                for (int n = 0; n < NeighborBucketCount; n++)
                {
                    int neighborBucket = NeighborBucketIndices[neighborStart + n];
                    if (neighborBucket < 0)
                        continue;

                    int neighborHead = BucketHeads[neighborBucket];
                    if (neighborHead < 0)
                        continue;

                    for (int a = head; a >= 0; a = NextStorageIndex[a])
                    {
                        for (int b = neighborHead; b >= 0; b = NextStorageIndex[b])
                            ApplyPair(a, b);
                    }
                }
            }
        }

        private void ApplyPair(int a, int b)
        {
            float2 diff = Positions[a] - Positions[b];
            float distSqr = math.lengthsq(diff);
            if (distSqr >= RadiusSqr)
                return;

            float2 correction;
            if (distSqr <= 0.000001f)
            {
                correction = MonsterSeparationOverlap.GetAntisymmetricDirection(a, b) * Strength;
            }
            else
            {
                float dist = math.sqrt(distSqr);
                float scale = (1f / dist - InverseRadius) * Strength;
                correction = diff * scale;
            }

            Separation[a] = Separation[a] + correction;
            Separation[b] = Separation[b] - correction;
        }
    }

    /// <summary>
    /// 多核并行版分离力 Job（IJobParallelFor，适合大规模尸潮 BurstSchedule）。
    /// 
    /// 为什么不能直接把上面的 SymmetricJob 按桶改 ParallelFor：
    /// 半邻域同时修改 Separation[a] 与跨桶的 Separation[b] 会引发多线程写竞态。
    /// Gather 模式改为“9 桶只读收集 + 每只怪物独占写入 Separation[a]”，无需原子操作，也无需前置清零数组。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct MonsterSeparationGatherJob : IJobParallelFor
    {
        public float2 BucketOrigin;
        public float2 BucketMax;
        public float InverseBucketSize;
        public int BucketWidth;
        public int BucketHeight;
        public float RadiusSqr;
        public float InverseRadius;
        public float Strength;

        [ReadOnly] public NativeArray<float2> Positions;
        [ReadOnly] public NativeArray<int> BucketHeads;
        [ReadOnly] public NativeArray<int> NextStorageIndex;

        [WriteOnly] public NativeArray<float2> Separation;

        public void Execute(int a)
        {
            float2 posA = Positions[a];
            if (posA.x < BucketOrigin.x || posA.x > BucketMax.x ||
                posA.y < BucketOrigin.y || posA.y > BucketMax.y)
            {
                Separation[a] = float2.zero;
                return;
            }

            int bx = (int)((posA.x - BucketOrigin.x) * InverseBucketSize);
            int by = (int)((posA.y - BucketOrigin.y) * InverseBucketSize);
            if (bx >= BucketWidth) bx = BucketWidth - 1;
            if (by >= BucketHeight) by = BucketHeight - 1;

            int minX = bx > 0 ? bx - 1 : 0;
            int maxX = bx + 1 < BucketWidth ? bx + 1 : BucketWidth - 1;
            int minY = by > 0 ? by - 1 : 0;
            int maxY = by + 1 < BucketHeight ? by + 1 : BucketHeight - 1;

            float2 sum = float2.zero;
            for (int ny = minY; ny <= maxY; ny++)
            {
                int rowOffset = ny * BucketWidth;
                for (int nx = minX; nx <= maxX; nx++)
                {
                    int head = BucketHeads[rowOffset + nx];
                    for (int b = head; b >= 0; b = NextStorageIndex[b])
                    {
                        if (b == a)
                            continue;

                        float2 diff = posA - Positions[b];
                        float distSqr = math.lengthsq(diff);
                        if (distSqr >= RadiusSqr)
                            continue;

                        if (distSqr <= 0.000001f)
                        {
                            sum += MonsterSeparationOverlap.GetAntisymmetricDirection(a, b) * Strength;
                        }
                        else
                        {
                            float dist = math.sqrt(distSqr);
                            float scale = (1f / dist - InverseRadius) * Strength;
                            sum += diff * scale;
                        }
                    }
                }
            }

            Separation[a] = sum;
        }
    }

    internal static class MonsterSeparationOverlap
    {
        /// <summary>
        /// 完全重合时的确定性推开方向，保证对任意 (a, b) 满足 Dir(a, b) == -Dir(b, a)，消除成对与聚合模式间的净漂移。
        /// </summary>
        public static float2 GetAntisymmetricDirection(int a, int b)
        {
            if (a < b)
                return GetRawDirection(a, b);
            return -GetRawDirection(b, a);
        }

        private static float2 GetRawDirection(int low, int high)
        {
            int dir = ((low * 397) ^ high) & 3;
            return dir switch
            {
                0 => new float2(1f, 0f),
                1 => new float2(-1f, 0f),
                2 => new float2(0f, 1f),
                _ => new float2(0f, -1f),
            };
        }
    }
}
