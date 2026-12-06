using System.Collections.Generic;
using ProjectGame.Core.BloodParticles;
using Unity.Collections;
using Unity.Mathematics;

namespace ProjectGame.HotFix.Gameplay.Player.ControlTests
{
    public enum BloodSwordPhase : byte
    {
        None,
        Forming,
        Ready,
        Flying
    }

    public readonly struct BloodSwordParticleSweep
    {
        public readonly float3 Start;
        public readonly float3 End;
        public readonly float Radius;

        internal BloodSwordParticleSweep(float3 start, float3 end, float radius)
        {
            Start = start;
            End = end;
            Radius = radius;
        }
    }

    public sealed partial class BloodParticleWorld
    {
        public const int MinSwordParticles = 12;
        public const int MaxSwordChargeStage = 3;
        private const int FormTimeoutTicks = 78;
        private const float SwordLength = 3.3f;
        private const int BladeParticlesPerStage = 48;
        private const int LooseParticlesPerStage = 6;
        private const float RicochetSpeedMultiplier = 0.45f;
        private const float MaxRicochetDownAngle = 5f;
        private static readonly float3[] SwordPoints = CreateSwordPoints();
        private NativeArray<float3> _swordPoints;
        // Per-tick scratch results are overwritten before any row is recycled.
        private NativeArray<byte> _swordSettled;

        private float3 _swordOrigin;
        private float3 _swordForward;
        private float3 _swordVelocity;
        private int _swordTicks;
        private int _swordChargeTicks;
        private float _swordScale;
        private float _swordSwirl;
        private float _swordYaw;

        public BloodSwordPhase SwordPhase { get; private set; }
        public int SwordParticleCount { get; private set; }
        public int SwordLooseParticleCount { get; private set; }
        public int SwordChargeStage { get; private set; }
        public int SwordParticleCapacity => SwordChargeStage * (BladeParticlesPerStage + LooseParticlesPerStage);
        public bool SwordLaunchQueued { get; private set; }
        public float SwordScale => SwordChargeStage == 0 ? 0f : _swordScale;
        private float SwordSwirlSpeed => 2.4f + SwordChargeStage * 2.7f;

        private void UpdateSwordPose(in BloodParticleInput input)
        {
            if (SwordPhase == BloodSwordPhase.Flying)
            {
                _swordSwirl += SwordSwirlSpeed * FixedDeltaTime;
                return;
            }

            if (SwordPhase == BloodSwordPhase.None && !input.ChargeSword)
            {
                SwordLaunchQueued = false;
                return;
            }

            float2 forward = math.normalizesafe(input.Forward.xz, new float2(0f, 1f));
            float desiredYaw = math.atan2(forward.x, forward.y);
            if (SwordPhase == BloodSwordPhase.None)
            {
                SwordLaunchQueued |= input.LaunchSword;
                if (CountInState(BloodParticleState.Orbiting) < MinSwordParticles)
                    return;

                SwordChargeStage = 1;
                _swordChargeTicks = 0;
                _swordTicks = 0;
                _swordScale = 1f;
                _swordSwirl = 0f;
                _swordYaw = desiredYaw;
                _swordForward = new float3(forward.x, 0f, forward.y);
                _swordOrigin = input.PlayerPosition + Up * 1.35f + _swordForward * 1.65f;
                SwordPhase = BloodSwordPhase.Forming;
                FeedSword(MinSwordParticles);
            }

            if (input.ChargeSword)
            {
                _swordChargeTicks++;
                int nextStageTick = SwordChargeStage == 1 ? 42 : 90;
                int bladeCount = SwordParticleCount - SwordLooseParticleCount;
                if (SwordChargeStage < MaxSwordChargeStage && _swordChargeTicks >= nextStageTick &&
                    bladeCount >= SwordChargeStage * BladeParticlesPerStage)
                {
                    SwordChargeStage++;
                    SwordPhase = BloodSwordPhase.Forming;
                    _swordTicks = 0;
                }

                FeedSword(SwordChargeStage);
            }

            float charge = SwordChargeStage - 1;
            _swordScale = math.lerp(_swordScale, 1f + 0.42f * charge, 0.13f);
            _swordSwirl += SwordSwirlSpeed * FixedDeltaTime;
            float yawError = desiredYaw - _swordYaw;
            float shortestTurn = math.atan2(math.sin(yawError), math.cos(yawError));
            float turnBlend = 1f - math.exp(-FixedDeltaTime / (0.065f + 0.045f * charge));
            float maxTurn = math.radians(520f - 100f * charge) * FixedDeltaTime;
            _swordYaw += math.clamp(shortestTurn * turnBlend, -maxTurn, maxTurn);
            math.sincos(_swordYaw, out float forwardX, out float forwardZ);
            _swordForward = new float3(forwardX, 0f, forwardZ);

            float3 desiredOrigin = input.PlayerPosition + Up * 1.35f + _swordForward * 1.65f;
            float followBlend = 1f - math.exp(-FixedDeltaTime / (0.06f + 0.035f * charge));
            float3 originDelta = (desiredOrigin - _swordOrigin) * followBlend;
            _swordOrigin += originDelta;
            _swordVelocity = originDelta / FixedDeltaTime;
            SwordLaunchQueued |= input.LaunchSword;
            if (SwordLaunchQueued && SwordPhase == BloodSwordPhase.Ready)
            {
                SwordLaunchQueued = false;
                SwordPhase = BloodSwordPhase.Flying;
                _swordForward = new float3(forward.x, 0f, forward.y);
                _swordVelocity = _swordForward * (45f + 15f * charge);
            }
            _swordTicks++;
        }

        private void FeedSword(int budget)
        {
            int bladeLimit = SwordChargeStage * BladeParticlesPerStage;
            int looseLimit = SwordChargeStage * LooseParticlesPerStage;
            int bladeCount = SwordParticleCount - SwordLooseParticleCount;
            for (int row = 0; row < Count && budget > 0 && SwordParticleCount < SwordParticleCapacity; row++)
            {
                if (_state[row] != BloodParticleState.Orbiting)
                    continue;

                bool loose = SwordLooseParticleCount < looseLimit &&
                    (bladeCount == bladeLimit || (bladeCount >= MinSwordParticles &&
                        bladeCount >= (SwordLooseParticleCount + 1) * 7));
                if (loose)
                {
                    _swordPoint[row] = -1;
                    SwordLooseParticleCount++;
                }
                else
                {
                    _swordPoint[row] = bladeCount++;
                }
                _state[row] = BloodParticleState.Sword;
                SwordParticleCount++;
                budget--;
            }
        }

        public bool TryGetSwordParticleSweep(int row, out BloodSwordParticleSweep sweep)
        {
            sweep = default;
            if (SwordPhase != BloodSwordPhase.Flying || _state[row] != BloodParticleState.Sword)
                return false;

            sweep = new BloodSwordParticleSweep(_previousPosition[row], _position[row], _size[row] * 0.5f);
            return true;
        }

        public void ResolveSwordParticleImpact(int row, float3 center, float3 normal)
        {
            _position[row] = center + normal * 0.003f;
            float3 incoming = _velocity[row];
            float inwardSpeed = math.min(0f, math.dot(incoming, normal));
            float3 reflected = incoming - 2f * inwardSpeed * normal;
            var random = new Unity.Mathematics.Random(math.hash(new uint2((uint)_slotByRow[row], (uint)_tick)) | 1u);
            float downAngle = math.radians(random.NextFloat(0f, MaxRicochetDownAngle));
            float pitch = math.max(-math.PI * 0.5f, math.atan2(reflected.y, math.length(reflected.xz)) - downAngle);
            math.sincos(pitch, out float vertical, out float horizontal);
            float2 azimuth = math.normalizesafe(reflected.xz, _swordForward.xz);
            float3 direction = new(azimuth.x * horizontal, vertical, azimuth.y * horizontal);
            _velocity[row] = direction * (math.length(incoming) * RicochetSpeedMultiplier);
            SetLifetime(row, random.NextFloat(0.45f, 1.0f));
            _state[row] = BloodParticleState.Shattered;
            FinishSwordParticle(_swordPoint[row] < 0);
            _swordPoint[row] = -1;
        }

        public void RecycleSwordParticle(int row)
        {
            FinishSwordParticle(_swordPoint[row] < 0);
            RecycleAt(row);
        }

        private void FinishSwordParticle(bool loose)
        {
            if (loose)
                SwordLooseParticleCount--;
            if (--SwordParticleCount == 0)
            {
                SwordPhase = BloodSwordPhase.None;
                SwordChargeStage = 0;
            }
        }

        private static float3[] CreateSwordPoints()
        {
            // The first points establish the tip, cutting edges, guard and grip at low blood counts.
            var points = new List<float3>(BladeParticlesPerStage * MaxSwordChargeStage)
            {
                new(0f, 0f, SwordLength), new(-0.32f, 0f, 0.96f), new(0.32f, 0f, 0.96f),
                new(-0.72f, 0f, 0.75f), new(0.72f, 0f, 0.75f), new(0f, 0f, 0f),
                new(-0.23f, 0f, 2.14f), new(0.23f, 0f, 2.14f),
                new(0f, 0f, 1.62f), new(0f, 0f, 2.77f),
                new(0f, 0f, 0.48f), new(0f, 0f, 0.79f)
            };
            // Fill the ridge and edges along the blade first, then add the shoulders and core.
            float2[] crossSection =
            {
                new(0f, 1f), new(0f, -1f), new(-1f, 0f), new(1f, 0f), new(0f, 0f),
                new(-0.60f, 0.72f), new(0.60f, -0.72f), new(0.60f, 0.72f), new(-0.60f, -0.72f),
                new(-0.5f, 0f), new(0.5f, 0f)
            };
            int[] sectionOrder = { 4, 7, 1, 5, 8, 2, 0, 3, 6, 9 };
            int[] guardOrder = { 0, -1, 1, -2, 2 };
            for (int laneIndex = 0; laneIndex < crossSection.Length; laneIndex++)
            {
                float2 lane = crossSection[laneIndex];
                for (int i = 0; i < sectionOrder.Length; i++)
                {
                    float t = (sectionOrder[i] + 0.5f) / sectionOrder.Length;
                    float lateral = (laneIndex is 2 or 3) && i % 2 != 0 ? -lane.x : lane.x;
                    points.Add(new float3(lateral * math.lerp(0.35f, 0.065f, t),
                        lane.y * math.lerp(0.29f, 0.085f, t), math.lerp(0.96f, 3.22f, t)));
                }
                int pair = laneIndex / 2;
                bool guard = laneIndex % 2 == 0 && pair < guardOrder.Length;
                float x = guard ? guardOrder[pair] * 0.30f : (pair % 2 == 0 ? -0.075f : 0.075f);
                float y = guard ? 0.17f : 0.105f;
                float z = guard ? 0.74f : 0.08f + pair * 0.10f;
                points.Add(new float3(x, y, z));
                points.Add(new float3(x, -y, z));
            }
            return points.ToArray();
        }
    }
}
