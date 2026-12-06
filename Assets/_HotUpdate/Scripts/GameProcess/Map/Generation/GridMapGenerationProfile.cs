using System;
using UnityEngine;
using UnityEngine.Serialization;

namespace ProjectGame.HotFix.Gameplay.Map.Generation
{
    /// <summary>
    /// GridGraph策略的Inspector 配置
    /// 后续接入 Excel 后，可以直接由表数据构造MapGenerationSettings
    /// </summary>
    [Serializable]
    public sealed class GridMapGenerationProfile
    {
        [SerializeField, Min(2)] private int _minRoomCount = 12;
        [SerializeField, Min(2)] private int _maxRoomCount = 16;
        [SerializeField, Min(1)] private int _minBossDistance = 6;
        [SerializeField, Range(2, 4)] private int _maxConnectionsPerRoom = 4;
        [FormerlySerializedAs("_roomSpacing")]
        [SerializeField, Min(1f)] private float _baseRoomSize = 70f;

        [Tooltip("每层地图生成前确定一次统一缩放；该层的所有房间共享此 Scale ")]
        [SerializeField] private float[] _allowedRoomScales = { 0.75f, 1f, 1.25f };

        [SerializeField, Min(1)] private int _maxGenerationAttempts = 20;

        public MapGenerationSettings CreateSettings(int seed)
        {
            // 使用独立随机流选择整层统一 Scale，避免影响拓扑随机序列
            int scaleSeed = unchecked(seed * 486187739 + 104729);
            System.Random scaleRandom = new System.Random(scaleSeed);
            float roomScale = _allowedRoomScales[scaleRandom.Next(_allowedRoomScales.Length)];

            return new MapGenerationSettings(
                _minRoomCount,
                _maxRoomCount,
                _minBossDistance,
                _maxConnectionsPerRoom,
                _baseRoomSize,
                roomScale,
                _maxGenerationAttempts);
        }
    }
}
