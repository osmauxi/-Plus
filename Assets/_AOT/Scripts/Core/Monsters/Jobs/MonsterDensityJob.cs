using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;

namespace ProjectGame.Core.Monsters
{
    /// <summary>
    /// 怪物导航密度代价卷积与平滑更新 Job（每 6 Tick 执行一次）。
    /// 直接读取 MonsterOccupancyBuildJob 产出的原生 FineCellCounts，消除跨层数组拷贝。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct MonsterDensityJob : IJob
    {
        public int Width;
        public int Height;
        public int CostPerInfluence;
        public int MaxDensityCost;
        public float SmoothFactor;

        [ReadOnly] public NativeArray<int> MonsterCounts;
        [ReadOnly] public NativeArray<byte> WalkableCells;
        [ReadOnly] public NativeArray<sbyte> KernelX;
        [ReadOnly] public NativeArray<sbyte> KernelY;
        [ReadOnly] public NativeArray<byte> KernelWeight;

        public NativeArray<int> Influence;
        public NativeArray<float> SmoothedCost;
        [WriteOnly] public NativeArray<ushort> OutputCost;

        public void Execute()
        {
            int count = Width * Height;
            for (int i = 0; i < count; i++)
                Influence[i] = 0;

            int kernelLength = KernelX.Length;
            for (int center = 0; center < count; center++)
            {
                int monsterCount = MonsterCounts[center];
                if (monsterCount == 0)
                    continue;

                int centerX = center % Width;
                int centerY = center / Width;

                for (int k = 0; k < kernelLength; k++)
                {
                    int targetX = centerX + KernelX[k];
                    int targetY = centerY + KernelY[k];
                    if ((uint)targetX >= (uint)Width || (uint)targetY >= (uint)Height)
                        continue;

                    int target = targetY * Width + targetX;
                    if (WalkableCells[target] == 0)
                        continue;

                    Influence[target] = Influence[target] + monsterCount * KernelWeight[k];
                }
            }

            for (int i = 0; i < count; i++)
            {
                int targetCost = Influence[i] * CostPerInfluence;
                if (targetCost > MaxDensityCost)
                    targetCost = MaxDensityCost;

                float current = SmoothedCost[i];
                current += (targetCost - current) * SmoothFactor;
                SmoothedCost[i] = current;
                OutputCost[i] = (ushort)(current + 0.5f);
            }
        }
    }
}
