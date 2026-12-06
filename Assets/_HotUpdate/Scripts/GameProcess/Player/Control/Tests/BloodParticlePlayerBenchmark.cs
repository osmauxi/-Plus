using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Cysharp.Threading.Tasks;
using ProjectGame.Core.BloodParticles;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;
using Unity.Mathematics;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace ProjectGame.HotFix.Gameplay.Player.ControlTests
{
    // 各测试模式共用实际粒子数组和计算公式，只切换执行方式与结算扫描实现。
    public sealed partial class BloodParticleWorld
    {
        internal void PrepareBenchmark(int count, bool orbit)
        {
            Reset();
            Emit(new float3(100f, 1.4f, 100f), new float3(0f, 1f, 0f), count, BloodParticleReplay.Seed);
            for (int row = 0; row < Count; row++)
            {
                if (orbit)
                {
                    float angle = row * 2.399963f;
                    _state[row] = BloodParticleState.Orbiting;
                    _position[row] = new float3(math.cos(angle) * 4f, 1.4f, math.sin(angle) * 4f);
                    _previousPosition[row] = _position[row];
                    _velocity[row] = default;
                }
                // 固定数量测试期间不让粒子过期，保持各模式的计算量一致。
                SetLifetime(row, 1000f);
                _sizeDecayPerSecond[row] = 0f;
            }
        }
    }

    public static class BloodParticlePlayerBenchmark
    {
        private enum Mode { CSharpRun, BurstRun, BurstJobs, BurstRunLegacyResolve }
        private const int Rounds = 6;
        private const int SteadySteps = 512;
        private const int StepsPerFrame = 16;
        private const int BallisticWindowSteps = 128;

        [Serializable]
        public sealed class Measurement
        {
            public string workload;
            public string mode;
            public int round;
            public int population;
            public int steps;
            public double meanMs;
            public double p50Ms;
            public double p95Ms;
            public double maxMs;
            public string checksum;
            public long[] stepTicks;
            public bool phaseTimingEnabled;
            public double meanPrepareMs;
            public double meanExecuteOrScheduleMs;
            public double meanCompleteMs;
            public double meanResolveMs;
            public double meanUnattributedMs;
            public long[] prepareTicks;
            public long[] executeOrScheduleTicks;
            public long[] completeTicks;
            public long[] resolveTicks;
        }

        [Serializable]
        public sealed class Report
        {
            public string unity = Application.unityVersion;
            public string platform = Application.platform.ToString();
            public bool development = Debug.isDebugBuild;
            public string cpu = SystemInfo.processorType;
            public int logicalProcessors = SystemInfo.processorCount;
            public int jobWorkers = JobsUtility.JobWorkerCount;
            public long stopwatchFrequency = Stopwatch.Frequency;
            public long timerPairMedianTicks;
            public string gcMeasurement = "Not sampled: this IL2CPP runtime does not implement GC.GetAllocatedBytesForCurrentThread";
            public bool profilerEnabled = UnityEngine.Profiling.Profiler.enabled;
            public int rounds = Rounds;
            public int stepsPerFrame = StepsPerFrame;
            public int ballisticWindowSteps = BallisticWindowSteps;
            public bool pairedPhaseTimingPasses;
            public string phaseScope = "Main-thread intervals; Schedule can overlap worker execution. Compare paired plain/instrumented passes before interpreting costs.";
            public string scope = "World.Step only; emission, physics, rendering, replay hash and report allocation excluded";
            public string resolveScope = "First three modes use native resolve scan; BurstRunLegacyResolve retains original hot-update loops. Compare BurstRun with BurstRunLegacyResolve for the combined scan/output-boundary change.";
            public List<Measurement> measurements = new();
        }

        public static async UniTask RunAsync()
        {
            bool originalCompiler = BurstCompiler.Options.EnableBurstCompilation;
            var report = new Report();
            report.pairedPhaseTimingPasses = Array.IndexOf(Environment.GetCommandLineArgs(), "-bloodParticlePhaseTimings") >= 0;
            var timerPairs = new long[1024];
            for (int i = 0; i < timerPairs.Length; i++)
            {
                long started = Stopwatch.GetTimestamp();
                timerPairs[i] = Stopwatch.GetTimestamp() - started;
            }
            Array.Sort(timerPairs);
            report.timerPairMedianTicks = timerPairs[timerPairs.Length / 2];
            var worlds = new[]
            {
                new BloodParticleWorld(4096, 0f, 6.5f, true),
                new BloodParticleWorld(4096, 0f, 6.5f, true),
                new BloodParticleWorld(4096, 0f, 6.5f, false),
                new BloodParticleWorld(4096, 0f, 6.5f, true, false)
            };
            try
            {
                Configure(Mode.BurstRun);
                // 预热所有 Job 入口，并在每种模式下验证完整玩法回放。
                for (int mode = 0; mode < worlds.Length; mode++)
                {
                    Configure((Mode)mode);
                    Debug.Log($"[BloodParticleBenchmark] ResolveValidation {((Mode)mode)} " + BloodParticleWorld.ValidateResolveScan(mode != 2));
                    Debug.Log($"[BloodParticleBenchmark] Warmup {((Mode)mode)} " + BloodParticleReplay.Validate(mode != 2, mode != 3));
                    await UniTask.Yield();
                }

                for (int workload = 0; workload < 7; workload++)
                {
                    bool replayCase = workload == 0;
                    bool orbit = workload >= 4;
                    int population = replayCase ? 162 : new[] { 162, 1024, 4096 }[(workload - 1) % 3];
                    string name = replayCase ? "GameplayReplay" : orbit ? "Orbit" : "Ballistic";
                    int steps = replayCase ? BloodParticleReplay.EndTick : SteadySteps;
                    var timings = new long[steps];
                    var checksums = new uint[worlds.Length];

                    // 正式采样前，先运行一段对应负载进行预热。
                    for (int mode = 0; mode < worlds.Length; mode++)
                    {
                        Configure((Mode)mode);
                        worlds[mode].MeasureStepTimings = false;
                        worlds[mode].PrepareBenchmark(population, orbit);
                        for (int tick = 0; tick < 64; tick++)
                            worlds[mode].Step(default);
                        await UniTask.Yield();
                    }

                    for (int round = 0; round < Rounds; round++)
                    {
                        // 每轮交替正序、倒序运行模式，减小测试顺序和温度变化的影响。
                        for (int order = 0; order < worlds.Length; order++)
                        {
                            int mode = round % 2 == 0 ? order : worlds.Length - 1 - order;
                            Configure((Mode)mode);
                            BloodParticleWorld world = worlds[mode];
                            // 普通计时与分段计时的先后顺序也按轮次交替。
                            for (int pass = 0; pass < (report.pairedPhaseTimingPasses ? 2 : 1); pass++)
                            {
                                bool measurePhases = report.pairedPhaseTimingPasses &&
                                    (round % 2 == 0 ? pass == 1 : pass == 0);
                                world.MeasureStepTimings = measurePhases;
                                long[] prepare = measurePhases ? new long[steps] : null;
                                long[] executeOrSchedule = measurePhases ? new long[steps] : null;
                                long[] complete = measurePhases ? new long[steps] : null;
                                long[] resolve = measurePhases ? new long[steps] : null;
                                var replay = replayCase ? new BloodParticleReplay() : null;
                                if (replayCase) world.Reset();
                                else world.PrepareBenchmark(population, orbit);
                                await UniTask.Yield();
    
                                for (int tick = 0; tick < steps; tick++)
                                {
                                    // 定期重置弹道，重复正常时长的飞溅，避免把一次飞溅拉长到 8.5 秒。
                                    if (!replayCase && !orbit && tick > 0 && tick % BallisticWindowSteps == 0)
                                        world.PrepareBenchmark(population, false);
                                    if (replayCase)
                                        replay.Step(world, timings);
                                    else
                                    {
                                        long started = Stopwatch.GetTimestamp();
                                        world.Step(default);
                                        timings[tick] = Stopwatch.GetTimestamp() - started;
                                    }
                                    if (measurePhases)
                                    {
                                        BloodParticleWorld.StepTimings phases = world.LastStepTimings;
                                        prepare[tick] = phases.PrepareTicks;
                                        executeOrSchedule[tick] = phases.ExecuteOrScheduleTicks;
                                        complete[tick] = phases.CompleteTicks;
                                        resolve[tick] = phases.ResolveTicks;
                                    }
                                    if ((tick + 1) % StepsPerFrame == 0)
                                        await UniTask.Yield();
                                }
    
                                if (!replayCase && world.Count != population)
                                    throw new InvalidOperationException("Benchmark population changed.");
                                uint checksum = replayCase ? replay.Checksum : Checksum(world);
                                if (round == 0 && pass == 0) checksums[mode] = checksum;
                                else if (checksums[mode] != checksum)
                                    throw new InvalidOperationException($"Benchmark repeated differently: {name} {population} {((Mode)mode)}.");
    
                                Measurement result = Summarize(name, (Mode)mode, round, population, checksum, timings);
                                result.phaseTimingEnabled = measurePhases;
                                if (measurePhases)
                                {
                                    result.prepareTicks = prepare;
                                    result.executeOrScheduleTicks = executeOrSchedule;
                                    result.completeTicks = complete;
                                    result.resolveTicks = resolve;
                                    double scale = 1000d / Stopwatch.Frequency / steps;
                                    long prepareSum = 0, executeSum = 0, completeSum = 0, resolveSum = 0;
                                    for (int tick = 0; tick < steps; tick++)
                                    {
                                        prepareSum += prepare[tick];
                                        executeSum += executeOrSchedule[tick];
                                        completeSum += complete[tick];
                                        resolveSum += resolve[tick];
                                    }
                                    result.meanPrepareMs = prepareSum * scale;
                                    result.meanExecuteOrScheduleMs = executeSum * scale;
                                    result.meanCompleteMs = completeSum * scale;
                                    result.meanResolveMs = resolveSum * scale;
                                    result.meanUnattributedMs = result.meanMs - result.meanPrepareMs -
                                        result.meanExecuteOrScheduleMs - result.meanCompleteMs - result.meanResolveMs;
                                }
                                report.measurements.Add(result);
                                Debug.Log($"[BloodParticleBenchmark] {name} n={population} {result.mode} round={round + 1} phases={measurePhases} mean={result.meanMs:F6}ms p95={result.p95Ms:F6}ms");
                            }
                        }
                    }
                }
            }
            finally
            {
                foreach (BloodParticleWorld world in worlds) world.Dispose();
                BurstCompiler.Options.EnableBurstCompilation = originalCompiler;
            }

            string[] arguments = Environment.GetCommandLineArgs();
            int output = Array.IndexOf(arguments, "-bloodParticleBenchmarkOutput");
            string path = output < 0 ? Path.Combine(Application.persistentDataPath, "BloodParticleBenchmark.json") : arguments[output + 1];
            File.WriteAllText(path, JsonUtility.ToJson(report, true));
            Debug.Log("[BloodParticleBenchmark] PASS output=" + path);
        }

        private static void Configure(Mode mode)
        {
            // Step 返回前已完成所有粒子 Job，切换编译模式时没有尚未结束的粒子计算。
            BurstCompiler.Options.EnableBurstCompilation = mode != Mode.CSharpRun;
            var result = new NativeArray<int>(1, Allocator.TempJob);
            try
            {
                new BloodParticleBurstProbeJob { Result = result }.Run();
                if (result[0] != (mode == Mode.CSharpRun ? 0 : 1))
                    throw new InvalidOperationException($"Burst execution probe disagrees with mode {mode}.");
            }
            finally { result.Dispose(); }
        }

        private static uint Checksum(BloodParticleWorld world)
        {
            uint hash = 2166136261u;
            for (int row = 0; row < world.Count; row++)
            {
                float3 position = world.PositionAt(row);
                if (!math.all(math.isfinite(position)))
                    throw new InvalidOperationException("Benchmark produced a non-finite position.");
                uint3 bits = math.asuint(position);
                hash = unchecked((hash ^ bits.x) * 16777619u);
                hash = unchecked((hash ^ bits.y) * 16777619u);
                hash = unchecked((hash ^ bits.z) * 16777619u);
            }
            return hash;
        }

        private static Measurement Summarize(string workload, Mode mode, int round, int population,
            uint checksum, long[] timings)
        {
            long[] sorted = (long[])timings.Clone();
            Array.Sort(sorted);
            long sum = 0;
            for (int i = 0; i < timings.Length; i++) sum += timings[i];
            double milliseconds = 1000d / Stopwatch.Frequency;
            return new Measurement
            {
                workload = workload, mode = mode.ToString(), round = round + 1,
                population = population, steps = timings.Length,
                meanMs = sum * milliseconds / timings.Length,
                p50Ms = sorted[(sorted.Length - 1) / 2] * milliseconds,
                p95Ms = sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1] * milliseconds,
                maxMs = sorted[sorted.Length - 1] * milliseconds,
                checksum = checksum.ToString("X8"),
                stepTicks = (long[])timings.Clone()
            };
        }
    }
}
