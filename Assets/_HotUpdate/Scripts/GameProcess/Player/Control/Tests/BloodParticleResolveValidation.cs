using System;
using ProjectGame.Core.BloodParticles;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace ProjectGame.HotFix.Gameplay.Player.ControlTests
{
    public sealed partial class BloodParticleWorld
    {
        // 仅由性能基准显式调用，普通游戏流程不执行这些验证。
        internal static string ValidateResolveScan(bool runJobsSynchronously)
        {
            ValidateResolveOutput();
            int cases = 0;
            foreach (int count in new[] { 0, 1, 2, 5, 63, 64, 65, 4096 })
            {
                using var scanned = new BloodParticleWorld(4096, 0f, 6.5f, runJobsSynchronously, true);
                using var legacy = new BloodParticleWorld(4096, 0f, 6.5f, runJobsSynchronously, false);
                for (int pattern = 0; pattern < 4; pattern++)
                {
                    scanned.PrepareBenchmark(count, false);
                    legacy.PrepareBenchmark(count, false);
                    var handles = new BloodParticleHandle[count];
                    for (int row = 0; row < count; row++)
                    {
                        handles[row] = scanned.HandleAt(row);
                        bool expires = pattern == 1 ? row % 2 == 0 : pattern == 2 ? row == count - 1 : pattern == 3;
                        if (expires)
                        {
                            // 让粒子在首个 Tick 过期，保持尺寸不变，单独验证寿命回收。
                            scanned._remaining[row] = legacy._remaining[row] = FixedDeltaTime * 0.5f;
                        }
                    }
                    for (int tick = 0; tick < 3; tick++)
                    {
                        scanned.Step(default);
                        legacy.Step(default);
                        AssertResolveWorldsEqual(scanned, legacy);
                    }
                    for (int row = 0; row < count; row++)
                    {
                        bool expires = pattern == 1 ? row % 2 == 0 : pattern == 2 ? row == count - 1 : pattern == 3;
                        if (scanned.TryGetRow(handles[row], out _) == expires)
                            throw new InvalidOperationException($"Resolve handle validity differs: count={count} pattern={pattern} row={row}.");
                    }
                    // 回收后再次生成粒子，检查空闲槽复用顺序和句柄代数是否一致。
                    scanned.Emit(new float3(100f, 2f, 100f), new float3(0f, 1f, 0f), count, 123u);
                    legacy.Emit(new float3(100f, 2f, 100f), new float3(0f, 1f, 0f), count, 123u);
                    AssertResolveWorldsEqual(scanned, legacy);
                    cases++;
                }
            }
            // 用现有回放覆盖成剑、命中、破碎和寿命结束后的回收。
            using (var scanned = new BloodParticleWorld(4096, 0f, 6.5f, runJobsSynchronously, true))
            using (var legacy = new BloodParticleWorld(4096, 0f, 6.5f, runJobsSynchronously, false))
            {
                var scanReplay = new BloodParticleReplay();
                var legacyReplay = new BloodParticleReplay();
                for (int tick = 0; tick < BloodParticleReplay.EndTick; tick++)
                {
                    scanReplay.Step(scanned);
                    legacyReplay.Step(legacy);
                    AssertResolveWorldsEqual(scanned, legacy);
                    if (scanReplay.Checksum != legacyReplay.Checksum)
                        throw new InvalidOperationException($"Resolve replay differs at tick {tick}.");
                }
            }
            return $"PASS output/reuse/sword-exemption; {cases} compaction cases; 450 paired replay ticks; synchronous={runJobsSynchronously}";
        }

        private static void ValidateResolveOutput()
        {
            using var settled = new NativeArray<byte>(new byte[] { 1, 0, 1, 0, 1 }, Allocator.TempJob);
            using var state = new NativeArray<BloodParticleState>(new[]
            {
                BloodParticleState.Splash, BloodParticleState.Splash, BloodParticleState.Sword,
                BloodParticleState.Splash, BloodParticleState.Splash
            }, Allocator.TempJob);
            using var remaining = new NativeArray<float>(new[] { 1f, 0f, -1f, 1f, 0f }, Allocator.TempJob);
            using var rows = new NativeArray<int>(5, Allocator.TempJob);
            using var summary = new NativeReference<BloodParticleResolveSummary>(Allocator.TempJob);
            // 预期过期行号为 [1,4]；第 2 行是剑粒子，即使寿命为负也不回收。
            var job = new BloodParticleResolveScanJob
            {
                Count = 5, Settled = settled, State = state, Remaining = remaining,
                ExpiredRows = rows, Summary = summary
            };
            job.Run();
            if (summary.Value.SettledCount != 3 || summary.Value.ExpiredCount != 2 || rows[0] != 1 || rows[1] != 4)
                throw new InvalidOperationException("Resolve output contract differs.");
            job.Count = 0;
            job.Run();
            if (summary.Value.SettledCount != 0 || summary.Value.ExpiredCount != 0 || rows[0] != 1)
                throw new InvalidOperationException("Empty scan must reset counts without clearing the output tail.");
        }

        private static void AssertResolveWorldsEqual(BloodParticleWorld a, BloodParticleWorld b)
        {
            if (a.Count != b.Count || a.FreeCount != b.FreeCount || a.DroppedSpawns != b.DroppedSpawns ||
                a.SwordPhase != b.SwordPhase || a.SwordParticleCount != b.SwordParticleCount ||
                a.SwordLooseParticleCount != b.SwordLooseParticleCount)
                throw new InvalidOperationException("Resolve world counters differ.");
            for (int row = 0; row < a.Count; row++)
                if (a._slotByRow[row] != b._slotByRow[row] || a._state[row] != b._state[row] ||
                    a._swordPoint[row] != b._swordPoint[row] ||
                    math.any(math.asuint(a._position[row]) != math.asuint(b._position[row])) ||
                    math.any(math.asuint(a._previousPosition[row]) != math.asuint(b._previousPosition[row])) ||
                    math.any(math.asuint(a._velocity[row]) != math.asuint(b._velocity[row])) ||
                    math.asuint(a._remaining[row]) != math.asuint(b._remaining[row]) ||
                    math.asuint(a._size[row]) != math.asuint(b._size[row]) ||
                    math.asuint(a._sizeDecayPerSecond[row]) != math.asuint(b._sizeDecayPerSecond[row]))
                    throw new InvalidOperationException($"Resolve row {row} differs.");
            for (int slot = 0; slot < a.Capacity; slot++)
                if (a._rowBySlot[slot] != b._rowBySlot[slot] || a._generationBySlot[slot] != b._generationBySlot[slot])
                    throw new InvalidOperationException($"Resolve slot {slot} differs.");
            for (int i = 0; i < a._freeCount; i++)
                if (a._freeSlots[i] != b._freeSlots[i])
                    throw new InvalidOperationException($"Resolve free-stack index {i} differs.");
        }
    }
}
