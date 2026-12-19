using System;
using ProjectGame.Core.Monsters;
using ProjectGame.Core.Navigation;
using ProjectGame.HotFix.Gameplay.Map;
using ProjectGame.HotFix.Gameplay.Navigation;
using UnityEngine;

namespace ProjectGame.HotFix.Gameplay.Monsters
{
    /// <summary>
    /// 怪物模拟的执行后端。策略只负责计算及自身原生缓冲释放，不拥有网络、表现或房间生命周期。
    /// </summary>
    public interface IMonsterSimulationBackend : IDisposable
    {
        bool HasFlowField { get; }
        int TopologyRebuildCount { get; }
        int SourceRebuildCount { get; }
        int CostRebuildCount { get; }
        uint LastRebuildTick { get; }

        MonsterSimulationTickOutput Tick(in MonsterSimulationTickInput input);

        bool TryGetFlowFieldDebugCell(int x, int y, out FlowFieldCellDebugData cell);

        bool TryGetTopologyReferenceFlowFieldDebugCell(
            int x,
            int y,
            out FlowFieldCellDebugData cell);

        bool IsFlowProgressCorrectionCell(int x, int y);
        Vector2 GetRawSeparation(int storageIndex);
        void EnsureCapacity(int capacity);
        void BeginRoom(float groundY);
    }

    /// <summary>
    /// 房间级固定的模拟执行模式。
    /// </summary>
    public enum MonsterSimulationBackendKind : byte
    {
        ManagedSoA = 0,
        ManualNativeSoABurst = 1,
        EntitiesEcs = 2,
    }

    /// <summary>
    /// 创建房间使用的模拟策略。后续后端在这里接入，房间编排不需要变化。
    /// </summary>
    public static class MonsterSimulationBackendFactory
    {
        public static IMonsterSimulationBackend Create(
            MonsterSimulationBackendKind kind,
            MonsterRuntimeCatalog configs,
            RuntimeNavigationGrid navigationGrid,
            Transform roomRoot,
            BurstJobScheduleMode scheduleMode = BurstJobScheduleMode.AutoThreshold)
        {
            return kind switch
            {
                MonsterSimulationBackendKind.ManagedSoA =>
                    new MonsterSimulation(configs, navigationGrid, roomRoot),
                MonsterSimulationBackendKind.ManualNativeSoABurst =>
                    new MonsterNativeSoABurstBackend(configs, navigationGrid, roomRoot, scheduleMode),
                _ => throw new NotSupportedException(
                    $"Monster 模拟后端尚未接入：{kind}。当前可用后端为 ManagedSoA 与 ManualNativeSoABurst。"),
            };
        }
    }
}
