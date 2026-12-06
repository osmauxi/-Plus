using System;
using Cysharp.Threading.Tasks;
using ProjectGame.Core.BloodParticles;
using Unity.Mathematics;
using UnityEngine;

namespace ProjectGame.HotFix.Gameplay.Player.ControlTests
{
    /// <summary>Fixed inputs shared by the sandbox and future simulation backend comparisons.</summary>
    public sealed class BloodParticleReplay
    {
        public const uint Seed = 0x0B100D01u;
        public const int EndTick = 450;
        private const int FormTick = 108;
        private const int LaunchTick = 310;
        private const float TargetPlaneZ = 10f;
        private const float TargetLeftEdge = 0.20f;
        private const float BackstopZ = 28f;
        private static readonly float3 Forward = new(0f, 0f, 1f);

        public int Tick { get; private set; }
        public int PeakCapturing { get; private set; }
        public int PeakOrbiting { get; private set; }
        public int PeakSword { get; private set; }
        public int PeakChargeStage { get; private set; }
        public int PeakShattered { get; private set; }
        public int ImpactTick { get; private set; } = -1;
        public int SurvivorsAfterFirstImpact { get; private set; }
        public int TotalImpacts { get; private set; }
        public uint Checksum { get; private set; } = 2166136261u;
        public bool IsComplete => Tick == EndTick;

        // Called by the hot-update entry after Bootstrap has loaded the DLLs.
        public static bool RunPlayerValidationIfRequested()
        {
            string[] arguments = Environment.GetCommandLineArgs();
            bool replay = Array.IndexOf(arguments, "-bloodParticleReplay") >= 0;
            bool bootstrapOnly = Array.IndexOf(arguments, "-bloodParticleBootstrapOnly") >= 0;
            bool benchmark = Array.IndexOf(arguments, "-bloodParticleBenchmark") >= 0;
            if (!replay && !bootstrapOnly && !benchmark)
                return false;

            RunPlayerValidationAsync(bootstrapOnly, benchmark,
                Array.IndexOf(arguments, "-bloodParticleWaitBeforeExit") >= 0).Forget();
            return true;
        }

        private static async UniTask RunPlayerValidationAsync(bool bootstrapOnly, bool benchmark, bool waitBeforeExit)
        {
            int exitCode = 0;
            try
            {
                if (benchmark)
                    await BloodParticlePlayerBenchmark.RunAsync();
                else
                    Debug.Log(bootstrapOnly
                        ? "[BloodParticleValidation] Bootstrap-only control: no World created, no particle Job scheduled."
                        : "[BloodParticleValidation] PASS " + Validate());
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                exitCode = 1;
            }

            // Diagnostic control: allow the PlayerLoop to advance after Bootstrap releases DLL bundles.
            if (waitBeforeExit)
                await UniTask.DelayFrame(32, PlayerLoopTiming.LastPostLateUpdate);
            Debug.Log($"[BloodParticleValidation] Exit: bootstrapOnly={bootstrapOnly} waited={waitBeforeExit} frame={Time.frameCount}");
            Application.Quit(exitCode);
        }

        // Functional validation only: replay hashing and checks are included, so do not time this as simulation.
        public static string Validate(bool runJobsSynchronously = true, bool useResolveScan = true)
        {
            using var world = new BloodParticleWorld(4096, 0f, 6.5f, runJobsSynchronously, useResolveScan);
            uint firstChecksum = 0;
            string report = $"unity={Application.unityVersion} platform={Application.platform} editor={Application.isEditor}";
            for (int run = 0; run < 2; run++)
            {
                world.Reset();
                var replay = new BloodParticleReplay();
                int readyTick = -1;
                while (!replay.IsComplete)
                {
                    replay.Step(world);
                    if (readyTick < 0 && world.SwordPhase == BloodSwordPhase.Ready)
                        readyTick = replay.Tick - 1;

                    for (int row = 0; row < world.Count; row++)
                        if (!math.all(math.isfinite(world.PositionAt(row))) ||
                            !math.all(math.isfinite(world.VelocityAt(row))) ||
                            !math.isfinite(world.SizeAt(row)))
                            throw new InvalidOperationException($"Blood replay produced a non-finite value at tick {replay.Tick - 1}, row {row}.");
                }

                if (replay.PeakCapturing != 54 || replay.PeakOrbiting != 54 ||
                    replay.PeakSword != 162 || replay.PeakChargeStage != 3 || replay.PeakShattered != 162 ||
                    readyTick < FormTick || readyTick >= LaunchTick || replay.ImpactTick != 312 ||
                    replay.SurvivorsAfterFirstImpact != 153 || replay.TotalImpacts != 162 ||
                    world.Count != 0 || world.FreeCount != world.Capacity || world.DroppedSpawns != 0)
                    throw new InvalidOperationException(
                        $"Blood replay behavior changed: capturing={replay.PeakCapturing} orbiting={replay.PeakOrbiting} " +
                        $"sword={replay.PeakSword} stage={replay.PeakChargeStage} shattered={replay.PeakShattered} ready={readyTick} " +
                        $"impact={replay.ImpactTick} survivors={replay.SurvivorsAfterFirstImpact} hits={replay.TotalImpacts} " +
                        $"left={world.Count} free={world.FreeCount} dropped={world.DroppedSpawns}.");

                if (run == 0)
                    firstChecksum = replay.Checksum;
                else if (replay.Checksum != firstChecksum)
                    throw new InvalidOperationException($"Blood replay repeated differently: {firstChecksum:X8} / {replay.Checksum:X8}.");

                report += $" run={run + 1} ticks={replay.Tick} hash={replay.Checksum:X8} ready={readyTick} " +
                    $"stage={replay.PeakChargeStage} sword={replay.PeakSword} impact={replay.ImpactTick} " +
                    $"survivors={replay.SurvivorsAfterFirstImpact} hits={replay.TotalImpacts} left={world.Count} free={world.FreeCount}";
            }
            return report;
        }

        public static BloodParticleInput InputAt(int tick) => new(default, default, Forward,
            tick >= FormTick && tick < LaunchTick, tick == LaunchTick);

        public static bool TryGetEmission(int tick, out float3 point, out float3 normal, out int count, out uint seed)
        {
            normal = -Forward;
            count = 54;
            switch (tick)
            {
                case 0:
                    point = new float3(0f, 1.4f, 2.8f);
                    seed = Seed;
                    return true;
                case 132:
                    point = new float3(0.6f, 1.6f, 3.4f);
                    seed = Seed + 1;
                    return true;
                case 180:
                    point = new float3(-0.65f, 1.5f, 3.2f);
                    seed = Seed + 2;
                    return true;
                default:
                    point = default;
                    seed = default;
                    return false;
            }
        }

        public static bool TryGetImpact(in BloodSwordParticleSweep sweep, out float fraction, out float3 normal)
        {
            float travel = sweep.End.z - sweep.Start.z;
            normal = -Forward;
            // The first face clips one side of the blade. A farther wall catches the survivors.
            fraction = (TargetPlaneZ - sweep.Radius - sweep.Start.z) / travel;
            if (fraction >= 0f && fraction <= 1f &&
                math.lerp(sweep.Start.x, sweep.End.x, fraction) + sweep.Radius >= TargetLeftEdge)
                return true;

            fraction = (BackstopZ - sweep.Radius - sweep.Start.z) / travel;
            return fraction >= 0f && fraction <= 1f;
        }

        public void Step(BloodParticleWorld world, long[] stepTimings = null)
        {
            if (TryGetEmission(Tick, out float3 point, out float3 normal, out int count, out uint seed))
                world.Emit(point, normal, count, seed);
            BloodParticleInput input = InputAt(Tick);
            long started = stepTimings == null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
            world.Step(input);
            if (stepTimings != null)
                stepTimings[Tick] = System.Diagnostics.Stopwatch.GetTimestamp() - started;

            // Scripted target contact keeps the reference run independent of the Unity physics scene.
            if (world.SwordPhase == BloodSwordPhase.Flying)
            {
                for (int row = 0; row < world.Count; row++)
                {
                    if (!world.TryGetSwordParticleSweep(row, out BloodSwordParticleSweep sweep) ||
                        !TryGetImpact(sweep, out float fraction, out float3 normalAtImpact))
                        continue;

                    world.ResolveSwordParticleImpact(row, math.lerp(sweep.Start, sweep.End, fraction), normalAtImpact);
                    TotalImpacts++;
                }
                if (ImpactTick < 0 && TotalImpacts > 0)
                {
                    ImpactTick = Tick;
                    SurvivorsAfterFirstImpact = world.SwordParticleCount;
                }
            }

            PeakCapturing = math.max(PeakCapturing, world.CountInState(BloodParticleState.Capturing));
            PeakOrbiting = math.max(PeakOrbiting, world.CountInState(BloodParticleState.Orbiting));
            PeakSword = math.max(PeakSword, world.SwordParticleCount);
            PeakChargeStage = math.max(PeakChargeStage, world.SwordChargeStage);
            PeakShattered = math.max(PeakShattered, world.CountInState(BloodParticleState.Shattered));

            uint hash = Mix(Checksum, (uint)world.Count);
            hash = Mix(hash, (uint)world.SwordPhase);
            hash = Mix(hash, (uint)world.SwordChargeStage);
            for (int row = 0; row < world.Count; row++)
            {
                // A reset invalidates old generations. Slot, row and motion are repeatable inputs to this checksum.
                hash = Mix(hash, (uint)world.HandleAt(row).Slot);
                hash = Mix(hash, (uint)world.StateAt(row));
                hash = Mix(hash, math.asuint(world.SizeAt(row)));
                uint3 position = math.asuint(world.PositionAt(row));
                hash = Mix(Mix(Mix(hash, position.x), position.y), position.z);
                uint3 velocity = math.asuint(world.VelocityAt(row));
                hash = Mix(Mix(Mix(hash, velocity.x), velocity.y), velocity.z);
            }
            Checksum = hash;
            Tick++;
        }

        private static uint Mix(uint hash, uint value) => unchecked((hash ^ value) * 16777619u);
    }
}
