using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace ProjectGame.Core.BloodParticles
{
    [BurstCompile(CompileSynchronously = true)]
    public struct BloodParticleBallisticJob : IJobParallelFor
    {
        public float DeltaTime;
        public float GroundHeight;
        public float SplashGravity;
        public float ShatteredGravity;

        [ReadOnly] public NativeArray<BloodParticleState> State;
        [ReadOnly] public NativeArray<float> Size;
        public NativeArray<float3> Position;
        public NativeArray<float3> Velocity;
        [WriteOnly] public NativeArray<float3> PreviousPosition;

        public void Execute(int row)
        {
            //在状态筛选之前保存所有粒子的位置，以便在下一帧中进行插值
            float3 position = Position[row];
            PreviousPosition[row] = position;

            BloodParticleState state = State[row];
            //只有喷溅自由粒子和碰撞后自由粒子才会受到重力影响
            if (state != BloodParticleState.Splash && state != BloodParticleState.Shattered)
                return;
            //根据状态选择重力
            float gravity = state == BloodParticleState.Splash ? SplashGravity : ShatteredGravity;
            float3 velocity = Velocity[row];
            velocity.y -= gravity * DeltaTime;
            //模拟阻力速度
            velocity *= 0.974f;
            position += velocity * DeltaTime;
            //触地进行反向碰撞并衰减速度
            float floor = GroundHeight + Size[row] * 0.5f;
            if (position.y < floor)
            {
                position.y = floor;
                velocity = new float3(velocity.x * 0.72f,
                    math.max(0f, -velocity.y * 0.32f), velocity.z * 0.72f);
            }

            Position[row] = position;
            Velocity[row] = velocity;
        }
    }
}
