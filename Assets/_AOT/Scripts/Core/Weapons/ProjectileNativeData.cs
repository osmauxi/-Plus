using UnityEngine;

namespace ProjectGame.Core.Weapons
{
    public static class ProjectileNativeConstants
    {
        // 与 HotFix 层 ProjectileFlags.SpawnChecked (1 << 1) 位定义对齐，避免 AOT 反向引用 HotFix 程序集。
        public const ushort SpawnCheckedBit = 1 << 1;

        // 每颗弹丸内联记录的已命中怪物上限（常规武器穿透 0~4，高压测试枪穿透 8 + 分裂宿主 1 = 9，16 槽留有充足余量）。
        public const int MaxInlineHits = 16;
        public const byte HitHistoryOverflowSentinel = byte.MaxValue;
    }

    public enum ProjectileNativeContactKind : byte
    {
        None = 0,
        World = 1,
        Monster = 2,
    }

    public enum ProjectileNativeStepAction : byte
    {
        // 本帧无任何碰撞且剩余寿命 > 0：终点坐标已在 Burst 中直接写回，主线程零开销跳过。
        FreeAlive = 0,
        // 本帧无任何碰撞但剩余寿命 <= 0：终点已更新，主线程仅执行销毁事件与倒序 SwapBack。
        ExpireNoContact = 1,
        // 出生首帧的 InitialOverlap 命中了墙壁或怪物，需主线程按 Distance=0 结算并决定是否继续飞行。
        ResolveInitialContact = 2,
        // 正常扫掠段命中了墙壁或怪物，需主线程结算伤害、特殊 Effect 与穿透/反弹。
        ResolveCastContact = 3,
        // 极端穿透（已命中目标数 >= 16 触发溢出表）或同帧被冲击波重定位后的完整回退路径。
        FallbackSimulate = 4,
    }

    public struct ProjectilePreStepData
    {
        public Vector3 Origin;
        public Vector3 Direction;
        public float Radius;
        public float MaxDistance;
        public byte NeedsInitialOverlap;
    }

    public struct ProjectileWorldContactInput
    {
        public byte HasInitialOverlapHit;
        public byte HasCastHit;
        public float Distance;
        public Vector3 Point;
        public Vector3 Normal;
    }

    public struct ProjectileNativeSweepResult
    {
        public ProjectileNativeStepAction Action;
        public ProjectileNativeContactKind ContactKind;
        public byte ExecutedQueryCount;
        public int MonsterStorageIndex;
        public float Distance;
        public Vector3 Point;
        public Vector3 Normal;
        public int FirstQueryCandidates;
        public int FirstQueryVisitedNodes;
        public int SecondQueryCandidates;
        public int SecondQueryVisitedNodes;
    }
}
