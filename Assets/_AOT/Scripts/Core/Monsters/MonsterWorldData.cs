using UnityEngine;

namespace ProjectGame.Core.Monsters
{
    public struct MonsterMetaData
    {
        public ushort ConfigIndex;
        // 底层用 byte 存储活跃标记，确保整个结构体满足 Blittable，支持托管数组与 NativeArray 整块内存拷贝。
        private byte _active;

        public bool IsActive
        {
            get => _active != 0;
            set => _active = value ? (byte)1 : (byte)0;
        }

        public byte ActiveByte => _active;
    }

    public struct MonsterMotionData
    {
        public Vector2 Position;
        public Vector2 Velocity;
        public float Yaw;
    }
}
