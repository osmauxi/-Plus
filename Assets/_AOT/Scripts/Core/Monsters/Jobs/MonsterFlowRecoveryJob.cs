using ProjectGame.Core.Navigation;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace ProjectGame.Core.Monsters
{
    /// <summary>
    /// 阻挡格脱困恢复缓存的按需填充 Job（串行 IJob）。
    /// 
    /// 设计说明：
    /// - 绝大多数怪物始终位于可行走格（FlowCellData[cellIndex].Flags != 0），Burst 线性扫过 10024 个下标仅需微秒级耗时；
    /// - 只有当怪物因击退或出生落在非可行走格，且该格在本轮流场版本尚未计算过脱困目标时，才做一次环形最近可达格搜索并缓存；
    /// - 同时彻底移除原先每帧在热更层拷贝 _targetPositionScratch 的冗余遍历。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct MonsterFlowRecoveryJob : IJob
    {
        public int StorageCount;
        public int Width;
        public int Height;
        public byte HasFlowField;
        public int FlowFieldDataVersion;
        public RoomGridTransformData GridTransform;

        [ReadOnly] public NativeArray<int> FineCellOfStorageIndex;
        [ReadOnly] public NativeArray<byte> WalkableCells;
        [ReadOnly] public NativeArray<int> FlowCosts;
        [ReadOnly] public NativeArray<int> FlowSourceIndices;

        public NativeArray<FlowTargetCellData> FlowCellData;
        public NativeArray<int> RecoveryCacheVersions;

        public void Execute()
        {
            int cellTotal = Width * Height;
            int maxRadius = Width > Height ? Width : Height;

            for (int storageIndex = 0; storageIndex < StorageCount; storageIndex++)
            {
                int cellIndex = FineCellOfStorageIndex[storageIndex];
                if ((uint)cellIndex >= (uint)cellTotal ||
                    FlowCellData[cellIndex].Flags != 0 ||
                    RecoveryCacheVersions[cellIndex] == FlowFieldDataVersion)
                    continue;

                if (HasFlowField != 0)
                {
                    int sx = cellIndex % Width;
                    int sy = cellIndex / Width;
                    if (TryResolveReachableFlowCell(sx, sy, maxRadius, out int rx, out int ry, out int rSource))
                    {
                        FlowCellData[cellIndex] = new FlowTargetCellData(
                            FlowTargetCellData.Recovery,
                            rSource,
                            Vector2.zero,
                            GridTransform.LocalCellCenterToWorld(rx, ry));
                    }
                }

                RecoveryCacheVersions[cellIndex] = FlowFieldDataVersion;
            }
        }

        private bool TryResolveReachableFlowCell(
            int sourceX,
            int sourceY,
            int maxRadius,
            out int resultX,
            out int resultY,
            out int sourceIndex)
        {
            for (int radius = 1; radius < maxRadius; radius++)
            {
                int minX = sourceX - radius;
                if (minX < 0) minX = 0;
                int maxX = sourceX + radius;
                if (maxX >= Width) maxX = Width - 1;
                int minY = sourceY - radius;
                if (minY < 0) minY = 0;
                int maxY = sourceY + radius;
                if (maxY >= Height) maxY = Height - 1;

                int bestDistanceSqr = int.MaxValue;
                int bestX = 0;
                int bestY = 0;
                int bestSource = -1;
                bool found = false;

                for (int y = minY; y <= maxY; y++)
                {
                    for (int x = minX; x <= maxX; x++)
                    {
                        if (x != minX && x != maxX && y != minY && y != maxY)
                            continue;

                        int idx = y * Width + x;
                        if (WalkableCells[idx] == 0 || FlowCosts[idx] == int.MaxValue)
                            continue;

                        int dx = x - sourceX;
                        int dy = y - sourceY;
                        int distanceSqr = dx * dx + dy * dy;
                        if (distanceSqr >= bestDistanceSqr)
                            continue;

                        bestDistanceSqr = distanceSqr;
                        bestX = x;
                        bestY = y;
                        bestSource = FlowSourceIndices[idx];
                        found = true;
                    }
                }

                if (found)
                {
                    resultX = bestX;
                    resultY = bestY;
                    sourceIndex = bestSource;
                    return true;
                }
            }

            resultX = 0;
            resultY = 0;
            sourceIndex = -1;
            return false;
        }
    }
}
