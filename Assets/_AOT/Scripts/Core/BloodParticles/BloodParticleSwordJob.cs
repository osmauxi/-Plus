using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace ProjectGame.Core.BloodParticles
{
    /// <summary>
    /// 处理血液粒子在剑上的位置和速度的作业
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct BloodParticleSwordJob : IJobParallelFor
    {
        private static readonly float3 Up = new(0f, 1f, 0f);

        public float DeltaTime;
        public float3 Origin;
        public float3 Forward;
        public float3 FormationVelocity;
        public float Scale;
        public float Swirl;
        public float SwirlSpeed;
        public float Length;
        public int ChargeStage;
        public bool IsFlying;

        [ReadOnly] public NativeArray<BloodParticleState> State;
        [ReadOnly] public NativeArray<int> SlotByRow;
        [ReadOnly] public NativeArray<int> PointByRow;
        [ReadOnly] public NativeArray<float3> ShapePoints;
        public NativeArray<float3> Position;
        public NativeArray<float3> Velocity;
        [WriteOnly] public NativeArray<byte> Settled;

        public void Execute(int row)
        {
            //清除旧结果
            Settled[row] = 0;
            if (State[row] != BloodParticleState.Sword)
                return;

            int point = PointByRow[row];
            bool loose = point < 0;
            float3 right = new(Forward.z, 0f, -Forward.x);
            if (IsFlying)
            {
                float3 velocity = FormationVelocity;
                if (loose)
                {
                    float3 offset = LooseSwordOffset(row, Swirl);
                    float3 previousOffset = LooseSwordOffset(row, Swirl - SwirlSpeed * DeltaTime);
                    float3 drift = (offset - previousOffset) * Scale;
                    velocity += (right * drift.x + Up * drift.y) / DeltaTime;
                }
                Velocity[row] = velocity;
                Position[row] += velocity * DeltaTime;
                return;
            }

            float3 local = (loose ? LooseSwordOffset(row, Swirl) : ShapePoints[point]) * Scale;
            float3 target = Origin + right * local.x + Up * local.y + Forward * local.z;
            float3 error = target - Position[row];
            float3 relativeVelocity = FormationVelocity - Velocity[row];
            float charge = ChargeStage - 1;
            //越远离目标位置，粒子加速度越大；越接近目标位置，粒子加速度越小
            float3 acceleration = error * (150f + 75f * charge) + relativeVelocity * (24f + 4f * charge);
            acceleration *= math.min(1f, (105f + 55f * charge) * math.rsqrt(math.max(1f, math.lengthsq(acceleration))));
            float3 nextVelocity = Velocity[row] + acceleration * DeltaTime;
            Velocity[row] = nextVelocity;
            Position[row] += nextVelocity * DeltaTime;
            //粒子满足条件：1.粒子不处于松散状态；2.粒子与目标位置的距离小于0.2；3.粒子与目标位置的速度小于1
            //这时判定粒子已经稳定在目标位置上，设置Settled为1，否则为0，但是这里不能直接进行总数计数
            //我们在job执行完毕后单独进行总体计数，在内部会发生竞态条件，导致计数结果不准确
            Settled[row] = (byte)(!loose && math.lengthsq(error) < 0.04f &&
                math.lengthsq(relativeVelocity) < 1f ? 1 : 0);
        }

        private float3 LooseSwordOffset(int row, float phase)
        {
            int slot = SlotByRow[row];
            float charge = ChargeStage - 1;
            float angle = phase * (0.80f + 0.09f * (slot % 5)) + slot * 2.399963f;
            math.sincos(angle, out float sin, out float cos);
            float wobble = math.sin(angle * 0.57f + slot * 0.13f);
            float radius = (0.42f + (slot % 7) * 0.08f) * (1f + 0.23f * charge)
                + wobble * (0.08f + 0.07f * charge);
            float alongBlade = Length * ((slot % 17 + 1) / 18f) + wobble * (0.08f + 0.10f * charge);
            return new float3(cos * radius, sin * radius * (0.65f + 0.10f * charge), alongBlade);
        }
    }
}
