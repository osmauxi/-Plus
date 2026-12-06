using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace ProjectGame.Core.BloodParticles
{
    /// <summary>
    /// 处理被捕捉和轨道状态的粒子，计算它们的轨道位置和速度，并在捕捉到轨道时更新状态和剩余时间。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct BloodParticleOrbitJob : IJobParallelFor
    {
        public float DeltaTime;
        public float SimulationTime;
        public float OrbitLifetime;
        public float3 PlayerPosition;
        public float3 PlayerVelocity;
        public int ChargeStage;
        //单粒子的稳定身份标识符，确保在压缩时不会改变粒子的漂移模式
        [ReadOnly] public NativeArray<int> SlotByRow;
        [ReadOnly] public NativeArray<float> Size;
        public NativeArray<BloodParticleState> State;
        public NativeArray<float3> Position;
        public NativeArray<float3> Velocity;
        [WriteOnly] public NativeArray<float> Remaining;
        [WriteOnly] public NativeArray<float> SizeDecayPerSecond;

        public void Execute(int row)
        {
            BloodParticleState state = State[row];
            if (state != BloodParticleState.Capturing && state != BloodParticleState.Orbiting)
                return;

            int slot = SlotByRow[row];
            int charge = state == BloodParticleState.Orbiting ? ChargeStage : 0;
            //使用正弦波来模拟轨道的半径和高度的波动，增加粒子运动的自然感
            float phase = slot * 2.399963f;
            float radiusWave = math.sin(SimulationTime * (1.15f + (slot % 5) * 0.17f) + phase);
            float heightWave = math.sin(SimulationTime * (1.7f + (slot % 7) * 0.13f) + phase * 0.618f);
            float radius = math.max(0.30f, 2.45f + (slot % 7) * 0.13f + radiusWave * (0.48f + 1.4f * charge));
            float height = 0.8f + (slot % 5) * 0.16f + heightWave * (0.32f + 0.12f * charge);
            float angularSpeed = (0.92f + (slot % 9) * 0.07f + heightWave * (0.13f + 0.10f * charge)) *
                (1f + 0.55f * charge);
            float correctionScale = 1f / (1f + 0.45f * charge);
            float3 center = PlayerPosition + new float3(0f, 1f, 0f) * height;
            float3 position = Position[row];
            float3 offset = position - center;
            float distance = math.length(offset.xz);
            float2 radial = math.normalizesafe(offset.xz, new float2(1f, 0f));
            float2 tangent = new(-radial.y, radial.x);
            float2 steering = radial * (math.clamp((radius - distance) * 7f, -8.5f, 8.5f) * correctionScale) +
                tangent * (angularSpeed * radius);
            float3 targetVelocity = PlayerVelocity +
                new float3(steering.x, math.clamp(-offset.y * 8f, -6f, 6f) * correctionScale, steering.y);
            //插值实现牵引感
            float3 velocity = math.lerp(Velocity[row], targetVelocity, 0.15f);
            Velocity[row] = velocity;
            Position[row] = position + velocity * DeltaTime;

            //粒子接近轨道时，状态从捕获变为轨道，并设置剩余时间和大小衰减速率
            if (state == BloodParticleState.Capturing && math.abs(distance - radius) < 0.32f && math.abs(offset.y) < 0.26f)
            {
                State[row] = BloodParticleState.Orbiting;
                Remaining[row] = OrbitLifetime;
                SizeDecayPerSecond[row] = Size[row] / OrbitLifetime;
            }
        }
    }
}
