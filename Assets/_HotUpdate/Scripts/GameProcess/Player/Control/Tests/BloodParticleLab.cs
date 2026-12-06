using System.Collections.Generic;
using ProjectGame.Core.BloodParticles;
using ProjectGame.HotFix.Gameplay.Map.View;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;

namespace ProjectGame.HotFix.Gameplay.Player.ControlTests
{
    [DisallowMultipleComponent]
    public sealed class BloodParticleLab : MonoBehaviour
    {
        [SerializeField, Min(1)] private int _capacity = 4096;
        [SerializeField, Min(1)] private int _dropsPerHit = 32;
        [SerializeField, Min(0.1f)] private float _captureRadius = 6.5f;
        [SerializeField] private float _groundHeight;
        [SerializeField] private Material _hitBloodMaterial;

        private const int MaxStepsPerFrame = 8;
        private readonly Queue<Emission> _emissions = new(16);
        private BloodParticleWorld _world;
        private BloodParticleRenderer _renderer;
        private double _accumulator;
        private int _droppedTicks;
        private uint _nextSeed = BloodParticleReplay.Seed;
        private int _swordCollisionMask;
        private readonly Collider[] _swordOverlaps = new Collider[1];
        private readonly HashSet<ControlFeelTestTarget> _hitTargets = new();
        private float2 _flightMin;
        private float2 _flightMax;
        private bool _chargeSwordPressed;
        private bool _launchSword;
        private BloodParticleReplay _replay;
        private string _lastReplaySummary;

        private void Awake()
        {
            _world = new BloodParticleWorld(_capacity, _groundHeight, _captureRadius);
            _renderer = new BloodParticleRenderer(_hitBloodMaterial);
            _swordCollisionMask = LayerMask.GetMask("Wall", "Enemy");

            RoomView room = FindFirstObjectByType<RoomView>();
            Bounds roomBounds = new(room.transform.position, Vector3.zero);
            foreach (Collider collider in room.GetComponentsInChildren<Collider>())
                if (collider.enabled && !collider.isTrigger)
                    roomBounds.Encapsulate(collider.bounds);
            _flightMin = new float2(roomBounds.min.x, roomBounds.min.z) - 2f;
            _flightMax = new float2(roomBounds.max.x, roomBounds.max.z) + 2f;
        }

        public void EnqueueImpact(Vector3 point, Vector3 normal)
        {
            if (_replay == null)
                _emissions.Enqueue(new Emission(point, normal));
        }

        internal void SimulateFrame(float deltaTime, Vector3 playerPosition, Vector3 playerVelocity, Vector3 forward)
        {
            Keyboard keys = Keyboard.current;
            if (keys != null)
            {
                if (keys.f6Key.wasPressedThisFrame)
                    StartReplay();
                if (_replay == null)
                {
                    _chargeSwordPressed |= keys.gKey.wasPressedThisFrame;
                    _launchSword |= keys.tKey.wasPressedThisFrame;
                }
            }
            bool chargeHeld = keys != null && keys.gKey.isPressed;
            _accumulator += deltaTime;
            const float step = BloodParticleWorld.FixedDeltaTime;
            int steps = 0;
            while (_accumulator >= step && steps < MaxStepsPerFrame)
            {
                if (_replay != null)
                    StepReplay();
                else
                {
                    while (_emissions.TryDequeue(out Emission emission))
                        _world.Emit(emission.Point, emission.Normal, _dropsPerHit, _nextSeed++);

                    var input = new BloodParticleInput(playerPosition, playerVelocity, forward,
                        chargeHeld || _chargeSwordPressed, _launchSword);
                    _world.Step(input);
                    ResolveSwordCollision();
                    _chargeSwordPressed = false;
                    _launchSword = false;
                }
                _accumulator -= step;
                steps++;
            }
            if (_accumulator >= step)
            {
                int excess = (int)(_accumulator / step);
                _droppedTicks += excess;
                _accumulator -= excess * (double)step;
            }
        }

        internal void ResetLab()
        {
            _world.Reset();
            _emissions.Clear();
            _accumulator = 0d;
            _droppedTicks = 0;
            _nextSeed = BloodParticleReplay.Seed;
            _chargeSwordPressed = false;
            _launchSword = false;
            _replay = null;
        }

        public void StartReplay()
        {
            ResetLab();
            _lastReplaySummary = null;
            _replay = new BloodParticleReplay();
        }

        private void StepReplay()
        {
            _replay.Step(_world);
            if (!_replay.IsComplete)
                return;

            _lastReplaySummary = $"回放 {_replay.Checksum:X8}  {_replay.PeakChargeStage} 段 / {_replay.PeakSword} 滴  " +
                $"首撞后仍飞 {_replay.SurvivorsAfterFirstImpact}  总命中 {_replay.TotalImpacts}  剩余 {_world.Count}";
            Debug.Log($"[BloodParticleLab] Seed {BloodParticleReplay.Seed:X8}  {_lastReplaySummary}");
            _replay = null;
        }

        private void ResolveSwordCollision()
        {
            if (_world.SwordPhase != BloodSwordPhase.Flying)
                return;

            _hitTargets.Clear();
            // Leaving the room compacts rows. Rows moved down from the tail were already tested.
            for (int row = _world.Count - 1; row >= 0; row--)
            {
                if (!_world.TryGetSwordParticleSweep(row, out BloodSwordParticleSweep sweep))
                    continue;

                if (TryHitSwordParticle(sweep, out Collider collider, out Vector3 center, out Vector3 normal))
                {
                    _world.ResolveSwordParticleImpact(row, center, normal);
                    ControlFeelTestTarget target = collider.GetComponentInParent<ControlFeelTestTarget>();
                    if (target != null && _hitTargets.Add(target))
                        target.Hit();
                }
                else if (math.any(sweep.End.xz < _flightMin) || math.any(sweep.End.xz > _flightMax))
                {
                    _world.RecycleSwordParticle(row);
                }
            }
        }

        private bool TryHitSwordParticle(in BloodSwordParticleSweep sweep,
            out Collider collider, out Vector3 center, out Vector3 normal)
        {
            Vector3 start = sweep.Start;
            Vector3 movement = sweep.End - sweep.Start;
            float distance = movement.magnitude;
            Vector3 direction = movement / distance;
            if (Physics.OverlapSphereNonAlloc(start, sweep.Radius, _swordOverlaps,
                _swordCollisionMask, QueryTriggerInteraction.Ignore) > 0)
            {
                collider = _swordOverlaps[0];
                _swordOverlaps[0] = null;
                Vector3 surface = collider.ClosestPoint(start);
                normal = (start - surface).normalized;
                if (normal == Vector3.zero)
                {
                    // A blade can be formed inside a collider. Probe its entry face from outside.
                    float probe = collider.bounds.size.magnitude + sweep.Radius;
                    if (collider.Raycast(new Ray(start - direction * probe, direction), out RaycastHit entry, probe))
                    {
                        surface = entry.point;
                        normal = entry.normal;
                    }
                    else
                    {
                        normal = -direction;
                    }
                }
                center = surface + normal * sweep.Radius;
                return true;
            }

            if (Physics.SphereCast(start, sweep.Radius, direction, out RaycastHit hit,
                distance, _swordCollisionMask, QueryTriggerInteraction.Ignore))
            {
                collider = hit.collider;
                center = start + direction * hit.distance;
                normal = hit.normal;
                return true;
            }

            collider = null;
            center = normal = default;
            return false;
        }

        internal void DrawControls()
        {
            GUILayout.Label("自动吸取   按住 G 蓄力   T 发射   F6 回放");
            int orbiting = _world.CountInState(BloodParticleState.Orbiting);
            GUILayout.Label($"活跃 {_world.Count}/{_world.Capacity}  吸取 {_world.CountInState(BloodParticleState.Capturing)}  环绕 {orbiting}");
            string swordStatus = _world.SwordPhase switch
            {
                BloodSwordPhase.None when orbiting < BloodParticleWorld.MinSwordParticles =>
                    $"塑形需要 {BloodParticleWorld.MinSwordParticles} 滴环绕血粒子，当前 {orbiting} 滴",
                BloodSwordPhase.None => "按住 G 开始蓄力",
                BloodSwordPhase.Forming when _world.SwordLaunchQueued => "成型后自动发射",
                BloodSwordPhase.Forming => "正在塑形，可按 T 预约发射",
                BloodSwordPhase.Ready => "血剑已就绪，继续蓄力或按 T 发射",
                _ => "血剑飞行中"
            };
            GUILayout.Label(_world.SwordChargeStage == 0 ? swordStatus :
                $"{_world.SwordChargeStage}/3 段 · {_world.SwordParticleCount}/{_world.SwordParticleCapacity} 滴 · 游离 {_world.SwordLooseParticleCount} · {swordStatus}");
            GUILayout.Label($"容量丢弃 {_world.DroppedSpawns}  超出补步上限 {_droppedTicks}");
            if (_replay != null)
                GUILayout.Label($"固定回放  Tick {_replay.Tick}/{BloodParticleReplay.EndTick}");
            else if (_lastReplaySummary != null)
                GUILayout.Label(_lastReplaySummary);
        }

        private void LateUpdate()
        {
            _renderer.Draw(_world, (float)(_accumulator / BloodParticleWorld.FixedDeltaTime));
        }

        private void OnDestroy()
        {
            _world?.Dispose();
            _renderer?.Dispose();
        }

        private readonly struct Emission
        {
            public readonly float3 Point;
            public readonly float3 Normal;

            public Emission(float3 point, float3 normal)
            {
                Point = point;
                Normal = normal;
            }
        }
    }

    internal sealed class BloodParticleRenderer
    {
        private readonly Matrix4x4[] _matrices = new Matrix4x4[256];
        private readonly Mesh _mesh;
        private readonly Material _material;

        public BloodParticleRenderer(Material hitBloodMaterial)
        {
            _mesh = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
            _material = new Material(hitBloodMaterial)
            {
                enableInstancing = true
            };
        }

        public void Draw(BloodParticleWorld world, float interpolation)
        {
            for (int first = 0; first < world.Count; first += _matrices.Length)
            {
                int count = math.min(_matrices.Length, world.Count - first);
                for (int i = 0; i < count; i++)
                {
                    int row = first + i;
                    float3 position = math.lerp(world.PreviousPositionAt(row), world.PositionAt(row), interpolation);
                    _matrices[i] = Matrix4x4.TRS(position, Quaternion.identity, Vector3.one * world.SizeAt(row));
                }

                Graphics.DrawMeshInstanced(_mesh, 0, _material, _matrices, count, null,
                    ShadowCastingMode.Off, false, 0, null, LightProbeUsage.Off);
            }
        }

        public void Dispose()
        {
            Object.Destroy(_material);
        }
    }
}
