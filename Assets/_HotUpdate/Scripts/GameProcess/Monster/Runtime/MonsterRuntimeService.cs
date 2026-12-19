using Cysharp.Threading.Tasks;
using ProjectGame.Bootstrap;
using ProjectGame.Core.Monsters;
using ProjectGame.Core.Spatial;
using ProjectGame.HotFix.Config;
using ProjectGame.HotFix.Gameplay.Map;
using ProjectGame.HotFix.Gameplay.Network;
using ProjectGame.HotFix.Gameplay.Player;
using ProjectGame.HotFix.Gameplay.Runtime;
using System;
using System.Collections.Generic;
using System.Threading;
using Unity.Netcode;
using Unity.Profiling;
using UnityEngine;

namespace ProjectGame.HotFix.Gameplay.Monsters
{
    /// <summary>
    /// Monster会话组合根，服务初始化时固化配置和网络协议，房间边界显式创建/销毁World。
    /// 怪物生命只存在于服务器 MonsterWorld，网络层只广播活跃状态和表现数据。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class MonsterRuntimeService : MonoBehaviour,IGameRuntimeService,IMonsterNetworkReceiver
    {
        private static readonly ProfilerMarker PublishMarker =
            new("Monster.Replication.Publish");
        private static readonly ProfilerMarker CaptureMarker =
            new("Monster.Replication.Capture");
        private static readonly ProfilerMarker ApplyLocalMarker =
            new("Monster.Replication.ApplyLocal");
        private static readonly ProfilerMarker PublishGroupsMarker =
            new("Monster.Replication.PublishGroups");
        private static readonly ProfilerMarker GroupScheduleMarker =
            new("Monster.Network.GroupSchedule");
        private static readonly ProfilerMarker GroupRefreshMarker =
            new("Monster.Network.GroupSchedule.Refresh");
        private static readonly ProfilerMarker GroupDueListMarker =
            new("Monster.Network.GroupSchedule.DueList");
        private static readonly ProfilerMarker GroupCaptureMarker =
            new("Monster.Network.GroupSchedule.Capture");
        private static readonly ProfilerMarker GroupMembershipMarker =
            new("Monster.Network.GroupSchedule.Membership");
        private static readonly ProfilerMarker GroupFlushMarker =
            new("Monster.Network.GroupSchedule.Flush");
        private static readonly ProfilerMarker ReceiveApplyMarker =
            new("Monster.Replication.ReceiveApply");
        private const int GroupPoseBudgetPerTick = 32 * 1024;
        private const int GroupSnapshotBatchMaxBytes = 1024;

        public const ulong MonsterEntityIdBase = 1UL << 63;
        private static bool _hasBenchmarkBackendOverride;
        private static MonsterSimulationBackendKind _benchmarkBackendKind;
        private static BurstJobScheduleMode _benchmarkScheduleMode;

        public static void ConfigureBenchmarkBackend(
            BenchmarkBackendSelection backendSelection,
            BenchmarkBurstScheduleSelection scheduleSelection)
        {
            MonsterSimulationBackendKind? backend = backendSelection switch
            {
                BenchmarkBackendSelection.Managed => MonsterSimulationBackendKind.ManagedSoA,
                BenchmarkBackendSelection.Burst => MonsterSimulationBackendKind.ManualNativeSoABurst,
                _ => null,
            };
            BurstJobScheduleMode? schedule = scheduleSelection switch
            {
                BenchmarkBurstScheduleSelection.Auto => BurstJobScheduleMode.AutoThreshold,
                BenchmarkBurstScheduleSelection.Run => BurstJobScheduleMode.SynchronousRun,
                BenchmarkBurstScheduleSelection.Schedule => BurstJobScheduleMode.ParallelSchedule,
                _ => null,
            };
            ConfigureBenchmarkBackendCore(backend, schedule);
        }

        internal static void ConfigureBenchmarkBackendCore(
            MonsterSimulationBackendKind? backendKind,
            BurstJobScheduleMode? scheduleMode)
        {
            if (backendKind == null && scheduleMode == null)
            {
                _hasBenchmarkBackendOverride = false;
                return;
            }

            _hasBenchmarkBackendOverride = true;
            _benchmarkBackendKind = backendKind ?? MonsterSimulationBackendKind.ManualNativeSoABurst;
            _benchmarkScheduleMode = scheduleMode ?? BurstJobScheduleMode.AutoThreshold;
        }
        /// <summary>
        /// 房间World/Replica等运行时容器预留容量
        /// </summary>
        [SerializeField, Min(1)] private int _initialCapacity = 128;
        [SerializeField] private MonsterSimulationBackendKind _simulationBackendKind =
            MonsterSimulationBackendKind.ManualNativeSoABurst;
        [SerializeField] private BurstJobScheduleMode _burstScheduleMode =
            BurstJobScheduleMode.AutoThreshold;
        /// <summary>
        /// Host 本地整房间表现采样间隔。
        /// </summary>
        [SerializeField, Min(1)] private int _presentationIntervalTicks = 2;
        [SerializeField, Min(0.01f)] private float _monsterHitRadius = 0.73f;
        //网络依赖
        private GameplayNetworkRuntime _network;
        private NetworkManager _networkManager;
        //网络同步组件
        private MonsterNetworkTransport _transport;
        private MonsterPoseQuantizer _quantizer;
        private MonsterPresentationFrame _authorityWriteFrame;
        private MonsterPresentationFrame _authorityPublishedFrame;
        private readonly List<int> _duePoseGroups = new();
        private Comparison<int> _dueGroupComparison;
        private readonly GroupSnapshotSendBatch _initialSnapshotBatch = new();
        private readonly GroupSnapshotSendBatch _periodicSnapshotBatch = new();

        private sealed class GroupSnapshotSendBatch
        {
            private readonly List<MonsterGroupSnapshot> _snapshotPool = new();
            internal readonly List<int> GroupIndices = new();
            internal readonly List<MonsterGroupSnapshot> Frames = new();
            internal readonly List<byte> Intervals = new();
            internal int PayloadBytes { get; private set; }
            internal int Count => Frames.Count;

            internal bool CanFit(int length) =>
                GroupSnapshotBatchHeaderSize + PayloadBytes + length <= GroupSnapshotBatchMaxBytes;

            internal MonsterGroupSnapshot Add(
                int groupIndex, byte intervalTicks, int length)
            {
                int index = Frames.Count;
                while (_snapshotPool.Count <= index)
                    _snapshotPool.Add(new MonsterGroupSnapshot(MonsterNetworkGroupKernel.GroupCapacity));

                GroupIndices.Add(groupIndex);
                Frames.Add(_snapshotPool[index]);
                Intervals.Add(intervalTicks);
                PayloadBytes += length;
                return _snapshotPool[index];
            }

            internal void Clear()
            {
                GroupIndices.Clear();
                Frames.Clear();
                Intervals.Clear();
                PayloadBytes = 0;
            }
        }

        private const int GroupSnapshotBatchHeaderSize = 2;
        //房间生命状态
        private bool _roomActive;

        public static MonsterRuntimeService Instance { get; private set; }
        public bool IsInitialized { get; private set; }
        public bool IsRoomActive => IsInitialized && _roomActive;
        public MonsterCatalogBundle Catalogs { get; private set; }
        public MonsterRoomRuntime AuthorityRoom { get; private set; }
        public MonsterReplica Replica { get; private set; }
        public float RoomGroundY { get; private set; }
        public int AliveMonsterCount => AuthorityRoom?.World.AliveCount ?? 0;
        public int MonsterStorageCount => AuthorityRoom?.World.StorageCount ?? 0;
        public float MonsterHitRadius => AuthorityRoom?.MonsterHitRadius ?? _monsterHitRadius;

        //模块对外的事件
        public event Action<MonsterRoomBeginData> RoomBegan;
        public event Action RoomEnded;
        public event Action<MonsterSpawnBatch> SpawnBatchReceived;
        public event Action<MonsterPresentationFrame, MonsterFrameApplyResult> PresentationFrameApplied;

        public UniTask InitializeAsync(CancellationToken cancellationToken)
        {
            if ( IsInitialized) 
                return UniTask.CompletedTask;
            cancellationToken.ThrowIfCancellationRequested();

            if (_hasBenchmarkBackendOverride)
            {
                _simulationBackendKind = _benchmarkBackendKind;
                _burstScheduleMode = _benchmarkScheduleMode;
            }

            _network = GameNetworkRuntime.Gameplay;
            _dueGroupComparison = CompareDueGroups;
            _networkManager = NetworkManager.Singleton;

            Catalogs = MonsterConfigAssembler.FromConfigManager(ConfigManager.Instance, _network.Clock.TickRate);
            _transport = new MonsterNetworkTransport(_network.Transport);
            _transport.Initialize(this);
            Replica = new MonsterReplica();

            if (_networkManager.IsServer)
            {
                _authorityWriteFrame = new MonsterPresentationFrame(_initialCapacity);
                _authorityPublishedFrame = new MonsterPresentationFrame(_initialCapacity);
                _network.Clock.Subscribe(GameplayTickPhase.WorldSimulation, TickAuthoritySimulation);
                _network.Clock.Subscribe(GameplayTickPhase.MeleeCombat, ResolveAuthorityCombat);
                _network.Clock.Subscribe(GameplayTickPhase.Replication, PublishAuthorityState);
            }

            Instance = this;
            IsInitialized = true;
            return UniTask.CompletedTask;
        }

        /// <summary>
        /// Server开启房间并可靠同步量化边界与统一GroundY
        /// </summary>
        public void BeginRoom(Vector2 quantizationOrigin, Vector2 quantizationSize, float groundY,
            RoomSpatialData spatialData, Transform roomRoot,
            int expectedTotalMonsterCount = 0, uint? minimumAcceptedTick = null)
        {
            uint roomTick = minimumAcceptedTick ?? _network.Clock.EstimatedServerTick;
            var data = new MonsterRoomBeginData(quantizationOrigin, quantizationSize, groundY, roomTick);
            BeginRoomLocal(data, expectedTotalMonsterCount, spatialData, roomRoot);
            _transport.SendRoomBegin(data);
        }

        public MonsterSimulationBackendKind SimulationBackendKind => _simulationBackendKind;
        public BurstJobScheduleMode BurstScheduleMode => _burstScheduleMode;

        public void ConfigureSimulationBackend(
            MonsterSimulationBackendKind backendKind,
            BurstJobScheduleMode scheduleMode = BurstJobScheduleMode.AutoThreshold)
        {
            _simulationBackendKind = backendKind;
            _burstScheduleMode = scheduleMode;
        }

        private void BeginRoomLocal(in MonsterRoomBeginData data, int expectedTotalMonsterCount,RoomSpatialData spatialData = null, Transform roomRoot = null)
        {
            if (_roomActive) 
                EndRoomLocal();
            _quantizer = new MonsterPoseQuantizer(data.QuantizationOrigin, data.QuantizationSize);
            RoomGroundY = data.GroundY;
            Replica.BeginRoom(data.MinimumAcceptedTick);
            if (_networkManager.IsServer)
            {
                AuthorityRoom = new MonsterRoomRuntime(
                    Catalogs.Runtime, Catalogs.Attacks, _quantizer, spatialData, roomRoot,
                    _monsterHitRadius, _simulationBackendKind, _initialCapacity, _burstScheduleMode);
                _authorityWriteFrame.EnsureCapacity(expectedTotalMonsterCount);
                _authorityPublishedFrame.EnsureCapacity(expectedTotalMonsterCount);
                AuthorityRoom.BeginRoom(expectedTotalMonsterCount, data.GroundY);
            }
            _roomActive = true;
            RoomBegan?.Invoke(data);
        }

        /// <summary>
        /// Server生成新的实体，并把静态出生数据可靠发送给远端客户端
        /// </summary>
        public MonsterSpawnBatch Spawn(IReadOnlyList<MonsterSpawnPlan> plans)
        {
            MonsterSpawnBatch batch = AuthorityRoom.Spawn(plans);
            if (batch.Count > 0)
            {
                int storageCount = AuthorityRoom.World.StorageCount;
                _authorityWriteFrame.EnsureCapacity(storageCount);
                _authorityPublishedFrame.EnsureCapacity(storageCount);
                // 权威端也建立 Replica/View，供 Host 表现；命中判定只读取 MonsterWorld。
                ApplySpawnBatchLocal(batch);
                _transport.SendSpawn(batch);
            }
            return batch;
        }

        public bool IsMonsterAlive(int storageIndex) =>
            AuthorityRoom != null && AuthorityRoom.World.IsActive(storageIndex);

        public ulong GetMonsterEntityId(int storageIndex) =>
            AuthorityRoom.GetMonsterEntityId(storageIndex);

        public int ResolveMonsterStorageIndex(ulong entityId) =>
            AuthorityRoom.ResolveMonsterStorageIndex(entityId);

        public bool DamageMonster(int storageIndex, float damage)
        {
            if (AuthorityRoom == null || !AuthorityRoom.DamageMonster(storageIndex, damage, out bool killed))
                return false;

            if (killed)
                _transport.SendDespawn(AuthorityRoom.GetMonsterEntityId(storageIndex));
            return true;
        }

        public bool TryGetMonsterPosition(int storageIndex, out Vector3 position)
        {
            if (AuthorityRoom != null && AuthorityRoom.World.TryGetPosition(storageIndex, out Vector2 flat))
            {
                position = new Vector3(flat.x, RoomGroundY, flat.y);
                return true;
            }
            position = default;
            return false;
        }

        public int QueryMonsterCircleCandidates(
            Vector2 center,
            float radius,
            int[] results)
        {
            if (AuthorityRoom == null)
                return 0;

            return AuthorityRoom.QueryMonsterCircleCandidates(center, radius, results);
        }

        public bool TryGetMonsterHealthRatio(int storageIndex, out float ratio)
        {
            if (AuthorityRoom == null || !AuthorityRoom.World.IsActive(storageIndex))
            {
                ratio = 0f;
                return false;
            }
            ushort configIndex = AuthorityRoom.World.Meta[storageIndex].ConfigIndex;
            ratio = AuthorityRoom.World.GetHealthRatio(storageIndex, Catalogs.Runtime.Get(configIndex).MaxHealth);
            return true;
        }

        public bool SlowMonster(int storageIndex, float speedMultiplier, float duration, uint currentTick)
        {
            uint durationTicks = (uint)Mathf.Max(1, Mathf.CeilToInt(duration / _network.Clock.TickDeltaTime));
            return AuthorityRoom != null && AuthorityRoom.World.ApplySlow(
                storageIndex, speedMultiplier, currentTick, currentTick + durationTicks);
        }

        public bool StunMonster(int storageIndex, float duration, uint currentTick)
        {
            uint durationTicks = (uint)Mathf.Max(1, Mathf.CeilToInt(duration / _network.Clock.TickDeltaTime));
            return AuthorityRoom != null && AuthorityRoom.World.ApplyStun(
                storageIndex, currentTick, currentTick + durationTicks);
        }

        public bool PushMonster(int storageIndex, Vector2 offset) =>
            AuthorityRoom != null && AuthorityRoom.PushMonster(storageIndex, offset);
        /// <summary>
        /// Monster 权威模拟；在玩家完成本 Tick 后、弹丸碰撞前推进。
        /// </summary>
        private void TickAuthoritySimulation(uint tick)
        {
            if (!_roomActive) 
                return;
            PlayerManager players = PlayerManager.Instance;
            if (players == null || !players.IsInitialized) 
                return;
            AuthorityRoom.Tick(players, tick, _network.Clock.TickDeltaTime);
        }

        private void ResolveAuthorityCombat(uint tick)
        {
            if (!_roomActive)
                return;

            AuthorityRoom.ResolveCombat();
        }

        /// <summary>
        /// 战斗结算完成后推进 Host 本地表现和远端群组调度。
        /// </summary>
        private void PublishAuthorityState(uint tick)
        {
            if (!_roomActive)
                return;

            using var publishScope = PublishMarker.Auto();
            AuthorityRoom.CompactDead();
            bool captureLocal = tick % (uint)_presentationIntervalTicks == 0;
            bool publishRemote = _network.HasRemoteClients;
            if (captureLocal || publishRemote)
                AuthorityRoom.PackPresentationStates();

            if (captureLocal)
            {
                using (CaptureMarker.Auto())
                    AuthorityRoom.CaptureFrame(tick, _authorityWriteFrame);
                MonsterPresentationFrame publishedFrame = _authorityWriteFrame;
                _authorityWriteFrame = _authorityPublishedFrame;
                _authorityPublishedFrame = publishedFrame;
                using (ApplyLocalMarker.Auto())
                    ApplyPresentationFrameLocal(_authorityPublishedFrame);
            }

            if (publishRemote)
                PublishRemoteGroups(tick, _network.RemoteClientIds);
        }

        /// <summary>
        /// 全队共享群组发布计划。过期组优先，同一到期 Tick 优先发内层。
        /// </summary>
        private void PublishRemoteGroups(uint tick, IReadOnlyList<ulong> clients)
        {
            using var publishGroupsScope = PublishGroupsMarker.Auto();
            MonsterNetworkGroupKernel groups = AuthorityRoom.NetworkGroups;
            using (GroupRefreshMarker.Auto())
                AuthorityRoom.RefreshNetworkGroups(tick);
            using (GroupScheduleMarker.Auto())
            {
                _duePoseGroups.Clear();
                using (GroupDueListMarker.Auto())
                {
                    for (int groupIndex = 0; groupIndex < groups.GroupCount; groupIndex++)
                    {
                        int memberCount = groups.GetMemberCount(groupIndex);
                        if (memberCount == 0)
                        {
                            uint publishedRevision = groups.GetPublishedMembershipRevision(groupIndex);
                            uint membershipRevision = groups.GetMembershipRevision(groupIndex);
                            if (publishedRevision != 0 && publishedRevision != membershipRevision)
                            {
                                using (GroupMembershipMarker.Auto())
                                {
                                    _transport.SendGroupMembership(
                                        clients,
                                        groups.GetGroupId(groupIndex),
                                        membershipRevision,
                                        AuthorityRoom.GetGroupMemberEntityIds(groupIndex));
                                }
                                groups.MarkMembershipPublished(groupIndex);
                            }

                            continue;
                        }

                        if (groups.IsDue(groupIndex, tick))
                            _duePoseGroups.Add(groupIndex);
                    }

                    _duePoseGroups.Sort(_dueGroupComparison);
                }
            }

            int remainingBytes = GroupPoseBudgetPerTick;
            _initialSnapshotBatch.Clear();
            _periodicSnapshotBatch.Clear();
            for (int dueIndex = 0; dueIndex < _duePoseGroups.Count; dueIndex++)
            {
                int groupIndex = _duePoseGroups[dueIndex];
                int memberCount = groups.GetMemberCount(groupIndex);
                byte intervalTicks = groups.GetIntervalTicks(groupIndex);
                int length = MonsterNetworkCodec.GetGroupSnapshotByteCount(memberCount);
                if (length > remainingBytes)
                    break;

                bool membershipChanged = groups.IsMembershipChanged(groupIndex);
                GroupSnapshotSendBatch batch = membershipChanged ? _initialSnapshotBatch : _periodicSnapshotBatch;
                if (batch.Count != 0 && !batch.CanFit(length))
                    FlushGroupSnapshotBatch(clients, batch, membershipChanged, tick);

                MonsterGroupSnapshot frame = batch.Add(groupIndex, intervalTicks, length);
                using (GroupCaptureMarker.Auto())
                    AuthorityRoom.CaptureGroupFrame(groupIndex, tick, frame);
                if (membershipChanged)
                {
                    using (GroupMembershipMarker.Auto())
                    {
                        _transport.SendGroupMembership(
                            clients,
                            groups.GetGroupId(groupIndex),
                            groups.GetMembershipRevision(groupIndex),
                            AuthorityRoom.GetGroupMemberEntityIds(groupIndex));
                    }
                }

                remainingBytes -= length;
            }

            using (GroupFlushMarker.Auto())
            {
                FlushGroupSnapshotBatch(clients, _initialSnapshotBatch, true, tick);
                FlushGroupSnapshotBatch(clients, _periodicSnapshotBatch, false, tick);
            }
        }

        private void FlushGroupSnapshotBatch(
            IReadOnlyList<ulong> clients,
            GroupSnapshotSendBatch batch,
            bool isInitialSnapshot,
            uint tick)
        {
            if (batch.Count == 0)
                return;

            _transport.SendGroupSnapshotBatch(clients, batch.Frames, batch.Intervals, isInitialSnapshot);
            for (int i = 0; i < batch.Count; i++)
                AuthorityRoom.NetworkGroups.MarkPublished(batch.GroupIndices[i], tick);

            batch.Clear();
        }

        private int CompareDueGroups(int left, int right) =>
            AuthorityRoom.NetworkGroups.CompareDueGroups(left, right);
        public void ReceiveGroupMembership(ref FastBufferReader reader)
        {
            if (!_roomActive)
                return;

            int count = MonsterNetworkCodec.ReadGroupMembershipHeader(ref reader, out uint groupId, out uint revision);
            Span<ulong> entityIds = Replica.BeginGroupMembershipWrite(groupId, count, out int offset);
            MonsterNetworkCodec.ReadGroupMembershipEntityIds(ref reader, entityIds);
            Replica.CommitGroupMembership(groupId, offset, count, revision);
        }

        public void ReceiveGroupSnapshot(MonsterGroupSnapshot frame, byte intervalTicks)
        {
            if (!_roomActive)
                return;

            float duration = intervalTicks * _network.Clock.TickDeltaTime;
            Replica.ApplyGroupSnapshot(frame, _quantizer, Time.unscaledTime, duration);
        }

        public void ReceiveRoomBegin(MonsterRoomBeginData data) =>
            BeginRoomLocal(data, 0);

        public void ReceiveSpawnBatch(MonsterSpawnBatch batch)
        {
            if (!_roomActive)
                return;
            ApplySpawnBatchLocal(batch);
        }

        public void ReceiveDespawn(ulong entityId)
        {
            if (!_roomActive)
                return;

            Replica.Despawn(entityId);
        }

        public void ReceiveRoomEnd() => EndRoomLocal();

        private void ApplySpawnBatchLocal(MonsterSpawnBatch batch)
        {
            Replica.ApplySpawnBatch(batch, _quantizer);
            SpawnBatchReceived?.Invoke(batch);
        }

        private void ApplyPresentationFrameLocal(MonsterPresentationFrame frame)
        {
            using var applyScope = ReceiveApplyMarker.Auto();
            MonsterFrameApplyResult result = Replica.Apply(frame, _quantizer);
            PresentationFrameApplied?.Invoke(frame, result);
        }

        public void EndRoom()
        {
            if (!_roomActive) return;
            if (_networkManager.IsServer)
                _transport.SendRoomEnd();
            EndRoomLocal();
        }

        private void EndRoomLocal()
        {
            if (!_roomActive)
                return;
            AuthorityRoom?.EndRoom();
            AuthorityRoom = null;
            _duePoseGroups.Clear();
            Replica.BeginRoom(0);
            _quantizer = null;
            RoomGroundY = 0f;
            _roomActive = false;
            RoomEnded?.Invoke();
        }

        public UniTask ShutdownAsync(CancellationToken cancellationToken)
        {
            if (!IsInitialized) return UniTask.CompletedTask;
            EndRoom();
            _network.Clock.Unsubscribe(GameplayTickPhase.WorldSimulation, TickAuthoritySimulation);
            _network.Clock.Unsubscribe(GameplayTickPhase.MeleeCombat, ResolveAuthorityCombat);
            _network.Clock.Unsubscribe(GameplayTickPhase.Replication, PublishAuthorityState);
            _transport.Shutdown();
            _transport = null;
            _authorityWriteFrame = null;
            _authorityPublishedFrame = null;
            _initialSnapshotBatch.Clear();
            _periodicSnapshotBatch.Clear();
            Replica = null;
            Catalogs = null;
            _network = null;
            _networkManager = null;
            SpawnBatchReceived = null;
            PresentationFrameApplied = null;
            RoomBegan = null;
            RoomEnded = null;
            if (Instance == this) Instance = null;
            IsInitialized = false;
            return UniTask.CompletedTask;
        }

        private void OnDestroy() => ShutdownAsync(CancellationToken.None).Forget();
    }
}
