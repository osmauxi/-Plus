using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace ProjectGame.Core.Weapons
{
    /// <summary>
    /// 弹丸单 Tick 批量预步进 Job（IJobParallelFor）。
    /// 一次性对全部活跃弹丸完成寿命扣减、运动有效时长截断、扫掠半径计算、单位方向归一化与首次重叠检测标记提取。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct ProjectilePreStepJob : IJobParallelFor
    {
        public float DeltaTime;
        public float MinimumRadius;

        [ReadOnly] public NativeArray<Vector3> Positions;
        [ReadOnly] public NativeArray<Vector3> Velocities;
        [ReadOnly] public NativeArray<float> BaseProjectileSizes;
        [ReadOnly] public NativeArray<float> SizeMultipliers;

        public NativeArray<float> RemainingLifeTimes;
        public NativeArray<ushort> FlagBits;
        [WriteOnly] public NativeArray<ProjectilePreStepData> StepParams;

        public void Execute(int index)
        {
            float remainingLife = RemainingLifeTimes[index];
            float travelTime = math.min(DeltaTime, remainingLife);
            RemainingLifeTimes[index] = remainingLife - DeltaTime;

            Vector3 vel = Velocities[index];
            float speedSq = vel.sqrMagnitude;
            float speed = speedSq > 1e-12f ? math.sqrt(speedSq) : 0f;
            Vector3 direction = speed > 1e-6f ? vel / speed : Vector3.zero;
            float maxDistance = speed * travelTime;
            float radius = math.max(MinimumRadius, BaseProjectileSizes[index] * SizeMultipliers[index] * 0.5f);

            ushort flags = FlagBits[index];
            byte needsInitialOverlap = (flags & ProjectileNativeConstants.SpawnCheckedBit) == 0 ? (byte)1 : (byte)0;
            if (needsInitialOverlap != 0)
                FlagBits[index] = (ushort)(flags | ProjectileNativeConstants.SpawnCheckedBit);

            StepParams[index] = new ProjectilePreStepData
            {
                Origin = Positions[index],
                Direction = direction,
                Radius = radius,
                MaxDistance = maxDistance,
                NeedsInitialOverlap = needsInitialOverlap,
            };
        }
    }
}
