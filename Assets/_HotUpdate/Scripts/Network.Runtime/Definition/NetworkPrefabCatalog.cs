using System.Collections.Generic;
using UnityEngine;

namespace ProjectGame.HotFix.Network.Runtime
{
    /// <summary>
    /// 上层网络预制件静态目录,存放所有注册进上层网络的NetworkPrefab的定义
    /// 二轮可以直接挪到Excel表中
    /// </summary>
    [CreateAssetMenu(fileName = "NetworkPrefabCatalog", menuName = "ProjectGame/Network/Network Prefab Catalog")]
    public sealed class NetworkPrefabCatalog : ScriptableObject
    {
        [SerializeField] private List<NetworkPrefabEntry> _entries = new List<NetworkPrefabEntry>();

        public IReadOnlyList<NetworkPrefabEntry> Entries => _entries;

        /// <summary>
        /// 根据稳定Id查询配置，当前数量很少，直接线性查找
        /// </summary>
        public bool TryGetEntry(NetworkPrefabId id, out NetworkPrefabEntry entry)
        {
            foreach (NetworkPrefabEntry candidate in _entries)
            {
                if (candidate != null && candidate.Id == id)
                {
                    entry = candidate;
                    return true;
                }
            }

            entry = null;
            return false;
        }
    }
}
