using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;

namespace ProjectGame.Core.Monsters
{
    /// <summary>
    /// Burst 任务执行方式：
    /// - AutoThreshold：小规模走当前线程同步 Run（省去唤醒与依赖移交开销），大规模走多线程 Schedule；
    /// - SynchronousRun：强制同步 Burst Run，用于测量纯原生编译收益；
    /// - ParallelSchedule：强制多线程 Schedule + Complete，用于测量多核并行与调度综合收益。
    /// </summary>
    public enum BurstJobScheduleMode : byte
    {
        AutoThreshold = 0,
        SynchronousRun = 1,
        ParallelSchedule = 2,
    }

    /// <summary>
    /// Burst 真实生效探针。
    /// 利用 [BurstDiscard] 在原生编译产物中剥离托管回退分支：
    /// 返回 1 代表确实运行在 Burst 原生机器码；返回 0 代表退化为普通 C# / IL2CPP 执行。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct BurstExecutionProbeJob : IJob
    {
        [WriteOnly] public NativeReference<int> Result;

        [BurstDiscard]
        private static void MarkManagedFallback(ref int flag)
        {
            flag = 0;
        }

        public void Execute()
        {
            int flag = 1;
            MarkManagedFallback(ref flag);
            Result.Value = flag;
        }
    }

    public static class BurstExecutionProbe
    {
        public static bool IsBurstActive()
        {
            using var result = new NativeReference<int>(Allocator.TempJob);
            new BurstExecutionProbeJob { Result = result }.Run();
            return result.Value == 1;
        }
    }
}
