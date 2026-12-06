using Cysharp.Threading.Tasks;
using MessagePack;
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.AddressableAssets;

namespace ProjectGame.HotFix.Config
{
    public class ConfigManager
    {
        public static ConfigManager instance;
        public static ConfigManager Instance => instance ??= new ConfigManager();
        //所有热更数据项的存储字典
        private readonly Dictionary<Type, object> _allConfigs = new Dictionary<Type, object>();

        /// <summary>
        /// 加载某张特定的表
        /// </summary>
        public Dictionary<int, T> LoadTable<T>(byte[] rawData) =>
            MessagePackSerializer.Deserialize<Dictionary<int, T>>(rawData);

        public void RegisterTable<T>(Dictionary<int, T> dict)
        {
            _allConfigs[typeof(T)] = dict;
        }

        public void ClearAll()
        {
            _allConfigs.Clear();
        }

        /// <summary>
        /// 极速获取指定配置表的字典 (时间复杂度 O(1)，无 GC)
        /// 用法: var itemDict = ConfigManager.Instance.GetTable<Config_Item>();
        /// </summary>
        public Dictionary<int, T> GetTable<T>() =>
            (Dictionary<int, T>)_allConfigs[typeof(T)];

        /// <summary>
        /// 一键全量加载所有核心配表
        /// </summary>
        public async UniTask LoadAllConfigsAsync()
        {
            Debug.Log("[ConfigManager] 开始批量加载 Config 标签下的所有二进制配表...");

            // Addressables结合UniTask的丝滑写法
            var handle = Addressables.LoadAssetsAsync<TextAsset>("Config", (asset) =>
            {
                ConfigRegister.ParseAndRegister(asset.name, asset.bytes);
            });

            try
            {
                //直接调用 ToUniTask()，完美接入 UniTask 的零 GC 等待环
                await handle.ToUniTask();
                Debug.Log($"<color=green>[ConfigManager] 全量配置表加载完毕！共 {_allConfigs.Count} 张表 </color>");
            }
            finally
            {
                if (handle.IsValid())
                    Addressables.Release(handle);
            }
        }
    }
}
