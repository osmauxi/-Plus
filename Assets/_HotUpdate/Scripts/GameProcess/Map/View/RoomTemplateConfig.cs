using ProjectGame.HotFix.Gameplay.Map.Generation;

namespace ProjectGame.HotFix.Gameplay.Map.View
{
    /// <summary>
    /// 配表数据在地图运行时的只读房间模板 
    /// TemplateId 用于网络构建方案和配置查找，PoolId 用于 LocalObjectPool 实例化预制体 
    /// </summary>
    public sealed class RoomTemplateConfig
    {
        public int TemplateId { get; }
        public RoomType RoomType { get; }
        public MapStrategyMask AllowedStrategyMask { get; }
        public string PoolId { get; }
        public ConnectorMask SupportedConnectorMask { get; }
        public bool AllowUnusedConnectors { get; }
        public QuarterTurnMask AllowedRotations { get; }
        public int Priority { get; }
        public float Weight { get; }

        public RoomTemplateConfig(
            int templateId,
            RoomType roomType,
            MapStrategyMask allowedStrategyMask,
            string poolId,
            ConnectorMask supportedConnectorMask,
            bool allowUnusedConnectors,
            QuarterTurnMask allowedRotations,
            int priority,
            float weight)
        {
            TemplateId = templateId;
            RoomType = roomType;
            AllowedStrategyMask = allowedStrategyMask;
            PoolId = poolId?.Trim();
            SupportedConnectorMask = supportedConnectorMask;
            AllowUnusedConnectors = allowUnusedConnectors;
            AllowedRotations = allowedRotations;
            Priority = priority;
            Weight = weight;
        }

        public bool SupportsStrategy(MapLayoutStrategyType strategyType)
        {
            MapStrategyMask strategyMask = MapStrategyMaskUtility.FromStrategyType(strategyType);
            return strategyMask != MapStrategyMask.None && (AllowedStrategyMask & strategyMask) != 0;
        }
    }
}
