using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace ProjectGame.Core.BloodParticles
{
    /// <summary>
    /// 管理粒子捕获的作业。它检查每个血液粒子是否进入玩家的捕获半径，并在满足条件时将其状态更改为捕获状态
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct BloodParticleCaptureJob : IJobParallelFor
    {
        public float3 PlayerPosition;
        public float CaptureRadiusSquared;
        public float CaptureLifetime;

        [ReadOnly] public NativeArray<float3> PreviousPosition;
        [ReadOnly] public NativeArray<float3> Position;
        [ReadOnly] public NativeArray<float> Size;
        public NativeArray<BloodParticleState> State;
        [WriteOnly] public NativeArray<float> Remaining;
        [WriteOnly] public NativeArray<float> SizeDecayPerSecond;

        public void Execute(int row)
        {
            if (State[row] != BloodParticleState.Splash)
                return;

            //计算当前Tick的粒子运动路径，判定路径是否与玩家捕获半径相交
            float2 from = PreviousPosition[row].xz - PlayerPosition.xz;
            float2 segment = Position[row].xz - PreviousPosition[row].xz;
            float t = math.saturate(-math.dot(from, segment) / math.max(0.000001f, math.lengthsq(segment)));
            if (math.lengthsq(from + segment * t) <= CaptureRadiusSquared)
            {
                State[row] = BloodParticleState.Capturing;
                Remaining[row] = CaptureLifetime;
                SizeDecayPerSecond[row] = Size[row] / CaptureLifetime;
            }
        }
    }
}
