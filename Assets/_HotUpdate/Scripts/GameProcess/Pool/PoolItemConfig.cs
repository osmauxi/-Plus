namespace ProjectGame.HotFix.Gameplay.Pooling
{
    /// <summary>
    /// 单个对象池的运行时配置，由 Excel 配表转换而来 
    /// </summary>
    public sealed class PoolItemConfig
    {
        public PoolItemConfig(string id, string prefabAddress, int initialCapacity, int maxSize)
        {
            Id = id;
            PrefabAddress = prefabAddress;
            InitialCapacity = initialCapacity;
            MaxSize = maxSize;
        }

        public string Id { get; }
        public string PrefabAddress { get; }
        public int InitialCapacity { get; }
        public int MaxSize { get; }
    }
}
