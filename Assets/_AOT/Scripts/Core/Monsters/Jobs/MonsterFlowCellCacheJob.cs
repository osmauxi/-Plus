using ProjectGame.Core.Navigation;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace ProjectGame.Core.Monsters
{
    /// <summary>
    /// 流场重建后一次性刷新全房间（默认 70×70 = 4900 格）世界方向缓存的原生 Job。
    /// 仅在流场版本号变化时运行，消除原先在 HotFix 解释层执行的双重循环与逐格向量变换开销。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct MonsterFlowCellCacheJob : IJob
    {
        public int Width;
        public int Height;
        public byte HasFlowField;
        public byte HasTopologyReferenceFlowField;
        public RoomGridTransformData GridTransform;

        [ReadOnly] public NativeArray<byte> WalkableCells;
        [ReadOnly] public NativeArray<int> FlowCosts;
        [ReadOnly] public NativeArray<Vector2> FlowDirections;
        [ReadOnly] public NativeArray<int> FlowSourceIndices;

        [ReadOnly] public NativeArray<int> TopologyFlowCosts;
        [ReadOnly] public NativeArray<Vector2> TopologyFlowDirections;
        [ReadOnly] public NativeArray<int> TopologyFlowSourceIndices;

        [WriteOnly] public NativeArray<FlowTargetCellData> FlowCellData;

        public void Execute()
        {
            int total = Width * Height;
            if (HasFlowField == 0)
            {
                for (int i = 0; i < total; i++)
                    FlowCellData[i] = FlowTargetCellData.Invalid;
                return;
            }

            for (int cellIndex = 0; cellIndex < total; cellIndex++)
            {
                if (WalkableCells[cellIndex] == 0 || FlowCosts[cellIndex] == int.MaxValue)
                {
                    FlowCellData[cellIndex] = FlowTargetCellData.Invalid;
                    continue;
                }

                Vector2 direction = FlowDirections[cellIndex];
                int sourceIndex = FlowSourceIndices[cellIndex];

                // 当密度代价导致流场方向在墙边与纯拓扑流场反向（点乘 <= 0）时，回退使用拓扑参考方向防止持续驱离卡墙。
                if (HasTopologyReferenceFlowField != 0 &&
                    TopologyFlowCosts[cellIndex] != int.MaxValue)
                {
                    Vector2 topologyDirection = TopologyFlowDirections[cellIndex];
                    if (direction.sqrMagnitude > 0.000001f &&
                        topologyDirection.sqrMagnitude > 0.000001f &&
                        Vector2.Dot(direction, topologyDirection) <= 0f)
                    {
                        direction = topologyDirection;
                        sourceIndex = TopologyFlowSourceIndices[cellIndex];
                    }
                }

                Vector2 worldDirection = GridTransform.LocalToWorldVector(direction);
                float sqrMag = worldDirection.sqrMagnitude;
                if (sqrMag > 0.000001f)
                    worldDirection /= Mathf.Sqrt(sqrMag);

                FlowCellData[cellIndex] = new FlowTargetCellData(
                    FlowTargetCellData.Valid,
                    sourceIndex,
                    worldDirection,
                    Vector2.zero);
            }
        }
    }
}
