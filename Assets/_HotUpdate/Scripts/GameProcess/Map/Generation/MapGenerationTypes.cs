using System;

namespace ProjectGame.HotFix.Gameplay.Map.Generation
{
    /// <summary>
    /// 房间的玩法类型
    /// </summary>
    public enum RoomType : byte
    {
        None = 0,
        Start = 1,
        Combat = 2,
        Elite = 3,
        Treasure = 4,
        Shop = 5,
        Boss = 6
    }

    /// <summary>
    /// 地图空间布局策略
    /// </summary>
    public enum MapLayoutStrategyType : byte
    {
        None = 0,
        GridGraph = 1,
        Corridor = 2,
        StressArena = 3
    }

    /// <summary>
    /// 房间模板允许参与的地图策略 该枚举只用于配置过滤，不等同于策略类型编号
    /// </summary>
    [Flags]
    public enum MapStrategyMask : ushort
    {
        None = 0,
        GridGraph = 1 << 0,
        Corridor = 1 << 1,
        All = GridGraph | Corridor
    }

    /// <summary>
    /// 逻辑连接在视觉构建阶段的呈现方式
    /// </summary>
    public enum ConnectionPresentationMode : byte
    {
        None = 0,
        Seamless = 1,
        ConnectionView = 2
    }

    public static class MapStrategyMaskUtility
    {
        public static MapStrategyMask FromStrategyType(MapLayoutStrategyType strategyType)
        {
            return strategyType switch
            {
                MapLayoutStrategyType.GridGraph => MapStrategyMask.GridGraph,
                MapLayoutStrategyType.Corridor => MapStrategyMask.Corridor,
                // 压测场复用 Grid 房间模板，只改变布局和运行时生成规则。
                MapLayoutStrategyType.StressArena => MapStrategyMask.GridGraph,
                _ => MapStrategyMask.None
            };
        }
    }

    /// <summary>
    /// 地图生成配置
    /// </summary>
    public readonly struct MapGenerationSettings
    {
        public int MinRoomCount { get; }
        public int MaxRoomCount { get; }
        public int MinBossDistance { get; }
        public int MaxConnectionsPerRoom { get; }
        public float BaseRoomSize { get; }
        public float RoomScale { get; }
        public float RoomSpacing => BaseRoomSize * RoomScale;
        public int MaxGenerationAttempts { get; }

        public MapGenerationSettings(
            int minRoomCount,
            int maxRoomCount,
            int minBossDistance,
            int maxConnectionsPerRoom,
            float baseRoomSize,
            float roomScale,
            int maxGenerationAttempts)
        {
            MinRoomCount = minRoomCount;
            MaxRoomCount = maxRoomCount;
            MinBossDistance = minBossDistance;
            MaxConnectionsPerRoom = maxConnectionsPerRoom;
            BaseRoomSize = baseRoomSize;
            RoomScale = roomScale;
            MaxGenerationAttempts = maxGenerationAttempts;
        }
    }

    /// <summary>
    /// 某一层地图的生成请求
    /// </summary>
    public readonly struct MapGenerationRequest
    {
        public int Seed { get; }
        public int Level { get; }
        public int PlayerCount { get; }
        public MapGenerationSettings Settings { get; }

        public MapGenerationRequest(int seed, int level, int playerCount, MapGenerationSettings settings)
        {
            Seed = seed;
            Level = level;
            PlayerCount = playerCount;
            Settings = settings;
        }
    }
}
