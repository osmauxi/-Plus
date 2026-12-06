using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;

namespace ProjectGame.Core.BloodParticles
{
    public struct BloodParticleResolveSummary
    {
        // 用于判断血剑是否已经达到成形条件。
        public int SettledCount;
        // 本次只消费 ExpiredRows 的前 ExpiredCount 项。
        public int ExpiredCount;
    }

    // 每个 Tick 的运动和寿命计算完成后执行：统计归位数量，并记录待回收的行号。
    // 这里只查找，不删除粒子；扫描期间行号保持不变，之后由 World 统一回收。
    [BurstCompile(CompileSynchronously = true)]
    public struct BloodParticleResolveScanJob : IJob
    {
        // 本次需要检查的有效粒子数量。
        public int Count; 
        // 前面的 SwordJob 已为每行写入归位标记：已归位为 1，其余为 0。
        [ReadOnly] public NativeArray<byte> Settled;
        [ReadOnly] public NativeArray<BloodParticleState> State;
        // 前面的 LifetimeJob 已经扣除了本 Tick 的寿命，这里只读取扣除后的值。
        [ReadOnly] public NativeArray<float> Remaining;
        // 按行号从小到大记录过期粒子；只有前 ExpiredCount 项属于本次结果。
        [WriteOnly] public NativeArray<int> ExpiredRows;
        // World 和 Job 通过这块共享的非托管内存传递汇总结果。
        [WriteOnly] public NativeReference<BloodParticleResolveSummary> Summary;

        public void Execute()
        {
            int settledCount = 0;
            int expiredCount = 0;
            for (int row = 0; row < Count; row++)
            {
                settledCount += Settled[row];
                if (State[row] != BloodParticleState.Sword && Remaining[row] <= 0f)
                    // 保存待回收的行号；此时不调用 RecycleAt，避免扫描途中搬行。
                    ExpiredRows[expiredCount++] = row;
            }

            // 即使没有粒子，也把两个计数写成 0，避免沿用上次的结果。
            // ExpiredRows 尾部的旧行号不会被读取，因此不必清空整个数组。
            Summary.Value = new BloodParticleResolveSummary
            {
                SettledCount = settledCount,
                ExpiredCount = expiredCount
            };
        }
    }
}
