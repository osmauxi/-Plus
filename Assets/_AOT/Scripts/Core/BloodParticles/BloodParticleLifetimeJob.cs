using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace ProjectGame.Core.BloodParticles
{
    //BurstCompile标记burst的编译入口，这部分会被编译为机器码
    //相比AOT编译从IL转机器码在交给对应平台的C++编译器，burst通过LLVM编译器生成的机器码在性能上有更好的优化
    [BurstCompile(CompileSynchronously = true)]
    //Ijob表示一次执行一项工作，在声明时会写for，一个方法就是一整个工作
    //IjobParallelFor表示对一组数据进行并行处理，每个数据项都会调用一次Execute方法，支持多worker并行
    //worker是Unity Job System的线程池中的一个工作线程，IjobParallelFor会把数据分成多个chunk，每个chunk会分配给一个worker去处理
    //关键在于Ijob是一次不可分的工作，而IjobParallelFor是可以分解的工作，分解后每个数据项都会调用一次Execute方法
    public struct BloodParticleLifetimeJob : IJobParallelFor
    {
        public float DeltaTime;
        public float SwordSizeRetentionPerTick;

        [ReadOnly] public NativeArray<BloodParticleState> State;
        [ReadOnly] public NativeArray<float> SizeDecayPerSecond;
        public NativeArray<float> Remaining;
        public NativeArray<float> Size;
        /// <summary>
        /// 当前的Excute就只需要描述一个粒子需要做的事情
        /// </summary>
        public void Execute(int row)
        {
            if (State[row] == BloodParticleState.Sword)
            {
                Size[row] *= SwordSizeRetentionPerTick;
                return;
            }

            Remaining[row] -= DeltaTime;
            Size[row] = math.max(0f, Size[row] - SizeDecayPerSecond[row] * DeltaTime);
        }
    }
}
