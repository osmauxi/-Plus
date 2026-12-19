using System;
using System.Collections.Generic;
using ProjectGame.Core.Monsters;
using ProjectGame.HotFix.Gameplay.Monsters;
using Unity.Profiling;
using UnityEngine;

namespace ProjectGame.HotFix.Gameplay.Weapon
{
    /// <summary>
    /// 武器弹丸模拟执行后端策略接口。
    /// </summary>
    public interface IProjectileSimulationBackend : IDisposable
    {
        event Action<ProjectileImpact> Impact;
        event Action<ProjectileState> Removed;

        void Tick(float deltaTime);
        void MarkTargetAsHit(uint projectileId, ulong targetEntityId);
        float GetDebugRadius(int index);
    }

    public enum ProjectileSimulationBackendKind : byte
    {
        ManagedSoA = 0,
        ManualNativeSoABurst = 1,
    }

    public static class ProjectileSimulationBackendFactory
    {
        public static IProjectileSimulationBackend Create(
            ProjectileSimulationBackendKind kind,
            ProjectileWorld world,
            ShotRepository shots,
            ProjectileSimulationConfig config,
            MonsterRuntimeService monsters,
            IProjectileEffectDispatcher effects = null,
            BurstJobScheduleMode scheduleMode = BurstJobScheduleMode.AutoThreshold)
        {
            return kind switch
            {
                ProjectileSimulationBackendKind.ManagedSoA =>
                    new ProjectileSimulation(world, shots, config, monsters, effects),
                ProjectileSimulationBackendKind.ManualNativeSoABurst =>
                    new ProjectileNativeSoABurstBackend(world, shots, config, monsters, effects, scheduleMode),
                _ => throw new NotSupportedException($"未支持的弹丸模拟后端：{kind}"),
            };
        }
    }

    /// <summary>
    /// 服务器子弹数据模拟（Managed SoA 基线实现）。碰撞、伤害接口、表现通知分别处理
    /// </summary>
    public sealed class ProjectileSimulation : IProjectileSimulationBackend
    {
        private readonly ProjectileWorld _world;
        private readonly ShotRepository _shots;
        private readonly ProjectileSimulationConfig _config;
        private readonly MonsterRuntimeService _monsters;
        private readonly IProjectileEffectDispatcher _effects;

        public event Action<ProjectileImpact> Impact;
        public event Action<ProjectileState> Removed;

        private const int OverlapBufferSize = 8;
        private const int CastBufferSize = 16;

        private readonly Collider[] _overlapBuffer = new Collider[OverlapBufferSize];
        private readonly RaycastHit[] _castBuffer = new RaycastHit[CastBufferSize];
        private int[] _monsterCandidates = Array.Empty<int>();
        private readonly Dictionary<uint, HashSet<ulong>> _hitEntities = new();
        private readonly Stack<HashSet<ulong>> _hitEntityPool = new();

        private static readonly ProfilerMarker MonsterNarrowPhaseMarker =
            new("Weapon.Projectile.MonsterNarrowPhase");
        private static readonly ProfilerMarker TickMarker =
            new("Weapon.Projectile.Tick");
        private static readonly ProfilerMarker ActiveLoopMarker =
            new("Weapon.Projectile.ActiveLoop");
        private static readonly ProfilerMarker MonsterQueryMarker =
            new("Weapon.Projectile.MonsterQuery");
        private static readonly ProfilerMarker ResolveContactMarker =
            new("Weapon.Projectile.ResolveContact");
        private static readonly ProfilerMarker EffectDispatchMarker =
            new("Weapon.Projectile.EffectDispatch");
        private static readonly ProfilerMarker RemoveMarker =
            new("Weapon.Projectile.Remove");
        private static readonly ProfilerMarker HitSetMarker =
            new("Weapon.Projectile.HitSet");

        private enum ContactKind : byte
        {
            None,
            World,
            Monster,
        }

        private struct Contact
        {
            public ContactKind Kind;
            public int MonsterStorageIndex;
            public Vector3 Point;
            public Vector3 Normal;
            public float Distance;
        }

        public ProjectileSimulation(ProjectileWorld world, ShotRepository shots,
            ProjectileSimulationConfig config,
            MonsterRuntimeService monsters,
            IProjectileEffectDispatcher effects = null)
        {
            _world = world;
            _shots = shots;
            _config = config;
            _monsters = monsters;
            _effects = effects ?? NoneProjectileEffectDispatcher.Instance;
        }

        /// <summary>
        /// 遍历所有子弹，模拟它，还活着就写回，死了就删
        /// </summary>
        public void Tick(float deltaTime)
        {
            using (TickMarker.Auto())
            {
                MonsterRoomRuntime room = _monsters.AuthorityRoom;
                if (room != null)
                    EnsureMonsterCandidateCapacity(room.World.StorageCount);

                using (ActiveLoopMarker.Auto())
                {
                    for (int i = _world.Count - 1; i >= 0; i--)
                    {
                        if (Simulate(i, deltaTime))
                            continue;

                        ProjectileState projectile = default;
                        _world.Read(i, ref projectile);
                        using (RemoveMarker.Auto())
                        {
                            //子弹死了，把快照找出来，发事件给表现层，然后删掉
                            ShotContext shot = _shots.Get(projectile.ShotId);
                            WeaponStatSnapshot stats = _world.StatSnapshots[i];
                            using (EffectDispatchMarker.Auto())
                                _effects.DispatchDestroyed(ref projectile,
                                    new ProjectileDestroyedEffectContext(shot, stats));

                            _world.RemoveAtSwapBack(i);
                            //哈希表回收，对象回池
                            if (_hitEntities.Remove(projectile.ProjectileId,
                                    out HashSet<ulong> hitEntities))
                            {
                                hitEntities.Clear();
                                _hitEntityPool.Push(hitEntities);
                            }

                            _shots.ReleaseProjectile(projectile.ShotId);
                            Removed?.Invoke(projectile);
                        }
                    }
                }
            }
        }
        /// <summary>
        /// 单颗子弹的模拟逻辑，返回bool代表子弹是否还活着
        /// </summary>
        private bool Simulate(int index, float deltaTime)
        {
            uint[] projectileIds = _world.ProjectileIds;
            ulong[] shotIds = _world.ShotIds;
            WeaponStatSnapshot[] statSnapshots = _world.StatSnapshots;
            ulong[] ownerEntityIds = _world.OwnerEntityIds;
            Vector3[] positions = _world.Positions;
            Vector3[] velocities = _world.Velocities;
            float[] remainingLifeTimes = _world.RemainingLifeTimes;
            float[] sizeMultipliers = _world.SizeMultipliers;
            ProjectileFlags[] flagsByIndex = _world.Flags;

            ulong shotId = shotIds[index];
            ulong ownerEntityId = ownerEntityIds[index];
            WeaponStatSnapshot stats = statSnapshots[index];

            float remainingLifeTime = remainingLifeTimes[index];
            Vector3 position = positions[index];
            Vector3 velocity = velocities[index];
            float sizeMultiplier = sizeMultipliers[index];
            ProjectileFlags flags = flagsByIndex[index];
            //先算当前Tick最多运动时间
            float travelTime = Mathf.Min(deltaTime, remainingLifeTime);
            remainingLifeTime -= deltaTime;
            remainingLifeTimes[index] = remainingLifeTime;
            //用速度求出当前Tick的位移
            float remaining = velocity.magnitude * travelTime;
            //碰撞检测半径，这里碰撞检测类似拿一个碰撞球沿路径扫过去
            float radius = Mathf.Max(_config.MinimumRadius, stats.ProjectileSize * sizeMultiplier * 0.5f);
            int collisionCount = 0;

            Vector3 direction = velocity.normalized;
            bool hasState = false;
            ShotContext shot = default;
            ProjectileState projectile = default;
            //仅出生后的第一次模拟执行一次Overlap检测
            if ((flags & ProjectileFlags.SpawnChecked) == 0)
            {
                flags |= ProjectileFlags.SpawnChecked;
                flagsByIndex[index] = flags;

                if (TryInitialOverlap(position, projectileIds[index], ownerEntityId,
                        radius, direction, out var initialHit))
                {
                    collisionCount++;
                    shot = _shots.Get(shotId);

                    _world.Read(index, ref projectile);
                    hasState = true;
                    projectile.RemainingLifeTime = remainingLifeTime;
                    if (!ResolveContact(ref projectile, shot, stats, radius, direction, ref remaining, initialHit))
                    {
                        _world.Write(index, projectile);
                        return false;
                    }
                }
            }
            //Mathf.Epsilon为比0大的极限最小浮点值，防浮点误差
            while(remaining > Mathf.Epsilon)
            {
                //已到最大碰撞限制就死掉，防止卡死
                if(collisionCount++ >= _config.MaxCollisionsPerTick)
                    return false;
                //每次循环重新取方向，考虑弹射的情况
                if (hasState)
                    direction = projectile.Velocity.normalized;
                else
                    direction = velocity.normalized;
                //碰撞检测没找到，直接加位置结束
                Vector3 castPosition = hasState ? projectile.Position : position;
                uint projectileId = hasState ? projectile.ProjectileId : projectileIds[index];
                if(!TryCast(castPosition, projectileId, ownerEntityId, radius,
                        direction, remaining, out var hit))
                {
                    if (hasState)
                        projectile.Position += direction * remaining;
                    else
                        positions[index] = castPosition + direction * remaining;
                    break;
                }

                if (!hasState)
                {
                    shot = _shots.Get(shotId);
                    _world.Read(index, ref projectile);
                    hasState = true;
                    projectile.RemainingLifeTime = remainingLifeTime;
                }

                if(!ResolveContact(ref projectile, shot, stats, radius, direction, ref remaining, hit))
                {
                    _world.Write(index, projectile);
                    return false;
                }
            }

            if (hasState)
            {
                projectile.RemainingLifeTime = remainingLifeTime;
                _world.Write(index, projectile);
            }

            return remainingLifeTime > 0f;
        }

        public float GetDebugRadius(int index)
        {
            ProjectileState projectile = default;
            _world.Read(index, ref projectile);
            WeaponStatSnapshot stats = _world.StatSnapshots[index];
            return Mathf.Max(_config.MinimumRadius,
                stats.ProjectileSize * projectile.SizeMultiplier * 0.5f);
        }
        /// <summary>
        /// 已经得到Contact以后，如何处理这次碰撞
        /// 返回bool代表碰撞处理完成后，当前子弹能否继续存活进行下一次模拟
        /// </summary>
        private bool ResolveContact(
              ref ProjectileState projectile,
              in ShotContext shot,
              in WeaponStatSnapshot stats,
              float radius,
              Vector3 direction,
              ref float remaining,
              in Contact hit)
        {
            using (ResolveContactMarker.Auto())
            {
                return ResolveContactCore(ref projectile, shot, stats, radius, direction,
                    ref remaining, hit);
            }
        }

        private bool ResolveContactCore(
              ref ProjectileState projectile,
              in ShotContext shot,
              in WeaponStatSnapshot stats,
              float radius,
              Vector3 direction,
              ref float remaining,
              in Contact hit)
        {
            //先推进到碰撞位置，碰撞是球体，hit.Point是不准确的
            projectile.Position += direction * hit.Distance;
            //更新子弹运动的剩余距离
            remaining = Mathf.Max(0, remaining - hit.Distance);
            bool isMonsterContact = hit.Kind == ContactKind.Monster;
            ulong targetEntityId = 0;
            bool hasTarget = false;
            float damage = stats.Damage * projectile.DamageMultiplier;

            if (isMonsterContact)
            {
                    targetEntityId = _monsters.GetMonsterEntityId(hit.MonsterStorageIndex);
                hasTarget = _monsters.DamageMonster(hit.MonsterStorageIndex, damage);
            }

            ProjectileHitResolution resolution = ProjectileHitResolution.Destroy;
            float projectileSize = stats.ProjectileSize * projectile.SizeMultiplier;
            bool isCritical = (projectile.Flags & ProjectileFlags.Critical) != 0;
            float vfxWeight = ProjectileImpactVfxWeight.Calculate(damage, projectileSize, isCritical);
            //是可攻击对象
            if (isMonsterContact)
            {
                if (hasTarget)
                {
                    //记录攻击过的怪物，防止穿透弹体重复命中
                    RememberHit(projectile.ProjectileId, targetEntityId);
                    projectile.HitCount++;
                    using (EffectDispatchMarker.Auto())
                        _effects.DispatchHit(ref projectile,
                            new ProjectileHitContext(shot, stats, targetEntityId, hit.Point, hit.Normal));

                    if (projectile.PierceRemaining > 0)
                    {
                        projectile.PierceRemaining--;
                        resolution = ProjectileHitResolution.Continue;
                    }
                }
            }
            //是墙壁
            else
            {
                if (projectile.BounceRemaining > 0)
                {
                    var reflected = Vector3.Reflect(direction, hit.Normal);
                    reflected.y = 0f;
                    if (reflected.sqrMagnitude > Mathf.Epsilon)
                    {
                        projectile.BounceRemaining--;
                        //反弹改变方向不改变速度
                        projectile.Velocity = reflected.normalized * projectile.Velocity.magnitude;
                        using (EffectDispatchMarker.Auto())
                            _effects.DispatchBounce(ref projectile, shot, stats, hit.Point, hit.Normal);
                        //将当前位置推出表面，防止出现下一轮检测到同一面
                        projectile.Position = hit.Point + hit.Normal * (radius + _config.SurfaceOffset);
                        resolution = ProjectileHitResolution.Continue;
                    }
                }
            }

            if (resolution == ProjectileHitResolution.Continue)
            {
                //位置加上偏移，也是防止检测到同一表面
                float offset = Mathf.Max(0.001f, _config.SurfaceOffset);
                projectile.Position += projectile.Velocity.normalized * offset;
                remaining = Mathf.Max(0, remaining - offset);
            }

            //表现层事件在伤害、特殊 Effect、穿透和反弹全部结算后统一发布。
            //Projectile 快照已经包含最终速度、剩余次数和命中次数，外部无需重复计算。
            Impact?.Invoke(new ProjectileImpact
            {
                Shot = shot,
                Projectile = projectile,
                Point = hit.Point,
                Normal = hit.Normal,
                HasTarget = hasTarget,
                TargetEntityId = hasTarget ? targetEntityId : 0,
                VfxWeight = vfxWeight,
                Resolution = resolution,
            });

            return resolution == ProjectileHitResolution.Continue;
        }

        private bool HasHit(uint projectileId, ulong entityId) =>
            _hitEntities.TryGetValue(projectileId, out HashSet<ulong> entities) && entities.Contains(entityId);

        private void RememberHit(uint projectileId, ulong entityId)
        {
            using (HitSetMarker.Auto())
            {
                if (!_hitEntities.TryGetValue(projectileId, out HashSet<ulong> entities))
                {
                    entities = _hitEntityPool.Count > 0 ? _hitEntityPool.Pop() : new HashSet<ulong>();
                    _hitEntities.Add(projectileId, entities);
                }
                entities.Add(entityId);
            }
        }

        /// <summary>
        /// 为运行中生成的新弹体继承一次已经结算过的目标命中。
        /// 分裂弹出生在命中表面，下一 Tick 必须忽略它的出生宿主，避免被初始 Overlap 立即回收。
        /// </summary>
        public void MarkTargetAsHit(uint projectileId, ulong targetEntityId) =>
            RememberHit(projectileId, targetEntityId);

        public void Dispose()
        {
        }


        /// <summary>
        /// 获取怪物候选之后，进行窄相检测，判断是否真的碰撞到怪物
        /// </summary>
        private bool TryFindMonsterContact(
            Vector3 position,
            uint projectileId,
            ulong ownerEntityId,
            float projectileRadius,
            Vector3 direction,
            float maxDistance,
            bool initialOverlap,
            out Contact contact)
        {
            contact = default;
            MonsterRoomRuntime room = _monsters.AuthorityRoom;
            if (room == null)
                return false;

            Vector2 start = new Vector2(position.x, position.z);
            Vector2 planarDirection = new Vector2(direction.x, direction.z);
            Vector2 end = start + planarDirection * maxDistance;
            //将子弹碰撞半径与怪物的圆形受击半径相加，得到一个组合半径，用于判断子弹与怪物的碰撞
            float monsterHitRadius = room.MonsterHitRadius;
            float combinedRadius = projectileRadius + monsterHitRadius;
            //后面会大量使用半径的平方，提前算好
            float combinedRadiusSq = combinedRadius * combinedRadius;
            float nearest = float.PositiveInfinity;
            bool found = false;

            int candidateCount;
            using (MonsterQueryMarker.Auto())
                candidateCount = room.QueryMonsterCandidates(
                    start, initialOverlap ? start : end, combinedRadius, _monsterCandidates);

            using (MonsterNarrowPhaseMarker.Auto())
            {
                //遍历所有候选怪物，进行窄相检测
                for (int i = 0; i < candidateCount; i++)
                {
                    int storageIndex = _monsterCandidates[i];
                    //是子弹的拥有者，怪物不是被再次命中
                    ulong entityId = _monsters.GetMonsterEntityId(storageIndex);
                    if (entityId == ownerEntityId || HasHit(projectileId, entityId))
                        continue;
                    //center为怪物的圆心，toCenter为子弹起点指向怪物圆心的向量
                    //pathDistance为子弹到达碰撞点的距离
                    Vector2 center = room.World.Motion[storageIndex].Position;
                    Vector2 toCenter = center - start;
                    float pathDistance;

                    if (initialOverlap)
                    {
                        if (toCenter.sqrMagnitude > combinedRadiusSq)
                            continue;
                        pathDistance = 0f;
                    }
                    else
                    {
                        //出生在怪物圆心内，直接判定碰撞
                        if (toCenter.sqrMagnitude <= combinedRadiusSq)
                            pathDistance = 0f;
                        else
                        {
                            //点乘，将怪物相对于子弹起点的位置投影到子弹的运动方向上，得到子弹到达碰撞点的距离
                            //这时我们知道斜边(起点到怪物圆心的距离)和一条直角边(子弹到达碰撞点的距离)
                            //可以用勾股定理求出另一条直角边(子弹到达碰撞点的距离)，这里就能使用半径来判定是否碰撞
                            float projection = Vector2.Dot(toCenter, planarDirection);
                            //discriminant求得值为垂直边勾股定理和垂直边平方小于等于组合判定半径平方两个公式的组合代换
                            //大于0说明有交点，小于0说明没有交点
                            float discriminant = projection * projection - (toCenter.sqrMagnitude - combinedRadiusSq);
                            if (projection < 0f || discriminant < 0f)
                                continue;
                            //求出交点的水平距离
                            float horizontalDistance = projection - Mathf.Sqrt(discriminant);
                            if (horizontalDistance < 0f)
                                continue;
                            pathDistance = horizontalDistance;
                            if (pathDistance > maxDistance)
                                continue;
                        }
                    }
                    //只找最近的怪物
                    if (pathDistance >= nearest)
                        continue;
                    //求出碰撞点的世界坐标，计算碰撞点到怪物圆心的法线向量
                    Vector3 projectileAtHit = position + direction * pathDistance;
                    Vector2 normal2 = new Vector2(projectileAtHit.x - center.x,projectileAtHit.z - center.y);
                    if (normal2.sqrMagnitude > 0.0001f)
                        normal2.Normalize();
                    else
                        normal2 = -planarDirection;
                    //组合碰撞信息
                    contact = new Contact
                    {
                        Kind = ContactKind.Monster,
                        MonsterStorageIndex = storageIndex,
                        Point = new Vector3(
                            center.x + normal2.x * monsterHitRadius,
                            projectileAtHit.y,
                            center.y + normal2.y * monsterHitRadius),
                        Normal = new Vector3(normal2.x, 0f, normal2.y),
                        Distance = pathDistance
                    };

                    nearest = pathDistance;
                    found = true;
                }
            }

            return found;
        }
        /// <summary>
        /// 确保候选结果数组容量足够
        /// </summary>
        private void EnsureMonsterCandidateCapacity(int storageCount)
        {
            if (_monsterCandidates.Length >= storageCount)
                return;
            int capacity = Math.Max(storageCount, _monsterCandidates.Length == 0 ? 64 : _monsterCandidates.Length * 2);
            Array.Resize(ref _monsterCandidates, capacity);
        }
        /// <summary>
        /// 处理子弹的碰撞检测，返回是否有碰撞发生，并输出碰撞信息
        /// 这里同时包括世界碰撞和怪物碰撞，取最近的碰撞点
        /// </summary>
        private bool TryCast(Vector3 position, uint projectileId, ulong ownerEntityId, float radius,
            Vector3 direction, float distance, out Contact contact)
        {
            int mask = _config.WorldMask.value;
            //碰撞信息会存进缓存的_castBuffer中，无额外GC
            int count = Physics.SphereCastNonAlloc(
                            position,
                            radius,
                            direction,
                            _castBuffer,
                            distance,
                            mask,
                            QueryTriggerInteraction.Collide);
            contact = default;
            float nearest = float.PositiveInfinity;
            //拿最近的碰撞体
            for (int i = 0; i < count; i++)
            {
                RaycastHit hit = _castBuffer[i];

                if (hit.distance >= nearest)
                    continue;

                nearest = hit.distance;

                contact = new Contact
                {
                    Kind = ContactKind.World,
                    MonsterStorageIndex = -1,
                    Point = hit.point,
                    Normal = hit.normal,
                    Distance = hit.distance,
                };
            }
            //再处理一次怪物碰撞，但始终返回最近的碰撞点，可能是墙壁，也可能是怪物
            if (TryFindMonsterContact(position, projectileId, ownerEntityId, radius, direction,
                    distance, false, out Contact monsterContact) &&
                                     (contact.Kind == ContactKind.None || monsterContact.Distance < contact.Distance))
                contact = monsterContact;

            return contact.Kind != ContactKind.None;
        }
        /// <summary>
        /// 在子弹生成时进行判定，针对子弹生成在碰撞体内部的情况
        /// </summary>
        private bool TryInitialOverlap(
            Vector3 position,
            uint projectileId,
            ulong ownerEntityId,
            float radius,
            Vector3 direction,
            out Contact contact)
        {
            //原地判定一次碰撞
            int count = Physics.OverlapSphereNonAlloc(
                position,
                radius,
                _overlapBuffer,
                _config.WorldMask.value,
                QueryTriggerInteraction.Collide);
            //取第一个命中的碰撞体
            if (count > 0)
            {
                Collider collider = _overlapBuffer[0];
                Vector3 point = collider.ClosestPoint(position);
                Vector3 normal = position - point;

                contact = new Contact
                {
                    Kind = ContactKind.World,
                    MonsterStorageIndex = -1,
                    Point = point,
                    Normal = normal.sqrMagnitude > 0.0001f ? normal.normalized : -direction,
                    Distance = 0f
                };

                return true;
            }
            //没找到墙壁碰撞，尝试找怪物碰撞
            return TryFindMonsterContact(position, projectileId, ownerEntityId, radius, direction,
                0f, true, out contact);
        }
    }

}
