using System;
using ProjectGame.Core.BloodParticles;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace ProjectGame.HotFix.Gameplay.Player.ControlTests
{
    public readonly struct BloodParticleHandle
    {
        public readonly int Slot;
        public readonly uint Generation;

        internal BloodParticleHandle(int slot, uint generation)
        {
            Slot = slot;
            Generation = generation;
        }
    }

    public readonly struct BloodParticleInput
    {
        public readonly float3 PlayerPosition;
        public readonly float3 PlayerVelocity;
        public readonly float3 Forward;
        public readonly bool ChargeSword;
        public readonly bool LaunchSword;

        public BloodParticleInput(float3 position, float3 velocity, float3 forward,
            bool chargeSword = false, bool launchSword = false)
        {
            PlayerPosition = position;
            PlayerVelocity = velocity;
            Forward = forward;
            ChargeSword = chargeSword;
            LaunchSword = launchSword;
        }
    }

    public sealed partial class BloodParticleWorld : IDisposable
    {
        private static readonly ProfilerMarker StepMarker = new("BloodParticle.Step");
        private static readonly ProfilerMarker PrepareAndScheduleMarker = new("BloodParticle.PrepareAndSchedule");
        private static readonly ProfilerMarker CompleteMarker = new("BloodParticle.Complete");
        private static readonly ProfilerMarker ResolveMarker = new("BloodParticle.Resolve");
        public const float FixedDeltaTime = 1f / 60f;
        private const float SplashGravity = 9.81f;
        private const float ShatteredGravity = 20f;
        private const float OrbitLifetime = 40f;
        private const float CaptureTimeout = 4.6f;
        private const float SwordSizeRetentionPerTick = 0.9992f;
        private static readonly float3 Up = new(0f, 1f, 0f);

        // Rows move on removal. Only Slot + Generation identifies a particle across ticks.
        private NativeArray<int> _slotByRow;
        private readonly int[] _rowBySlot;
        private readonly uint[] _generationBySlot;
        private readonly int[] _freeSlots;
        private int _freeCount;
 
        private NativeArray<float3> _position;
        private NativeArray<float3> _previousPosition;
        private NativeArray<float3> _velocity;
        private NativeArray<float> _size;
        private NativeArray<float> _sizeDecayPerSecond;
        private NativeArray<float> _remaining;
        private NativeArray<BloodParticleState> _state;
        private NativeArray<int> _swordPoint;
        private readonly float _groundHeight;
        private readonly float _captureRadiusSquared;
        private int _tick;
        private readonly bool _runJobsSynchronously;
        private readonly bool _useResolveScan;
        // World 持有待回收行号的存储，每个 Tick 交给扫描 Job 重写有效部分。
        private NativeArray<int> _expiredRows;
        // 存放一份汇总结果：归位总数和过期总数，由 Job 写入、World 读取。
        private NativeReference<BloodParticleResolveSummary> _resolveSummary;

        public int Count { get; private set; }
        public int Capacity => _slotByRow.Length;
        public int FreeCount => _freeCount;
        public int DroppedSpawns { get; private set; }

        public BloodParticleWorld(int capacity, float groundHeight, float captureRadius, bool runJobsSynchronously = true,
            bool useResolveScan = true)
        {
            _runJobsSynchronously = runJobsSynchronously;
            _useResolveScan = useResolveScan;
            _groundHeight = groundHeight;
            _captureRadiusSquared = captureRadius * captureRadius;
            _slotByRow = new NativeArray<int>(capacity, Allocator.Persistent);
            _rowBySlot = new int[capacity];
            _generationBySlot = new uint[capacity];
            _freeSlots = new int[capacity];
            //persistent分配长时间的非托管内存，直到手动释放。用于需要在多个帧中保持数据的情况
            _position = new NativeArray<float3>(capacity, Allocator.Persistent);
            _previousPosition = new NativeArray<float3>(capacity, Allocator.Persistent);
            _velocity = new NativeArray<float3>(capacity, Allocator.Persistent);
            _size = new NativeArray<float>(capacity, Allocator.Persistent);
            _sizeDecayPerSecond = new NativeArray<float>(capacity, Allocator.Persistent);
            _remaining = new NativeArray<float>(capacity, Allocator.Persistent);
            _state = new NativeArray<BloodParticleState>(capacity, Allocator.Persistent);
            _swordPoint = new NativeArray<int>(capacity, Allocator.Persistent);
            _swordPoints = new NativeArray<float3>(SwordPoints, Allocator.Persistent);
            _swordSettled = new NativeArray<byte>(capacity, Allocator.Persistent);
            // 输出存储只在创建 World 时分配，之后每个 Tick 复用，并在 Dispose 中释放。
            _expiredRows = new NativeArray<int>(capacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _resolveSummary = new NativeReference<BloodParticleResolveSummary>(Allocator.Persistent);
            Array.Fill(_rowBySlot, -1);
            Array.Fill(_generationBySlot, 1u);
            Reset();
        }

        public void Dispose()
        {
            _slotByRow.Dispose();
            _position.Dispose();
            _previousPosition.Dispose();
            _velocity.Dispose();
            _size.Dispose();
            _sizeDecayPerSecond.Dispose();
            _remaining.Dispose();
            _state.Dispose();
            _swordPoint.Dispose();
            _swordPoints.Dispose();
            _swordSettled.Dispose();
            _expiredRows.Dispose();
            _resolveSummary.Dispose();
        }

        public bool TryGetRow(BloodParticleHandle handle, out int row)
        {
            row = -1;
            if ((uint)handle.Slot >= (uint)Capacity ||
                _generationBySlot[handle.Slot] != handle.Generation)
                return false;

            row = _rowBySlot[handle.Slot];
            return row >= 0;
        }

        public BloodParticleHandle HandleAt(int row)
        {
            int slot = _slotByRow[row];
            return new BloodParticleHandle(slot, _generationBySlot[slot]);
        }

        public float3 PositionAt(int row) => _position[row];
        public float3 PreviousPositionAt(int row) => _previousPosition[row];
        public float3 VelocityAt(int row) => _velocity[row];
        public BloodParticleState StateAt(int row) => _state[row];
        public float SizeAt(int row) => _size[row];

        public int CountInState(BloodParticleState state)
        {
            int count = 0;
            for (int row = 0; row < Count; row++)
                if (_state[row] == state)
                    count++;
            return count;
        }

        public void Reset()
        {
            while (Count > 0)
                RecycleAt(Count - 1);

            for (int i = 0; i < Capacity; i++)
                _freeSlots[i] = Capacity - 1 - i;
            _freeCount = Capacity;
            DroppedSpawns = 0;
            _tick = 0;
            SwordPhase = BloodSwordPhase.None;
            SwordParticleCount = 0;
            SwordLooseParticleCount = 0;
            SwordChargeStage = 0;
            SwordLaunchQueued = false;
        }

        public void Emit(float3 point, float3 normal, int count, uint seed)
        {
            var random = new Unity.Mathematics.Random(seed == 0u ? 1u : seed);
            int spawnCount = math.min(count, _freeCount);
            DroppedSpawns += count - spawnCount;
            for (int i = 0; i < spawnCount; i++)
            {
                float3 scatter = random.NextFloat3Direction();
                float3 direction = math.normalizesafe(normal * 1.5f + scatter + Up * 0.48f, Up);
                int slot = _freeSlots[--_freeCount];
                int row = Count++;
                _rowBySlot[slot] = row;
                _slotByRow[row] = slot;
                _position[row] = _previousPosition[row] = point + direction * 0.07f;
                _velocity[row] = direction * random.NextFloat(2.5f, 7.5f);
                _size[row] = random.NextFloat(0.13f, 0.27f);
                SetLifetime(row, random.NextFloat(2.5f, 3.5f));
                _state[row] = BloodParticleState.Splash;
                _swordPoint[row] = -1;
            }
        }

        internal struct StepTimings
        {
            public long PrepareTicks;
            public long ExecuteOrScheduleTicks;
            public long CompleteTicks;
            public long ResolveTicks;
        }

        // 仅基准测试开启；普通沙盒不读取计时器。所有阶段都是主线程观察到的时间区间。
        internal bool MeasureStepTimings { get; set; }
        internal StepTimings LastStepTimings { get; private set; }

        public void Step(in BloodParticleInput input)
        {
            using var stepScope = StepMarker.Auto();
            bool measure = MeasureStepTimings;
            long phaseStart = measure ? Stopwatch.GetTimestamp() : 0;
            long prepareTicks = 0, executeOrScheduleTicks = 0;
            JobHandle lifetimeHandle = default;
            using (PrepareAndScheduleMarker.Auto())
            {
                UpdateSwordPose(input);
                float time = _tick++ * FixedDeltaTime;
                var ballisticJob = new BloodParticleBallisticJob
                {
                    DeltaTime = FixedDeltaTime,
                    GroundHeight = _groundHeight,
                    SplashGravity = SplashGravity,
                    ShatteredGravity = ShatteredGravity,
                    State = _state,
                    Size = _size,
                    Position = _position,
                    Velocity = _velocity,
                    PreviousPosition = _previousPosition
                };
                JobHandle ballisticHandle = default;
                if (measure)
                {
                    long now = Stopwatch.GetTimestamp();
                    prepareTicks += now - phaseStart;
                    phaseStart = now;
                }
                if (_runJobsSynchronously)
                    ballisticJob.Run(Count);
                else
                    ballisticHandle = ballisticJob.Schedule(Count, 64);
                if (measure)
                {
                    long now = Stopwatch.GetTimestamp();
                    executeOrScheduleTicks += now - phaseStart;
                    phaseStart = now;
                }

                var orbitJob = new BloodParticleOrbitJob
                {
                    DeltaTime = FixedDeltaTime,
                    SimulationTime = time,
                    OrbitLifetime = OrbitLifetime,
                    PlayerPosition = input.PlayerPosition,
                    PlayerVelocity = input.PlayerVelocity,
                    ChargeStage = input.ChargeSword && SwordPhase != BloodSwordPhase.Flying
                        ? math.max(1, SwordChargeStage) : 0,
                    SlotByRow = _slotByRow,
                    Size = _size,
                    State = _state,
                    Position = _position,
                    Velocity = _velocity,
                    Remaining = _remaining,
                    SizeDecayPerSecond = _sizeDecayPerSecond
                };
                //传入ballisticHandle表示orbitJob依赖ballisticJob的结果，必须等ballisticJob完成后才能执行orbitJob
                //等效在上方放一个ballisticHandle.Complete()，但这样会阻塞主线程，降低性能
                //传入schedule类似可以让两个job并行执行，等到orbitJob需要ballisticJob的结果时才会等待
                JobHandle orbitHandle = default;
                if (measure)
                {
                    long now = Stopwatch.GetTimestamp();
                    prepareTicks += now - phaseStart;
                    phaseStart = now;
                }
                if (_runJobsSynchronously)
                    orbitJob.Run(Count);
                else
                    orbitHandle = orbitJob.Schedule(Count, 64, ballisticHandle);
                if (measure)
                {
                    long now = Stopwatch.GetTimestamp();
                    executeOrScheduleTicks += now - phaseStart;
                    phaseStart = now;
                }

                var swordJob = new BloodParticleSwordJob
                {
                    DeltaTime = FixedDeltaTime,
                    Origin = _swordOrigin,
                    Forward = _swordForward,
                    FormationVelocity = _swordVelocity,
                    Scale = _swordScale,
                    Swirl = _swordSwirl,
                    SwirlSpeed = SwordSwirlSpeed,
                    Length = SwordLength,
                    ChargeStage = SwordChargeStage,
                    IsFlying = SwordPhase == BloodSwordPhase.Flying,
                    State = _state,
                    SlotByRow = _slotByRow,
                    PointByRow = _swordPoint,
                    ShapePoints = _swordPoints,
                    Position = _position,
                    Velocity = _velocity,
                    Settled = _swordSettled
                };
                JobHandle swordHandle = default;
                if (measure)
                {
                    long now = Stopwatch.GetTimestamp();
                    prepareTicks += now - phaseStart;
                    phaseStart = now;
                }
                if (_runJobsSynchronously)
                    swordJob.Run(Count);
                else
                    swordHandle = swordJob.Schedule(Count, 64, orbitHandle);
                if (measure)
                {
                    long now = Stopwatch.GetTimestamp();
                    executeOrScheduleTicks += now - phaseStart;
                    phaseStart = now;
                }

                var captureJob = new BloodParticleCaptureJob
                {
                    PlayerPosition = input.PlayerPosition,
                    CaptureRadiusSquared = _captureRadiusSquared,
                    CaptureLifetime = CaptureTimeout,
                    PreviousPosition = _previousPosition,
                    Position = _position,
                    Size = _size,
                    State = _state,
                    Remaining = _remaining,
                    SizeDecayPerSecond = _sizeDecayPerSecond
                };
                JobHandle captureHandle = default;
                if (measure)
                {
                    long now = Stopwatch.GetTimestamp();
                    prepareTicks += now - phaseStart;
                    phaseStart = now;
                }
                if (_runJobsSynchronously)
                    captureJob.Run(Count);
                else
                    captureHandle = captureJob.Schedule(Count, 64, swordHandle);
                if (measure)
                {
                    long now = Stopwatch.GetTimestamp();
                    executeOrScheduleTicks += now - phaseStart;
                    phaseStart = now;
                }
                //所有粒子运动计算完毕后再开始算生命周期
                var lifetimeJob = new BloodParticleLifetimeJob
                {
                    //复制本 Tick 的数值参数到 Job 中。
                    DeltaTime = FixedDeltaTime,
                    SwordSizeRetentionPerTick = SwordSizeRetentionPerTick,
                    //传递NativeArray地址到job
                    State = _state,
                    SizeDecayPerSecond = _sizeDecayPerSecond,
                    Remaining = _remaining,
                    Size = _size
                };
                //只调度[0, Count)的有效粒子；64是初始批次大小，不是线程数。
                if (measure)
                {
                    long now = Stopwatch.GetTimestamp();
                    prepareTicks += now - phaseStart;
                    phaseStart = now;
                }
                if (_runJobsSynchronously)
                    lifetimeJob.Run(Count);
                else
                    lifetimeHandle = lifetimeJob.Schedule(Count, 64, captureHandle);
                if (measure)
                {
                    long now = Stopwatch.GetTimestamp();
                    executeOrScheduleTicks += now - phaseStart;
                    phaseStart = now;
                }
            }

            long completeStart = measure ? Stopwatch.GetTimestamp() : 0;
            if (measure)
                prepareTicks += completeStart - phaseStart;
            using (CompleteMarker.Auto())
                lifetimeHandle.Complete();

            long resolveStart = measure ? Stopwatch.GetTimestamp() : 0;
            using var resolveScope = ResolveMarker.Auto();
            int settled;
            //寿命和尺寸衰减计算完之后，回收寿命为0的粒子
            if (_useResolveScan)
            {
                new BloodParticleResolveScanJob
                {
                    Count = Count,
                    Settled = _swordSettled,
                    State = _state,
                    Remaining = _remaining,
                    // 复制容器本身，让 Job 写入 World 持有的同一块结果内存。
                    ExpiredRows = _expiredRows,
                    Summary = _resolveSummary
                }.Run();
                // Run 同步完成扫描后，立即读取归位总数和过期总数。
                // Value 取出的是结果结构体的副本；后面修改 summary 不会改动共享结果。
                BloodParticleResolveSummary summary = _resolveSummary.Value;
                settled = summary.SettledCount;
                // 扫描结果按行号升序排列，倒序回收可避免搬行后影响尚未处理的行号。
                for (int i = summary.ExpiredCount - 1; i >= 0; i--)
                    RecycleAt(_expiredRows[i]);
            }
            else
            {
                // 保留原来的热更扫描，用于在同一个 Player 中对照正确性和性能。
                settled = 0;
                for (int row = 0; row < Count; row++)
                    settled += _swordSettled[row];
                for (int row = Count - 1; row >= 0; row--)
                    if (_state[row] != BloodParticleState.Sword && _remaining[row] <= 0f)
                        RecycleAt(row);
            }

            if (SwordPhase == BloodSwordPhase.Forming &&
                (settled * 10 >= (SwordParticleCount - SwordLooseParticleCount) * 9 ||
                    _swordTicks >= FormTimeoutTicks))
                SwordPhase = BloodSwordPhase.Ready;
            if (measure)
                LastStepTimings = new StepTimings
                {
                    PrepareTicks = prepareTicks,
                    ExecuteOrScheduleTicks = executeOrScheduleTicks,
                    CompleteTicks = resolveStart - completeStart,
                    ResolveTicks = Stopwatch.GetTimestamp() - resolveStart
                };
        }

        private void SetLifetime(int row, float lifetime)
        {
            _remaining[row] = lifetime;
            _sizeDecayPerSecond[row] = _size[row] / lifetime;
        }

        private void RecycleAt(int row)
        {
            int slot = _slotByRow[row];
            int last = --Count;
            if (row != last)
            {
                _position[row] = _position[last];
                _previousPosition[row] = _previousPosition[last];
                _velocity[row] = _velocity[last];
                _size[row] = _size[last];
                _sizeDecayPerSecond[row] = _sizeDecayPerSecond[last];
                _remaining[row] = _remaining[last];
                _state[row] = _state[last];
                _swordPoint[row] = _swordPoint[last];
                int movedSlot = _slotByRow[last];
                _slotByRow[row] = movedSlot;
                _rowBySlot[movedSlot] = row;
            }

            _rowBySlot[slot] = -1;
            _generationBySlot[slot]++;
            if (_generationBySlot[slot] == 0u)
                _generationBySlot[slot] = 1u;
            _freeSlots[_freeCount++] = slot;
        }
    }
}
