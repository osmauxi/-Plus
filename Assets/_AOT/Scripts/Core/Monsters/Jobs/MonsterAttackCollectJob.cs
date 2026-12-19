using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;

namespace ProjectGame.Core.Monsters
{
    /// <summary>
    /// 怪物近战请求顺序收集 Job（串行 IJob，在 MonsterEntityStepJob 完成后运行）。
    /// 
    /// 采用与粒子结算扫描相同的“并行写标记 + 顺序扫描归约”契约：
    /// - 只扫描前 StorageCount 项；
    /// - 输出紧凑前缀 AttackRequests[0..RequestCount)，按 storageIndex 严格递增排列，确保后续近战物理解析顺序确定；
    /// - 尾部旧数据不被消费，因此无需在每帧对整个请求数组清零；即使 StorageCount == 0 也会将 RequestCount 写为 0。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct MonsterAttackCollectJob : IJob
    {
        public int StorageCount;

        [ReadOnly] public NativeArray<byte> AttackTriggered;
        [ReadOnly] public NativeArray<MonsterMetaData> Meta;
        [ReadOnly] public NativeArray<MonsterSimulationConfig> Configs;

        [WriteOnly] public NativeArray<MonsterAttackRequestData> AttackRequests;
        [WriteOnly] public NativeReference<int> RequestCount;

        public void Execute()
        {
            int count = 0;
            for (int storageIndex = 0; storageIndex < StorageCount; storageIndex++)
            {
                if (AttackTriggered[storageIndex] == 0)
                    continue;

                MonsterSimulationConfig config = Configs[Meta[storageIndex].ConfigIndex];
                AttackRequests[count++] = new MonsterAttackRequestData(
                    storageIndex,
                    config.AttackProfileIndex,
                    config.AttackDamage);
            }

            RequestCount.Value = count;
        }
    }
}
