using ProjectGame.Core.Navigation;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace ProjectGame.Core.Monsters
{
    /// <summary>
    /// 怪物主模拟步进 Job（IJobParallelFor）。
    /// 
    /// 数据流设计：
    /// 1. 直接内联原 FlowTargetKernel 的索敌解析逻辑，省去 200KB MonsterTargetResult 中间数组的写读往返；
    /// 2. 融合眩晕/脱困/攻击状态机/流场混合导航/分离力限幅/可行走格滑墙约束/位置与朝向积分；
    /// 3. 所有可写列（Motion、Status、Attack、Presentation、AttackTriggered）严格只访问当前行 storageIndex，
    ///    完全满足 Unity Job Safety System 的无竞态并行约束；
    /// 4. 近战命中时刻不争抢共享计数器，仅将独占标记 AttackTriggered[storageIndex] 置为 1，交由后续 CollectJob 顺序汇总。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct MonsterEntityStepJob : IJobParallelFor
    {
        public int GridWidth;
        public int GridHeight;
        public uint Tick;
        public float DeltaTime;
        public RoomGridTransformData GridTransform;

        [ReadOnly] public NativeArray<MonsterMetaData> Meta;
        [ReadOnly] public NativeArray<MonsterSimulationConfig> Configs;
        [ReadOnly] public NativeArray<int> FineCellOfStorageIndex;
        [ReadOnly] public NativeArray<FlowTargetCellData> FlowCellData;
        [ReadOnly] public NativeArray<Vector2> PlayerPositions;
        [ReadOnly] public NativeArray<byte> PlayerWalkable;
        [ReadOnly] public NativeArray<float2> Separation;
        [ReadOnly] public NativeArray<byte> WalkableCells;

        public NativeArray<MonsterMotionData> Motion;
        public NativeArray<MonsterStatusData> Status;
        public NativeArray<MonsterAttackData> Attack;
        public NativeArray<MonsterPresentationData> Presentation;
        [WriteOnly] public NativeArray<byte> AttackTriggered;

        public void Execute(int storageIndex)
        {
            MonsterMetaData meta = Meta[storageIndex];
            if (!meta.IsActive)
            {
                AttackTriggered[storageIndex] = 0;
                return;
            }

            MonsterMotionData currentMotion = Motion[storageIndex];
            MonsterStatusData currentStatus = Status[storageIndex];

            if (!HasReached(Tick, currentStatus.StunEndTick))
            {
                currentMotion.Velocity = Vector2.zero;
                Motion[storageIndex] = currentMotion;
                AttackTriggered[storageIndex] = 0;
                return;
            }

            ResolveTarget(
                currentMotion.Position,
                FineCellOfStorageIndex[storageIndex],
                out bool hasTarget,
                out bool isRecovering,
                out bool targetWalkable,
                out Vector2 targetPosition,
                out float targetDistanceSqr,
                out Vector2 flowDirection);

            MonsterSimulationConfig config = Configs[meta.ConfigIndex];

            if (isRecovering)
            {
                float speedMul = GetSpeedMultiplier(ref currentStatus, Tick);
                Status[storageIndex] = currentStatus;
                Vector2 recoveryVelocity = flowDirection * (config.MoveSpeed * speedMul);
                Integrate(ref currentMotion, recoveryVelocity, DeltaTime);
                Motion[storageIndex] = currentMotion;
                AttackTriggered[storageIndex] = 0;
                return;
            }

            MonsterAttackData currentAttack = Attack[storageIndex];
            MonsterPresentationData currentPresentation = Presentation[storageIndex];
            byte triggered = TickAttack(
                ref currentAttack,
                ref currentPresentation,
                config,
                Tick,
                hasTarget,
                targetDistanceSqr);
            Attack[storageIndex] = currentAttack;
            Presentation[storageIndex] = currentPresentation;
            AttackTriggered[storageIndex] = triggered;

            float currentSpeedMul = GetSpeedMultiplier(ref currentStatus, Tick);
            Status[storageIndex] = currentStatus;
            float maxSpeed = config.MoveSpeed * currentSpeedMul;

            Vector2 navigationVelocity = CalculateNavigationVelocity(
                currentMotion.Position,
                currentAttack.Phase,
                config.AttackRangeSqr,
                maxSpeed,
                hasTarget,
                targetPosition,
                flowDirection,
                targetWalkable);

            Vector2 velocity = navigationVelocity;
            if (currentAttack.Phase == MonsterAttackPhase.Ready)
            {
                float2 sep = Separation[storageIndex];
                velocity.x += sep.x;
                velocity.y += sep.y;
                float maxSpeedSqr = maxSpeed * maxSpeed;
                float velSqr = velocity.sqrMagnitude;
                if (velSqr > maxSpeedSqr)
                    velocity = (velocity / math.sqrt(velSqr)) * maxSpeed;
            }

            velocity = MovementConstraintKernel.Constrain(
                GridTransform,
                WalkableCells,
                GridWidth,
                GridHeight,
                currentMotion.Position,
                navigationVelocity,
                velocity,
                DeltaTime);

            Integrate(ref currentMotion, velocity, DeltaTime);
            Motion[storageIndex] = currentMotion;
        }

        private void ResolveTarget(
            Vector2 monsterPosition,
            int cellIndex,
            out bool hasTarget,
            out bool isRecovering,
            out bool targetWalkable,
            out Vector2 targetPosition,
            out float targetDistanceSqr,
            out Vector2 flowDirection)
        {
            if ((uint)cellIndex >= (uint)FlowCellData.Length)
            {
                hasTarget = false;
                isRecovering = false;
                targetWalkable = false;
                targetPosition = Vector2.zero;
                targetDistanceSqr = float.MaxValue;
                flowDirection = Vector2.zero;
                return;
            }

            FlowTargetCellData cell = FlowCellData[cellIndex];
            if ((cell.Flags & (FlowTargetCellData.Valid | FlowTargetCellData.Recovery)) == 0)
            {
                hasTarget = false;
                isRecovering = false;
                targetWalkable = false;
                targetPosition = Vector2.zero;
                targetDistanceSqr = float.MaxValue;
                flowDirection = Vector2.zero;
                return;
            }

            int sourceIndex = cell.SourceIndex;
            targetPosition = PlayerPositions[sourceIndex];
            targetWalkable = PlayerWalkable[sourceIndex] != 0;
            Vector2 offset = targetPosition - monsterPosition;
            targetDistanceSqr = offset.sqrMagnitude;

            if ((cell.Flags & FlowTargetCellData.Recovery) != 0)
            {
                Vector2 recoveryOffset = cell.RecoveryPosition - monsterPosition;
                float recSqr = recoveryOffset.sqrMagnitude;
                if (recSqr <= 0.000001f)
                {
                    hasTarget = false;
                    isRecovering = false;
                    targetWalkable = false;
                    targetPosition = Vector2.zero;
                    targetDistanceSqr = float.MaxValue;
                    flowDirection = Vector2.zero;
                    return;
                }

                hasTarget = true;
                isRecovering = true;
                flowDirection = recoveryOffset / math.sqrt(recSqr);
                return;
            }

            hasTarget = true;
            isRecovering = false;
            flowDirection = cell.WorldDirection;
        }

        private static byte TickAttack(
            ref MonsterAttackData attack,
            ref MonsterPresentationData presentation,
            in MonsterSimulationConfig config,
            uint tick,
            bool hasTarget,
            float targetDistanceSqr)
        {
            if (attack.Phase == MonsterAttackPhase.Ready)
            {
                if (!hasTarget || targetDistanceSqr > config.AttackRangeSqr)
                    return 0;

                attack.Phase = MonsterAttackPhase.Windup;
                attack.PhaseEndTick = tick + config.WindupTicks;
                presentation.AttackSequence++;
                return 0;
            }

            if (!HasReached(tick, attack.PhaseEndTick))
                return 0;

            if (attack.Phase == MonsterAttackPhase.Windup)
            {
                attack.Phase = MonsterAttackPhase.Recovery;
                attack.PhaseEndTick = tick + config.RecoveryTicks;
                return 1;
            }

            attack.Phase = MonsterAttackPhase.Ready;
            attack.PhaseEndTick = 0;
            return 0;
        }

        private static Vector2 CalculateNavigationVelocity(
            Vector2 position,
            MonsterAttackPhase attackPhase,
            float attackRangeSqr,
            float speed,
            bool hasTarget,
            Vector2 targetPosition,
            Vector2 flowDirection,
            bool targetWalkable)
        {
            if (attackPhase != MonsterAttackPhase.Ready || !hasTarget)
                return Vector2.zero;

            Vector2 targetOffset = targetPosition - position;
            float targetSqr = targetOffset.sqrMagnitude;
            if (targetSqr <= attackRangeSqr || !targetWalkable)
                return Vector2.zero;

            Vector2 targetDir = targetOffset / math.sqrt(targetSqr);
            Vector2 direction;
            if (flowDirection.sqrMagnitude <= 0.000001f)
            {
                direction = targetDir;
            }
            else
            {
                Vector2 blended = flowDirection * 0.75f + targetDir * 0.25f;
                float blendedSqr = blended.sqrMagnitude;
                direction = blendedSqr > 0.000001f ? blended / math.sqrt(blendedSqr) : targetDir;
            }

            return direction * speed;
        }

        private static void Integrate(
            ref MonsterMotionData motion,
            Vector2 velocity,
            float deltaTime)
        {
            motion.Velocity = velocity;
            motion.Position += velocity * deltaTime;
            if (velocity.sqrMagnitude > 0.000001f)
                motion.Yaw = math.atan2(velocity.x, velocity.y) * Mathf.Rad2Deg;
        }

        private static float GetSpeedMultiplier(ref MonsterStatusData status, uint tick)
        {
            if (HasReached(tick, status.SlowEndTick))
            {
                status.SpeedMultiplier = 1f;
                return 1f;
            }

            return status.SpeedMultiplier;
        }

        private static bool HasReached(uint tick, uint deadline) =>
            unchecked((int)(tick - deadline)) >= 0;
    }
}
