using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;

namespace ProjectGame.Core.BloodParticles
{
    // Used once per benchmark mode to verify which implementation actually executed.
    [BurstCompile(CompileSynchronously = true)]
    public struct BloodParticleBurstProbeJob : IJob
    {
        [WriteOnly] public NativeArray<int> Result;

        public void Execute()
        {
            int burst = 1;
            MarkCSharp(ref burst);
            Result[0] = burst;
        }

        [BurstDiscard]
        private static void MarkCSharp(ref int burst) => burst = 0;
    }
}
