#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using AeroMessages.GSS.Character;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.Trees;
using BepuUtilities;
using BepuUtilities.Memory;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Entities.Vehicle;
using GameServer.StaticDB;
using GameServer.Systems.Combat;
using GameServer.Systems.MovementRelay;
using GameServer.Systems.SystemEvents;
using Serilog;
using Shared.Collision;
using Shared.Collision.ZoneLoading;

namespace GameServer.Physics;

/// <summary>
///    Runs physics simulations
/// </summary>
public partial class PhysicsEngine
{
    public const float TimeStepMs = 50;
    public const float TimeStepSeconds = TimeStepMs / 1000;

    /// <summary>
    ///     Volume query tuning: how many sides approximate a cone's end caps, the smallest distance worth
    ///     querying, the nudge a shape is swept by, and the root finding bounds handed to the sweep task. The
    ///     nudge exists only because a sweep is the sole shape-vs-shape query Bepu exposes; keeping it small
    ///     keeps the result a pure overlap test.
    /// </summary>
    private const int _coneBaseSegments = 12;
    private const float _queryMinDistance = 1e-3f;
    private const float _sweepNudgeDistance = 1e-3f;
    private const float _ragdollCritDepth = 0.8f;
    private const float _catchAllMarkerMargin = 0.05f;
    private const float _sweepMinimumProgression = 1e-3f;
    private const float _sweepConvergenceThreshold = 1e-4f;
    private const int _sweepMaximumIterations = 8;

    private const float _hoverProbeDepth = 5f;
    private const float _hoverLookAheadMinSpeed = 0.5f;
    private const float _hoverLookAheadDistance = 1f;
    private const float _hoverLookAheadSeconds = 0.6f;
    private const float _hoverLookAheadRise = 4f;
    private const float _npcWalkableNormalZ = 0.643f;
    private const float _npcSteepFriction = 0.5f;
    private const float _npcRestFriction = 1f;
    private const float _vehicleCoastDamping = 2f;
    private const float _vehicleCoastMass = 1500f;
    private const float _vehicleSettleSpeed = 0.3f;
    private const float _vehicleSettleSeconds = 1f;
    private const float _vehicleGroundProbe = 0.4f;
    private const float _vehicleMaxRideHeight = 2f;
    private const float _vehicleUprightRate = 4f;
    private const float _vehicleFootprintInset = 0.8f;
    private const float _vehicleMinGroundNormalZ = 0.5f;
    private const float _hoverStiffness = 5f;
    private const float _hoverMaxSpeed = 5f;
    private const float _rewindLogRadius = 10f;
    private static readonly Vector3 _gravityVector = new(0f, 0f, -8f);

    private readonly MovementRelay _movement;
    private readonly ILogger _logger;
    private readonly EventBus _eventBus;
    private readonly ZoneLoader _zoneLoader;
    private readonly RigidBodyLoader _rigidBodyLoader;
    private readonly Dictionary<BodyHandle, ulong> _bodyToEntityId = [];
    private readonly Dictionary<ulong, BodyHandle> _entityIdToBody = [];
    private readonly Dictionary<ulong, BodyHandle> _moverBodies = [];
    private readonly Dictionary<BodyHandle, ulong> _moverToEntity = [];
    private readonly Dictionary<(float Radius, float Height), TypedIndex> _moverShapes = [];
    private readonly Dictionary<ulong, VehicleCoastState> _coastingVehicles = [];
    private readonly HashSet<ulong> _npcEntityIds = [];
    private readonly HashSet<ulong> _hitboxlessEntityIds = [];
    private readonly HashSet<ulong> _unhittableStateEntityIds = [];
    private readonly Dictionary<ulong, uint> _unhittableSince = [];
    private readonly Dictionary<ulong, NpcMotorState> _npcMotors = [];
    private readonly Dictionary<ulong, float> _npcHover = [];
    private readonly PhysicsEngineSettings _settings;
    private readonly ConcurrentQueue<PhysicsCommand> _pendingPhysicsCommands = new();

    private readonly Dictionary<uint, (Vector3 Origin, float Radius, float HalfHeight)?> _catchAllCylinders = [];
    private readonly Dictionary<uint, List<(Vector3 Origin, float Radius, float HalfHeight)>> _poseCylinders = [];

    private readonly TypedIndex _fallbackShape;
    private int _simThreadId;

    public PhysicsEngine(PhysicsEngineSettings settings, EventBus eventBus, MovementRelay movement, DebugProjectileHitCallbacks? debugProjectileHitCallbacks = null)
    {
        _settings = settings;
        _eventBus = eventBus;
        _movement = movement;
        _logger = Log.Logger.ForContext<PhysicsEngine>();
        DebugProjectileHitCallbacks = debugProjectileHitCallbacks;

        var targetThreadCount = int.Max(1, Environment.ProcessorCount > 4 ? Environment.ProcessorCount - 2 : Environment.ProcessorCount - 1);

        BufferPool = new BufferPool();
        ThreadDispatcher = new ThreadDispatcher(targetThreadCount);
        var narrowPhaseCallbacks = new NarrowPhaseCallbacks { Engine = this };
        Simulation = Simulation.Create(BufferPool, narrowPhaseCallbacks, new PoseIntegratorCallbacks(_gravityVector), new SolveDescription(8, 1));

        _fallbackShape = Simulation.Shapes.Add(new Sphere(0.9f));

        _zoneLoader = new ZoneLoader(Simulation, BufferPool, ThreadDispatcher, _settings.MapsPath, _settings.CachePath, _settings.ShareChunks ? SharedChunks : null);
        _rigidBodyLoader = new RigidBodyLoader(Simulation, BufferPool, ThreadDispatcher, _settings.AssetDBPath, _settings.CachePath);
        PoseLoader = new PoseLoader.PoseLoader(_settings.AssetDBPath);

        if (_settings.EnablePhysicsDebugRenderer)
        {
            InitDebugRenderer();
        }

        if (_settings.LoadMapsCollision)
        {
            LoadZone(_settings.ZoneId);
        }
    }

    private enum PhysicsOp
    {
        CreateKineticCharacter,
        CreateDynamicCharacter,
        CreateKineticBase,
        UpdateCharacter,
        UpdateBase,
        Remove,
        StartVehicleCoast,
        StopVehicleCoast,
    }

    public static SharedChunkStore SharedChunks { get; } = new(pool => Simulation.Create(pool, new NarrowPhaseCallbacks(), new PoseIntegratorCallbacks(Vector3.Zero), new SolveDescription(1, 1), initialAllocationSizes: new SimulationAllocationSizes(1, 1, 1, 64, 1, 1, 1)));

    public long? ZoneFileTimestamp { get; private set; }

    public Simulation Simulation { get; protected set; }
    public BufferPool BufferPool { get; private set; }
    public ThreadDispatcher ThreadDispatcher { get; private set; }
    public double TimeAccumulator { get; protected set; }
    public PoseLoader.PoseLoader PoseLoader { get; private set; }
    private DebugProjectileHitCallbacks? DebugProjectileHitCallbacks { get; set; }
    private bool HasUnhittableBodies => _hitboxlessEntityIds.Count != 0 || _unhittableStateEntityIds.Count != 0;

    public void ReleaseSharedChunks()
    {
        _zoneLoader.ReleaseSharedChunks();
    }

    public void LoadZone(uint zoneId)
    {
        AssertSimulationThread();

        var ts = _zoneLoader.LoadZone(zoneId, _settings.ForceReload, _settings.SplitNewEden);
        if (ts.HasValue)
        {
            ZoneFileTimestamp = ts.Value;
        }

        DebugRenderExtractStatics();
    }

    public StaticDescription[] LoadRigidBody(string assetId)
    {
        AssertSimulationThread();

        return _rigidBodyLoader.Load(assetId);
    }

    public void Tick(double deltaTime, ulong currentTime, CancellationToken ct)
    {
        _simThreadId = Environment.CurrentManagedThreadId;
        DrainPending();

        // After a stall the time is dropped, a catch-up burst would drive NPCs with stale motor targets
        TimeAccumulator = Math.Min(TimeAccumulator + deltaTime, TimeStepMs * 4);
        var tookTimestep = false;

        while (!ct.IsCancellationRequested && TimeAccumulator >= TimeStepMs)
        {
            ApplyNpcMotors(TimeStepSeconds);
            ApplyNpcHover(TimeStepSeconds);
            ApplyVehicleCoast(TimeStepSeconds);
            Simulation.Timestep(TimeStepSeconds, ThreadDispatcher);
            TimeAccumulator -= TimeStepMs;
            tookTimestep = true;

            DebugRenderExtractBodies();
            DebugRenderUpdateStaticStream();
        }

        // Physics is authoritative for dynamic bodies: push the integrated pose back onto the entities
        // (and record a movement sample) after the fixed-timestep loop, but only if we actually stepped.
        if (tookTimestep)
        {
            SyncCoastingVehicles(currentTime);
            SyncDynamicBodies();
        }
    }

    public void CreateKineticEntity(CharacterEntity entity)
    {
        _pendingPhysicsCommands.Enqueue(new PhysicsCommand(PhysicsOp.CreateKineticCharacter, entity));
    }

    public void CreateKineticEntity(BaseEntity entity)
    {
        _pendingPhysicsCommands.Enqueue(new PhysicsCommand(PhysicsOp.CreateKineticBase, entity));
    }

    public void CreateDynamicEntity(CharacterEntity entity)
    {
        _pendingPhysicsCommands.Enqueue(new PhysicsCommand(PhysicsOp.CreateDynamicCharacter, entity));
    }

    public void RegisterNpcEntity(ulong entityId)
    {
        _npcEntityIds.Add(entityId);
        if (!_npcMotors.ContainsKey(entityId))
        {
            _npcMotors[entityId] = new NpcMotorState();
        }
    }

    public void UnregisterNpcEntity(ulong entityId)
    {
        _npcEntityIds.Remove(entityId);
        _npcMotors.Remove(entityId);
    }

    public void SetHitboxesRemoved(ulong entityId, bool removed)
    {
        if (removed)
        {
            _hitboxlessEntityIds.Add(entityId);
        }
        else
        {
            _hitboxlessEntityIds.Remove(entityId);
        }
    }

    public void SetHittableState(ulong entityId, bool hittable, uint time)
    {
        if (hittable)
        {
            _unhittableStateEntityIds.Remove(entityId);
            _unhittableSince.Remove(entityId);
        }
        else if (_unhittableStateEntityIds.Add(entityId))
        {
            _unhittableSince[entityId] = time;
        }
    }

    public bool IsUnhittableBody(BodyHandle body, uint shotTime = 0)
    {
        if (!HasUnhittableBodies || body.Value < 0 || !_bodyToEntityId.TryGetValue(body, out var entityId))
        {
            return false;
        }

        return _hitboxlessEntityIds.Contains(entityId) || (_unhittableStateEntityIds.Contains(entityId) && !BecameUnhittableAfter(entityId, shotTime));
    }

    public bool IsCoastingVehicleBody(CollidableReference collidable)
    {
        return collidable.Mobility == CollidableMobility.Dynamic && _moverToEntity.TryGetValue(collidable.BodyHandle, out var entityId) && _coastingVehicles.ContainsKey(entityId);
    }

    public bool IsNpcBody(BodyHandle body)
    {
        if (body.Value < 0)
        {
            return false;
        }

        if (_moverToEntity.ContainsKey(body))
        {
            return true;
        }

        return _bodyToEntityId.TryGetValue(body, out var entityId) && _npcEntityIds.Contains(entityId);
    }

    public bool IsMoverBody(BodyHandle body)
    {
        return body.Value >= 0 && _moverToEntity.ContainsKey(body);
    }

    public bool IsKinematicBody(ulong entityId)
    {
        return TryGetMovingBody(entityId, out var bodyHandle) && Simulation.Bodies[bodyHandle].Kinematic;
    }

    /// <summary>
    ///     Reads the integrated pose and velocity back from a dynamic body into the entity.
    ///     Goes through <see cref="CharacterEntity.SetPoseData" /> so the movement view and timestamps are
    ///     refreshed, not just the raw position/orientation fields. Only meaningful for dynamic bodies.
    /// </summary>
    /// <param name="entity">The character entity to receive the integrated pose.</param>
    /// <param name="shortTime">The shard short-time to stamp the resulting movement sample with.</param>
    /// <returns>True when a non-kinematic body was found and synced, otherwise false.</returns>
    public bool SyncEntityFromBody(CharacterEntity entity, ushort shortTime)
    {
        if (!TryGetMovingBody(entity.EntityId, out var bodyHandle))
        {
            return false;
        }

        var body = Simulation.Bodies[bodyHandle];
        if (body.Kinematic)
        {
            return false;
        }

        ref var pose = ref body.Pose;
        var poseData = new MovementPoseData
        {
            Flags = MovementPoseFlags.PosRotState | MovementPoseFlags.Aim,
            PosRotState = new MovementPosRotState
            {
                Pos = pose.Position,
                Rot = Quaternion.Inverse(pose.Orientation),
                MovementState = entity.MovementState,
            },
            Velocity = body.Velocity.Linear,
            Aim = entity.AimDirection, // Body has no aim of its own; carry the entity's aim through so the sync does not clobber it.
        };
        entity.SetPoseData(poseData, shortTime);
        return true;
    }

    /// <summary>
    ///     Publishes a desired horizontal velocity for a dynamic NPC body. The physics engine applies a bounded
    ///     impulse toward this velocity during each fixed timestep, so gravity, contact response, and external
    ///     knockback impulses are not overwritten.
    /// </summary>
    /// <param name="entity">The dynamic NPC character entity to steer.</param>
    /// <param name="desiredHorizontalVelocity">The desired horizontal (X/Y) linear velocity.</param>
    /// <param name="maxAcceleration">The maximum acceleration used to bound the steering impulse; negative values are clamped to zero.</param>
    /// <param name="orientation">The entity's orientation, applied to the body's pose.</param>
    public void SetNpcSteering(CharacterEntity entity, Vector3 desiredHorizontalVelocity, float maxAcceleration, Quaternion orientation, float lift = 0f)
    {
        if (!TryGetMovingBody(entity.EntityId, out var bodyHandle))
        {
            return;
        }

        var body = Simulation.Bodies[bodyHandle];
        if (body.Kinematic)
        {
            return;
        }

        if (maxAcceleration < 0f)
        {
            maxAcceleration = 0f;
        }

        if (!_npcMotors.TryGetValue(entity.EntityId, out var motor))
        {
            motor = new NpcMotorState();
            _npcMotors[entity.EntityId] = motor;
        }

        motor.DesiredVelocity = new Vector3(desiredHorizontalVelocity.X, desiredHorizontalVelocity.Y, 0f);
        motor.Lift = lift;
        motor.MaxAcceleration = maxAcceleration;
        motor.Orientation = orientation;
        motor.Enabled = true;

        body.Velocity.Angular = Vector3.Zero;
        body.Pose.Orientation = ToBodyOrientation(orientation);
        body.Awake = true;
    }

    public bool TryGetBodyExtent(ulong entityId, out float radius, out float height)
    {
        radius = 0f;
        height = 0f;
        if (!TryGetMovingBody(entityId, out var handle))
        {
            return false;
        }

        var bounds = Simulation.Bodies[handle].BoundingBox;
        radius = MathF.Max(bounds.Max.X - bounds.Min.X, bounds.Max.Y - bounds.Min.Y) * 0.5f;
        height = bounds.Max.Z - bounds.Min.Z;
        return radius > 0f && height > 0f && float.IsFinite(radius) && float.IsFinite(height);
    }

    public void SetNpcGround(CharacterEntity entity, bool grounded, Vector3 normal)
    {
        if (!_npcMotors.TryGetValue(entity.EntityId, out var motor))
        {
            motor = new NpcMotorState();
            _npcMotors[entity.EntityId] = motor;
        }

        motor.Grounded = grounded;
        if (grounded && normal.LengthSquared() > 0.01f)
        {
            motor.GroundNormal = Vector3.Normalize(normal);
        }
    }

    public void SetNpcWalkableSlope(ulong entityId, float degrees)
    {
        if (!_npcMotors.TryGetValue(entityId, out var motor))
        {
            motor = new NpcMotorState();
            _npcMotors[entityId] = motor;
        }

        motor.WalkableNormalZ = MathF.Cos(degrees * MathF.PI / 180f);
        motor.RestFriction = MathF.Max(_npcRestFriction, MathF.Tan(degrees * MathF.PI / 180f));
    }

    public float NpcContactFriction(BodyHandle body, float normalZ)
    {
        if (!_moverToEntity.TryGetValue(body, out var entityId) || !_npcMotors.TryGetValue(entityId, out var motor))
        {
            return _npcSteepFriction;
        }

        if (motor.PushRemainingSeconds > 0f)
        {
            return _npcSteepFriction;
        }

        if (!motor.Enabled || motor.DesiredVelocity.LengthSquared() < 0.01f)
        {
            return motor.RestFriction;
        }

        return MathF.Abs(normalZ) >= motor.WalkableNormalZ ? 0f : _npcSteepFriction;
    }

    public void SetNpcOrientation(CharacterEntity entity, Quaternion orientation)
    {
        if (!TryGetMovingBody(entity.EntityId, out var bodyHandle))
        {
            return;
        }

        var body = Simulation.Bodies[bodyHandle];
        if (body.Kinematic)
        {
            return;
        }

        if (_npcMotors.TryGetValue(entity.EntityId, out var motor))
        {
            motor.Orientation = orientation;
        }

        body.Velocity.Angular = Vector3.Zero;
        body.Pose.Orientation = ToBodyOrientation(orientation);
    }

    /// <summary>
    ///     Brakes a dynamic NPC body toward zero horizontal velocity using a bounded impulse.
    /// </summary>
    /// <param name="entity">The dynamic NPC character entity to brake.</param>
    /// <param name="brakeAcceleration">The maximum braking acceleration used to bound the impulse; negative values are clamped to zero.</param>
    /// <param name="orientation">The entity's orientation, applied to the body's pose.</param>
    public void StopNpcSteering(CharacterEntity entity, float brakeAcceleration, Quaternion orientation)
    {
        SetNpcSteering(entity, Vector3.Zero, MathF.Max(0f, brakeAcceleration), orientation);
    }

    /// <summary>
    ///     Disables the AI velocity motor for a dynamic NPC body. The body remains fully dynamic and can sleep.
    /// </summary>
    /// <param name="entity">The dynamic NPC character entity whose motor is disabled.</param>
    public void DisableNpcSteering(CharacterEntity entity)
    {
        if (_npcMotors.TryGetValue(entity.EntityId, out var motor))
        {
            motor.Enabled = false;
        }
    }

    /// <summary>
    ///     Moves a dynamic NPC body to a new place outright and stops it there, as for a pet put back next to its
    ///     owner. The body is shifted by the entity's position change, so any offset between body center and entity
    ///     position is kept.
    /// </summary>
    /// <param name="entity">The dynamic NPC character entity to move.</param>
    /// <param name="position">The entity's new position.</param>
    public void TeleportNpc(CharacterEntity entity, Vector3 position)
    {
        var delta = position - entity.Position;
        if (TryGetMovingBody(entity.EntityId, out var bodyHandle))
        {
            var body = Simulation.Bodies[bodyHandle];
            if (!body.Kinematic)
            {
                body.Pose.Position += delta;
                body.Velocity.Linear = Vector3.Zero;
                body.Velocity.Angular = Vector3.Zero;
                body.Awake = true;
            }
        }

        entity.Velocity = Vector3.Zero;
        entity.SetPosition(position);
    }

    /// <summary>
    ///     Reads the current integrated linear velocity from a dynamic NPC body.
    /// </summary>
    /// <param name="entity">The character entity whose body velocity is read.</param>
    /// <returns>The body's current linear velocity, or <see cref="Vector3.Zero" /> if the entity has no body or the body is kinematic.</returns>
    public Vector3 GetNpcVelocity(CharacterEntity entity)
    {
        if (!TryGetMovingBody(entity.EntityId, out var bodyHandle))
        {
            return Vector3.Zero;
        }

        var body = Simulation.Bodies[bodyHandle];
        return body.Kinematic ? Vector3.Zero : body.Velocity.Linear;
    }

    /// <summary>Half the width of the entity's body seen from above, the longer side counts. 0 without a body.</summary>
    public float GetBodyRadius(IEntity entity)
    {
        if (!_entityIdToBody.TryGetValue(entity.EntityId, out var bodyHandle))
        {
            return 0f;
        }

        var box = Simulation.Bodies[bodyHandle].BoundingBox;
        return MathF.Max(box.Max.X - box.Min.X, box.Max.Y - box.Min.Y) / 2f;
    }

    /// <summary>
    ///     Probes downward for a ground surface beneath an NPC, ignoring the NPC's own body and other NPC bodies.
    /// </summary>
    /// <param name="entity">The character entity to probe beneath.</param>
    /// <param name="range">The downward distance to probe, in world units.</param>
    /// <param name="minNormalZ">The minimum dot product of the hit normal with the up (Z) axis; surfaces shallower than this are rejected.</param>
    /// <param name="hitPoint">When a ground surface is found, the world-space point of the hit.</param>
    /// <param name="normal">When a ground surface is found, the surface normal of the hit.</param>
    /// <returns>True when a sufficiently up-facing ground surface was found, otherwise false.</returns>
    public bool TryGroundProbe(CharacterEntity entity, float range, float minNormalZ, out Vector3 hitPoint, out Vector3 normal)
    {
        hitPoint = Vector3.Zero;
        normal = Vector3.Zero;

        if (range <= 0f)
        {
            return false;
        }

        var origin = entity.Position + new Vector3(0f, 0f, 0.05f);
        var end = entity.Position - new Vector3(0f, 0f, range);
        var hit = SegmentRayCast(origin, end, entity.EntityId, ignoreNpcs: true);
        if (!hit.Hit)
        {
            return false;
        }

        if (Vector3.Dot(hit.Normal, Vector3.UnitZ) < minNormalZ)
        {
            return false;
        }

        hitPoint = hit.HitPosition;
        normal = hit.Normal;
        return true;
    }

    public bool TryGroundProbeToward(CharacterEntity entity, Vector3 direction, float range, float minNormalZ, out Vector3 normal)
    {
        normal = Vector3.Zero;
        if (range <= 0f || direction.LengthSquared() < 0.01f)
        {
            return false;
        }

        var radius = entity.BodySize.Radius;
        var origin = entity.Position + new Vector3(0f, 0f, radius);
        var hit = SegmentRayCast(origin, origin + (Vector3.Normalize(direction) * (radius + range)), entity.EntityId, ignoreNpcs: true);
        if (!hit.Hit || Vector3.Dot(hit.Normal, Vector3.UnitZ) < minNormalZ)
        {
            return false;
        }

        normal = hit.Normal;
        return true;
    }

    /// <summary>
    ///     Applies a small bounded pose correction to a dynamic NPC body. Used for the biped ledge step-up assist.
    /// </summary>
    /// <param name="entity">The dynamic NPC character entity to nudge.</param>
    /// <param name="delta">The world-space offset added to the body's position; zero-length deltas are ignored.</param>
    public void NudgeNpcPosition(CharacterEntity entity, Vector3 delta)
    {
        if (delta.LengthSquared() <= 0f)
        {
            return;
        }

        if (!TryGetMovingBody(entity.EntityId, out var bodyHandle))
        {
            return;
        }

        var body = Simulation.Bodies[bodyHandle];
        if (body.Kinematic)
        {
            return;
        }

        body.Pose.Position += delta;
        body.Awake = true;
    }

    /// <summary>
    ///     Applies a knockback to an entity's collision body. Only dynamic (server-authoritative) bodies can be
    ///     pushed: player characters use kinematic bodies, which have no mass for an impulse to act on, so the
    ///     caller has to tell that client to move instead. While the push lasts the NPC steering motor stands
    ///     down, otherwise the AI would steer the body straight back to its desired velocity on the very next
    ///     tick and the knockback would never be visible.
    /// </summary>
    /// <param name="entity">The character entity to push.</param>
    /// <param name="velocity">The velocity the body should move at as a result of the push; a zero Z keeps the body's current fall speed.</param>
    /// <param name="durationSeconds">How long the steering motor yields to the push.</param>
    /// <returns>True when the body was pushed, false when the entity has no dynamic body.</returns>
    public bool ApplyPushVelocity(CharacterEntity entity, Vector3 velocity, float durationSeconds)
    {
        if (!TryGetMovingBody(entity.EntityId, out var bodyHandle))
        {
            return false;
        }

        var body = Simulation.Bodies[bodyHandle];
        if (body.Kinematic)
        {
            return false;
        }

        var current = body.Velocity.Linear;
        body.Velocity.Linear = new Vector3(velocity.X, velocity.Y, velocity.Z != 0f ? velocity.Z : current.Z);
        body.Awake = true;

        // The suppression window lives on the motor, so a body that has not been steered yet still needs one -
        // otherwise the push lands, and the first SetNpcSteering afterwards builds a fresh motor with no window
        // and cancels the knockback on the very next timestep.
        if (!_npcMotors.TryGetValue(entity.EntityId, out var motor))
        {
            motor = new NpcMotorState();
            _npcMotors[entity.EntityId] = motor;
        }

        motor.PushRemainingSeconds = MathF.Max(motor.PushRemainingSeconds, durationSeconds);

        _logger.Debug("ApplyPushVelocity {entityId} before={current} after={velocity} pushSeconds={pushSeconds}",
            entity.EntityId,
            current,
            body.Velocity.Linear,
            motor.PushRemainingSeconds);

        return true;
    }

    /// <summary>
    ///     Probes downward for the ground surface a short horizontal distance ahead of an NPC (along a direction) and
    ///     reports how that forward ground compares in height to the NPC's current position. A positive <paramref name="heightDelta" />
    ///     is a ledge to climb; a large negative one (or a miss) is a gap/drop. <paramref name="surfaceNormal" /> is the
    ///     forward surface normal, so callers can tell a walkable top (up-facing) from a wall face (sideways).
    ///     Ignores the NPC's own body and other NPCs.
    /// </summary>
    /// <param name="entity">The character entity to probe ahead of.</param>
    /// <param name="direction">The horizontal direction to probe toward (Z is ignored).</param>
    /// <param name="probeDistance">The horizontal distance ahead of the entity to probe at, in world units.</param>
    /// <param name="probeUp">The Z offset above the probe point where the downward ray begins.</param>
    /// <param name="probeDown">The Z offset below the probe point where the downward ray ends.</param>
    /// <param name="forwardGround">When a surface is found, the world-space point of the hit ahead of the entity.</param>
    /// <param name="heightDelta">When a surface is found, the height difference between the forward ground and the entity's position.</param>
    /// <param name="surfaceNormal">When a surface is found, the surface normal of the forward ground.</param>
    /// <returns>True when a surface was found ahead of the entity, otherwise false.</returns>
    public bool TryProbeAheadGround(CharacterEntity entity, Vector3 direction, float probeDistance, float probeUp, float probeDown, out Vector3 forwardGround, out float heightDelta, out Vector3 surfaceNormal)
    {
        forwardGround = Vector3.Zero;
        heightDelta = 0f;
        surfaceNormal = Vector3.Zero;
        var dir = new Vector3(direction.X, direction.Y, 0f);
        if (probeDistance <= 0f || dir.LengthSquared() <= 0.001f)
        {
            return false;
        }

        dir = Vector3.Normalize(dir);
        var ahead = entity.Position + (dir * probeDistance);
        var from = ahead + new Vector3(0f, 0f, probeUp);
        var to = ahead + new Vector3(0f, 0f, -probeDown);
        var hit = SegmentRayCast(from, to, entity.EntityId, ignoreNpcs: true);
        if (!hit.Hit)
        {
            return false;
        }

        forwardGround = hit.HitPosition;
        heightDelta = hit.HitPosition.Z - entity.Position.Z;
        surfaceNormal = hit.Normal;
        return true;
    }

    /// <summary>
    ///     Casts a ray from <paramref name="origin"/> along <paramref name="direction"/> and returns a point lifted
    ///     off the first hit surface whose normal is sufficiently Z-up (a flat, walkable surface). Used to place a
    ///     freshly spawned dynamic body on valid ground in front of the issuing player (along their aim) rather than
    ///     at the player's own position, which can sit at or below the surface and leave the body embedded in the
    ///     geometry (an embedded body produces a large contact-normal impulse that stalls the velocity motor and
    ///     makes the body slide).
    /// </summary>
    /// <param name="origin">The world-space point to cast the ray from (typically the issuing player's position).</param>
    /// <param name="direction">The direction to cast the ray toward (typically the player's aim).</param>
    /// <param name="range">The distance the ray casts, in world units.</param>
    /// <param name="minNormalZ">The minimum dot product of the hit normal with the up (Z) axis; shallower surfaces are rejected.</param>
    /// <param name="surfaceOffset">The distance along the hit normal the spawn point is lifted above the surface.</param>
    /// <param name="ignoreEntityId">The entity whose own body is excluded from the cast; zero to ignore none.</param>
    /// <param name="spawnPoint">When a suitable surface is found, the world-space spawn point lifted off it.</param>
    /// <returns>True when a flat, walkable surface was found, otherwise false.</returns>
    public bool TryFindSurfaceSpawn(Vector3 origin, Vector3 direction, float range, float minNormalZ, float surfaceOffset, ulong ignoreEntityId, out Vector3 spawnPoint)
    {
        spawnPoint = Vector3.Zero;
        if (range <= 0f)
        {
            return false;
        }

        var dir = Vector3.Normalize(direction);
        if (float.IsNaN(dir.X) || float.IsNaN(dir.Y) || float.IsNaN(dir.Z))
        {
            return false;
        }

        var to = origin + (dir * range);
        var hit = SegmentRayCast(origin, to, ignoreEntityId);
        if (!hit.Hit)
        {
            return false;
        }

        if (Vector3.Dot(hit.Normal, Vector3.UnitZ) < minNormalZ)
        {
            return false;
        }

        var normal = hit.Normal.LengthSquared() > 0.001f ? Vector3.Normalize(hit.Normal) : Vector3.UnitZ;
        spawnPoint = hit.HitPosition + (normal * surfaceOffset);
        return true;
    }

    /// <summary>
    ///     Pushes the integrated pose back onto every dynamic body's owning character entity. Called after the fixed-timestep
    ///     loop (only when a step actually ran) so the server is the authoritative source of truth for dynamically-simulated
    ///     characters (e.g. NPCs). The entity lookup, movement-sample recording, and the scoped pose broadcast are handled by
    ///     the <see cref="MovementRelay" /> (which owns the shard's entity map and clock); this method only maps bodies to
    ///     entities and syncs the body pose onto the entity.
    /// </summary>
    public void SyncDynamicBodies()
    {
        var shortTime = _movement.GetShortTime();
        foreach (var (mover, moverEntityId) in _moverToEntity)
        {
            if (!_movement.TryGetCharacter(moverEntityId, out var moverCharacter))
            {
                continue;
            }

            SyncEntityFromBody(moverCharacter, shortTime);
            _movement.RelayDynamicCharacterPose(moverCharacter, shortTime);
            FollowMover(moverEntityId, mover);
        }

        foreach (var pair in _bodyToEntityId)
        {
            var body = Simulation.Bodies[pair.Key];
            if (body.Kinematic)
            {
                continue;
            }

            if (!_movement.TryGetCharacter(pair.Value, out var character))
            {
                continue;
            }

            SyncEntityFromBody(character, shortTime);
            _movement.RelayDynamicCharacterPose(character, shortTime);
        }
    }

    public void StartVehicleCoast(VehicleEntity vehicle)
    {
        _pendingPhysicsCommands.Enqueue(new PhysicsCommand(PhysicsOp.StartVehicleCoast, vehicle));
    }

    public void StopVehicleCoast(VehicleEntity vehicle)
    {
        _pendingPhysicsCommands.Enqueue(new PhysicsCommand(PhysicsOp.StopVehicleCoast, vehicle));
    }

    public bool IsSameEntity(CollidableReference a, CollidableReference b)
    {
        return a.Mobility != CollidableMobility.Static && b.Mobility != CollidableMobility.Static &&
               EntityOfBody(a.BodyHandle) is { } first && EntityOfBody(b.BodyHandle) == first;
    }

    public void UpdateEntity(CharacterEntity entity)
    {
        _pendingPhysicsCommands.Enqueue(new PhysicsCommand(PhysicsOp.UpdateCharacter, entity));
    }

    public void UpdateEntity(BaseEntity entity)
    {
        _pendingPhysicsCommands.Enqueue(new PhysicsCommand(PhysicsOp.UpdateBase, entity));
    }

    public void RemoveEntity(IEntity entity)
    {
        _pendingPhysicsCommands.Enqueue(new PhysicsCommand(PhysicsOp.Remove, entity));
    }

    public bool TryCatchAllSpan(ulong entityId, Vector3 from, Vector3 to, uint time, out float enter, out float exit)
    {
        enter = 0f;
        exit = 0f;
        var length = Vector3.Distance(from, to);
        if (length < 0.01f || !_movement.TryGetCharacter(entityId, out var character) || character.Collision == null || CatchAllCylinder(character) is not { } cylinder)
        {
            return false;
        }

        character.TryGetInterpolatedPose(CharacterEntity.ClientTickAt(time), null, out var position, out _, out _, time - CharacterEntity.ClientPoseArrivalMs);
        var scale = character.Collision.Scale > 0f ? character.Collision.Scale : 1f;
        var center = position + (cylinder.Origin * scale);
        var direction = (to - from) / length;
        if (!RayVerticalCylinderSpan(from, direction, center, (cylinder.Radius * scale) + _catchAllMarkerMargin, (cylinder.HalfHeight * scale) + _catchAllMarkerMargin, out enter, out exit))
        {
            return false;
        }

        enter = MathF.Max(enter, 0f);
        exit = MathF.Min(exit, length);
        return exit >= enter;
    }

    public bool TryReportedPoseHit(Vector3 from, Vector3 to, ulong ignoreEntityId, uint time, uint reportedMaterial, float castRadius, float maxT, out SegmentRaycastHit hit, uint shotTime = 0, List<ulong>? exclude = null, uint? shooterPoseTime = null, Vector3? reportedPoint = null)
    {
        AssertSimulationThread();
        hit = default;

        var length = Vector3.Distance(from, to);
        if (length < 0.01f)
        {
            return false;
        }

        var direction = (to - from) / length;
        var limitT = MathF.Min(maxT, length);
        var bestKey = float.MaxValue;
        foreach (var (entityId, handle) in _entityIdToBody)
        {
            var isShooter = entityId == ignoreEntityId;
            if ((isShooter && shooterPoseTime == null) || (exclude != null && exclude.Contains(entityId)) || !_movement.TryGetCharacter(entityId, out var character) || !(character.IsHittable || BecameUnhittableAfter(entityId, shotTime)) || character.Collision == null)
            {
                continue;
            }

            if (CatchAllCylinder(character) is not { } cylinder)
            {
                continue;
            }

            Vector3 position;
            Quaternion orientation;
            if (isShooter)
            {
                character.TryGetInterpolatedPose(shooterPoseTime.GetValueOrDefault(), null, out position, out orientation, out _);
            }
            else
            {
                character.TryGetInterpolatedPose(CharacterEntity.ClientTickAt(time), null, out position, out orientation, out _, time - CharacterEntity.ClientPoseArrivalMs);
            }

            var scale = character.Collision.Scale > 0f ? character.Collision.Scale : 1f;
            var center = position + (cylinder.Origin * scale);
            if (!RayVerticalCylinder(from, direction, center, (cylinder.Radius * scale) + castRadius, (cylinder.HalfHeight * scale) + castRadius, out var t) || t >= limitT || (isShooter && t <= 0f))
            {
                continue;
            }

            var key = reportedPoint is { } point ? Vector3.Distance(point, center) : t;
            if (key >= bestKey)
            {
                continue;
            }

            var body = Simulation.Bodies[handle];
            var collidable = body.CollidableReference;
            if (!TryPickReportedChild(body.Collidable.Shape, reportedMaterial, out var childIndex))
            {
                continue;
            }

            bestKey = key;
            var hitT = reportedPoint is { } reportedAt ? Math.Clamp(Vector3.Dot(reportedAt - from, direction), t, limitT) : t;
            hit = new SegmentRaycastHit
            {
                Hit = true,
                T = hitT,
                HitPosition = from + (direction * hitT),
                Normal = -direction,
                HitEntityId = entityId,
                ChildIndex = childIndex,
                SurfaceChildIndex = childIndex,
                Collidable = collidable,
                HasTestedBodyPose = true,
                TestedBodyPose = new RigidPose(position, ToBodyOrientation(orientation)),
                RayOrigin = from,
                RayDirection = direction,
            };
        }

        if (hit.Hit)
        {
            _logger.Debug("Reported hit material {Material} accepted on {Entity} through its CatchAll at {Position}", reportedMaterial, hit.HitEntityId, hit.HitPosition);
        }

        return hit.Hit;
    }

    public SegmentRaycastHit SegmentRayCastAt(Vector3 from, Vector3 to, ulong ignoreEntityId, uint time, ulong ignoreSecondEntityId = 0, uint shotTime = 0, IReadOnlyCollection<ulong>? passThrough = null, bool projectile = false)
    {
        AssertSimulationThread();

        var rewound = new List<(BodyHandle Handle, RigidPose Pose)>();
        foreach (var (entityId, handle) in _entityIdToBody)
        {
            if (entityId == ignoreEntityId || !_movement.TryGetCharacter(entityId, out var character))
            {
                continue;
            }

            if (!character.TryGetInterpolatedPose(CharacterEntity.ClientTickAt(time), null, out var position, out var orientation, out _, time - CharacterEntity.ClientPoseArrivalMs))
            {
                continue;
            }

            var body = Simulation.Bodies[handle];
            var bodyOrientation = ToBodyOrientation(orientation);
            if (Vector3.DistanceSquared(position, body.Pose.Position) < 0.0001f && body.Pose.Orientation == bodyOrientation)
            {
                continue;
            }

            if (DistanceToSegment(position, from, to) < _rewindLogRadius)
            {
                _logger.Debug("Rewind {Entity} to {Time} (now {Now}): {Rewound} instead of {Current}, {Delta:0.00} m", entityId, (ushort)time, _movement.GetShortTime(), position, body.Pose.Position, Vector3.Distance(position, body.Pose.Position));
            }

            rewound.Add((handle, body.Pose));
            body.Pose.Position = position;
            body.Pose.Orientation = bodyOrientation;
            body.UpdateBounds();
        }

        try
        {
            var hit = SegmentRayCast(from, to, ignoreEntityId, false, ignoreSecondEntityId, shotTime, passThrough, projectile);
            if (hit.Hit && hit.Collidable.Mobility != CollidableMobility.Static)
            {
                hit.TestedBodyPose = Simulation.Bodies[hit.Collidable.BodyHandle].Pose;
                hit.HasTestedBodyPose = true;
            }

            return hit;
        }
        finally
        {
            foreach (var (handle, pose) in rewound)
            {
                var body = Simulation.Bodies[handle];
                body.Pose = pose;
                body.UpdateBounds();
            }
        }
    }

    public SegmentRaycastHit SegmentRayCast(Vector3 from, Vector3 to, ulong ignoreEntityId, bool ignoreNpcs = false, ulong ignoreSecondEntityId = 0, uint shotTime = 0, IReadOnlyCollection<ulong>? passThrough = null, bool projectile = false, bool lineOfSight = false)
    {
        AssertSimulationThread();

        var hitResult = default(SegmentRaycastHit);
        var direction = Vector3.Normalize(to - from);
        var distance = Vector3.Distance(from, to);

        if (distance < 0.01f)
        {
            return hitResult;
        }

        var hitHandler = default(RayHitHandler);
        hitHandler.T = distance;

        // Handle 0 is a real body, an entity without one must not hide it
        hitHandler.AvoidSourceBody = ignoreEntityId != 0 && _entityIdToBody.TryGetValue(ignoreEntityId, out hitHandler.SourceBody);
        hitHandler.AvoidSecondBody = ignoreSecondEntityId != 0 && _entityIdToBody.ContainsKey(ignoreSecondEntityId);
        hitHandler.SecondBody = _entityIdToBody.GetValueOrDefault(ignoreSecondEntityId);
        hitHandler.IgnoreNpcs = ignoreNpcs;
        hitHandler.SkipUnhittable = HasUnhittableBodies;
        hitHandler.ShotTime = shotTime;
        hitHandler.AvoidBodies = BodiesOf(passThrough);
        hitHandler.ProjectileShapeFlags = projectile;
        hitHandler.LineOfSight = lineOfSight;
        hitHandler.Engine = this;

        Simulation.RayCast(from, direction, distance, BufferPool, ref hitHandler);

        if (hitHandler.T < distance)
        {
            hitResult.Hit = true;
            hitResult.T = hitHandler.T;
            hitResult.HitPosition = from + (direction * hitHandler.T);
            hitResult.Normal = hitHandler.Normal;
            hitResult.RayOrigin = from;
            hitResult.RayDirection = direction;
            hitResult.ChildIndex = hitHandler.ChildIndex;
            hitResult.Collidable = hitHandler.HitCollidable;

            // Only a body-owned collidable has a body handle. A read on a
            // static collidable (zone terrain, with LoadMapsCollision on)
            // stops the process with a Bepu assertion.
            hitResult.HitEntityId = hitHandler.HitCollidable.Mobility != CollidableMobility.Static
                ? _bodyToEntityId.GetValueOrDefault(hitHandler.HitCollidable.BodyHandle)
                : 0;

            hitResult.SurfaceChildIndex = hitHandler.ChildIndex;
            if (hitResult.HitEntityId != 0)
            {
                PreferRagdollCritChild(ref hitResult, from, direction, distance);
            }
        }

        return hitResult;
    }

    /// <summary>
    /// Drops a point onto the zone terrain under position. Returns null when no static collidable is in reach,
    /// which is what loot spawning uses to sit a drop on the ground.
    /// </summary>
    /// <param name="position">The world position to drop the probe from.</param>
    /// <param name="probeHeight">How far above the position the probe starts.</param>
    /// <param name="maxDepth">How far below the probe start it may reach.</param>
    /// <returns>The ground surface height, or null when no static collidable is within reach.</returns>
    public float? SampleGroundHeight(Vector3 position, float probeHeight = 50f, float maxDepth = 100f)
    {
        AssertSimulationThread();

        var origin = new Vector3(position.X, position.Y, position.Z + probeHeight);
        var handler = new StaticOnlyRayHitHandler { T = maxDepth };

        Simulation.RayCast(origin, -Vector3.UnitZ, maxDepth, BufferPool, ref handler);

        return handler.Hit ? origin.Z - handler.T : null;
    }

    public void HandleProjectileImpact(CharacterEntity source, uint trace, SegmentRaycastHit hit, float impactRadius, float damage, byte damageType, bool isAbilityProjectile = false, bool dealDamage = true, float headshotMult = 1f, uint reportedMaterial = 0)
    {
        DebugProjectileHitCallbacks?.SendDebugProjectileImpact(source, trace, hit.HitPosition, hit.Normal);

        if (!dealDamage)
        {
            if (hit.HitEntityId != 0)
            {
                TryEmitDirectHit(source, trace, hit, 0, damageType, isAbilityProjectile, dealDamage: false, reportedMaterial: reportedMaterial);
            }

            return;
        }

        int damageAmount = Math.Max(0, (int)MathF.Round(damage));
        if (damageAmount <= 0)
        {
            return;
        }

        if (hit.HitEntityId != 0)
        {
            bool emittedDirectHit = TryEmitDirectHit(source, trace, hit, damageAmount, damageType, isAbilityProjectile, headshotMult: headshotMult, reportedMaterial: reportedMaterial);
            if (!emittedDirectHit)
            {
                EmitGenericProjectileHit(hit.HitEntityId, damageAmount, damageType, source.EntityId, isAbilityProjectile, isSplash: false);
            }
        }

        if (impactRadius > 0f)
        {
            var targets = QuerySplashEntityIdsInSphere(hit.HitPosition, impactRadius, source.EntityId);
            foreach (var targetId in targets)
            {
                if (targetId == hit.HitEntityId)
                {
                    continue;
                }

                EmitGenericProjectileHit(targetId, damageAmount, damageType, source.EntityId, isAbilityProjectile, isSplash: true);
            }
        }
    }

    /// <summary>
    ///     Finds every entity whose collision volume touches a sphere. Unlike the splash route, this hands a
    ///     real Sphere to Bepu's swept-shape query, so the narrowphase tests the actual collision shapes,
    ///     compounds included, rather than the boxes drawn around them.
    /// </summary>
    /// <param name="center">The sphere centre.</param>
    /// <param name="radius">The sphere radius.</param>
    /// <param name="ignoreEntityId">An entity to leave out of the results, typically the caster.</param>
    /// <returns>The ids of every entity the sphere touches.</returns>
    public List<ulong> QueryEntityIdsInSphere(Vector3 center, float radius, ulong ignoreEntityId)
    {
        AssertSimulationThread();

        var results = new List<ulong>();
        if (radius <= _queryMinDistance)
        {
            return results;
        }

        SweepShape(new Sphere(radius), new RigidPose(center, Quaternion.Identity), Vector3.Zero, ignoreEntityId, results);
        return results;
    }

    /// <summary>
    ///     Finds every entity whose collision volume intersects a cone (or frustum) swept out along an axis.
    ///     The volume is built as a convex hull and handed to Bepu's swept-shape query, so the broadphase
    ///     trees and the narrowphase sweep tasks do the shape tests against the real collision shapes,
    ///     compounds included. Testing entity origins instead is what makes a cone that starts at the
    ///     caster's eye miss a target standing right in front of them: their feet sit well below the apex,
    ///     and a cone growing out of a zero radius has no width to catch them with yet.
    /// </summary>
    /// <param name="origin">The cone apex, or the centre of the near cap when nearRadius is nonzero.</param>
    /// <param name="direction">The cone axis; normalized internally.</param>
    /// <param name="range">How far the cone runs along the axis from the near cap.</param>
    /// <param name="nearRadius">The cone's radius at the near cap; zero gives a point apex.</param>
    /// <param name="farRadius">The cone's radius at the far cap.</param>
    /// <param name="ignoreEntityId">An entity to leave out of the results, typically the caster.</param>
    /// <returns>The ids of every entity the cone touches.</returns>
    public List<ulong> QueryEntityIdsInCone(Vector3 origin, Vector3 direction, float range, float nearRadius, float farRadius, ulong ignoreEntityId)
    {
        AssertSimulationThread();

        var results = new List<ulong>();
        if (range <= _queryMinDistance || farRadius <= _queryMinDistance)
        {
            return results;
        }

        var directionLength = direction.Length();
        if (directionLength <= _queryMinDistance)
        {
            return results;
        }

        var axis = direction / directionLength;

        // Any vector not parallel to the axis works for building the cap rings.
        var reference = MathF.Abs(Vector3.Dot(axis, Vector3.UnitZ)) < 0.999f ? Vector3.UnitZ : Vector3.UnitX;
        var side = Vector3.Normalize(Vector3.Cross(axis, reference));
        var up = Vector3.Normalize(Vector3.Cross(axis, side));

        var points = new List<Vector3>((_coneBaseSegments * 2) + 1);
        if (nearRadius > _queryMinDistance)
        {
            AddConeRing(points, origin, side, up, nearRadius);
        }
        else
        {
            points.Add(origin);
        }

        AddConeRing(points, origin + (axis * range), side, up, farRadius);

        // The hull stores its points relative to its own center, so the pose has to carry that center back.
        // A cone only fails to produce a hull when it has no volume, which the range and radius guards above
        // rule out short of a degenerate regop result.
        if (!ConvexHullHelper.CreateShape(CollectionsMarshal.AsSpan(points), BufferPool, out var center, out var hull))
        {
            _logger.Debug("QueryEntityIdsInCone could not build a cone hull: range={range} nearRadius={nearRadius} farRadius={farRadius}", range, nearRadius, farRadius);
            return results;
        }

        var pose = new RigidPose(center, Quaternion.Identity);

        // A sweep is the only shape-vs-shape query Bepu exposes, so the "sweep" is a nudge: the hull is
        // already the whole cone, and the displacement is small enough to be irrelevant to the result.
        SweepShape(hull, pose, axis * _sweepNudgeDistance, ignoreEntityId, results);
        hull.Dispose(BufferPool);
        return results;
    }

    public (uint Material, bool Critical) ResolveHitShape(SegmentRaycastHit hit, uint reportedMaterial)
    {
        AssertSimulationThread();

        if (hit.HitEntityId == 0 || (hit.Collidable.Mobility != CollidableMobility.Kinematic && hit.Collidable.Mobility != CollidableMobility.Dynamic))
        {
            return (0, false);
        }

        if (!TryGetActivePoseShapeData(hit.Collidable, hit.ChildIndex, out var poseShapeData))
        {
            return (0, false);
        }

        if (reportedMaterial != 0 && poseShapeData.Material != reportedMaterial)
        {
            poseShapeData = ResolveReportedShape(hit.Collidable, hit, poseShapeData, reportedMaterial);
        }

        var critical = poseShapeData.ShapeFlags.Headshot || SDBInterface.GetPhysicsMaterial((uint)poseShapeData.Material)?.IsCritHit == 1;
        return ((uint)poseShapeData.Material, critical);
    }

    public bool TryCatchAllNormalAt(ulong entityId, Vector3 from, Vector3 to, uint poseTime, out Vector3 normal, bool ownPose = false)
    {
        AssertSimulationThread();

        normal = default;
        var path = to - from;
        var length = path.Length();
        if (length < 1e-4f
            || !_movement.TryGetCharacter(entityId, out var character)
            || character.Collision == null
            || !_entityIdToBody.TryGetValue(entityId, out var handle))
        {
            return false;
        }

        Vector3 position;
        if (ownPose)
        {
            character.TryGetInterpolatedPose(poseTime, null, out position, out _, out _);
        }
        else if (!character.TryGetInterpolatedPose(CharacterEntity.ClientTickAt(poseTime), null, out position, out _, out _, poseTime - CharacterEntity.ClientPoseArrivalMs))
        {
            position = Simulation.Bodies[handle].Pose.Position;
        }

        var scale = character.Collision.Scale > 0f ? character.Collision.Scale : 1f;
        var direction = path / length;
        var first = float.MaxValue;
        foreach (var cylinder in PoseCylinders(character))
        {
            var center = position + (cylinder.Origin * scale);
            var radius = (cylinder.Radius * scale) + _catchAllMarkerMargin;
            if (cylinder.HalfHeight < 0f)
            {
                var offset = from - center;
                var along = Vector3.Dot(offset, direction);
                var inside = (along * along) - offset.LengthSquared() + (radius * radius);
                var entry = inside < 0f ? -1f : -along - MathF.Sqrt(inside);
                if (entry <= 0f || entry > length || entry >= first)
                {
                    continue;
                }

                first = entry;
                normal = Vector3.Normalize(from + (direction * entry) - center);
                continue;
            }

            var halfHeight = (cylinder.HalfHeight * scale) + _catchAllMarkerMargin;
            if (!RayVerticalCylinder(from, direction, center, radius, halfHeight, out var t) || t <= 0f || t > length || t >= first)
            {
                continue;
            }

            first = t;
            var local = from + (direction * t) - center;
            normal = MathF.Abs(local.Z) >= halfHeight - 0.001f
                ? new Vector3(0f, 0f, MathF.Sign(local.Z))
                : Vector3.Normalize(new Vector3(local.X, local.Y, 0f));
        }

        return first < float.MaxValue;
    }

    public Vector3 CatchAllNormal(SegmentRaycastHit hit, Vector3 from, Vector3 to)
    {
        AssertSimulationThread();

        var path = to - from;
        if (path.LengthSquared() < 1e-8f || (hit.Collidable.Mobility != CollidableMobility.Kinematic && hit.Collidable.Mobility != CollidableMobility.Dynamic))
        {
            return hit.Normal;
        }

        var posePosition = hit.HasTestedBodyPose ? hit.TestedBodyPose.Position : Simulation.Bodies[hit.Collidable.BodyHandle].Pose.Position;
        hit.RayOrigin = from;
        hit.RayDirection = Vector3.Normalize(path);
        return CatchAllEntry(hit, posePosition).Normal;
    }

    public bool BouncesBullets(SegmentRaycastHit hit)
    {
        AssertSimulationThread();

        if (hit.HitEntityId == 0 || (hit.Collidable.Mobility != CollidableMobility.Kinematic && hit.Collidable.Mobility != CollidableMobility.Dynamic))
        {
            return false;
        }

        return TryGetActivePoseShapeData(hit.Collidable, hit.ChildIndex, out var poseShapeData) && poseShapeData.ShapeFlags.BounceBullets;
    }

    public bool IsCriticalHit(SegmentRaycastHit hit)
    {
        AssertSimulationThread();

        if (hit.HitEntityId == 0 || (hit.Collidable.Mobility != CollidableMobility.Kinematic && hit.Collidable.Mobility != CollidableMobility.Dynamic))
        {
            return false;
        }

        if (!TryGetActivePoseShapeData(hit.Collidable, hit.ChildIndex, out var poseShapeData))
        {
            return false;
        }

        return poseShapeData.ShapeFlags.Headshot || SDBInterface.GetPhysicsMaterial((uint)poseShapeData.Material)?.IsCritHit == 1;
    }

    public bool IsTransparentShape(CollidableReference collidable, int childIndex)
    {
        return collidable.Mobility != CollidableMobility.Static && TryGetActivePoseShapeData(collidable, childIndex, out var shapeData) && shapeData.ShapeFlags.Transparent;
    }

    public bool IsQueryOnlyChild(CollidableReference collidable, int childIndex)
    {
        if (collidable.Mobility == CollidableMobility.Static || !_poseCompoundData.TryGetValue(Simulation.Bodies[collidable.BodyHandle].Collidable.Shape, out var poseData) || !poseData.TryGetValue(childIndex, out var data))
        {
            return false;
        }

        return data.ShapeFlags.RagdollQueryOnly || data.ShapeFlags.NpcWarning;
    }

    public bool ProjectilePassesShape(CollidableReference collidable, int childIndex, float t)
    {
        if (collidable.Mobility == CollidableMobility.Static || !TryGetActivePoseShapeData(collidable, childIndex, out var shapeData))
        {
            return false;
        }

        var flags = shapeData.ShapeFlags;
        if (flags.IgnoreProjectiles)
        {
            return true;
        }

        var shootOut = flags.ShootOut || flags.ShootThrough;
        return shapeData.Face switch
        {
            MeshFace.Back => shootOut,
            MeshFace.Front => flags.ShootIn,
            _ => t <= 0f ? shootOut || flags.Transparent : flags.ShootIn,
        };
    }

    public bool TryGetActivePoseShapeData(CollidableReference collidable, int childIndex, out ActivePoseShapeData shapeData)
    {
        AssertSimulationThread();

        shapeData = default;

        var body = Simulation.Bodies[collidable.BodyHandle];
        var shape = body.Collidable.Shape;
        if (!_poseCompoundData.TryGetValue(shape, out var poseData))
        {
            return false;
        }

        return poseData.TryGetValue(childIndex, out shapeData);
    }

    public (bool, Vector3, ulong) TargetRayCast(Vector3 origin, Vector3 direction, CharacterEntity source, float maxRange = 500f)
    {
        AssertSimulationThread();

        bool outHit = false;
        Vector3 outPos = Vector3.Zero;
        ulong outEnt = 0;

        var hitHandler = default(RayHitHandler);
        hitHandler.T = maxRange;

        // The source's body may still wait in the command queue, then there's nothing to skip yet
        hitHandler.AvoidSourceBody = _entityIdToBody.TryGetValue(source.EntityId, out hitHandler.SourceBody);
        hitHandler.SkipUnhittable = HasUnhittableBodies;
        hitHandler.Engine = this;
        Simulation.RayCast(origin, direction, float.MaxValue, BufferPool, ref hitHandler);
        if (hitHandler.T < maxRange)
        {
            outHit = true;
            outPos = origin + (direction * hitHandler.T);
            outEnt = hitHandler.HitCollidable.Mobility != CollidableMobility.Static
                ? _bodyToEntityId.GetValueOrDefault(hitHandler.HitCollidable.BodyHandle)
                : 0;
        }

        return (outHit, outPos, outEnt);
    }

    /// <summary>
    ///     Applies the stored AI velocity motors for one fixed physics timestep. Only the horizontal X/Y velocity
    ///     is corrected; Z velocity is left to gravity, contacts, and external impulses.
    /// </summary>
    /// <param name="dt">The fixed physics timestep, in seconds.</param>
    public void SetNpcHover(ulong entityId, float height)
    {
        if (height > 0f)
        {
            _npcHover[entityId] = height;
        }
        else
        {
            _npcHover.Remove(entityId);
        }
    }

    private static bool SphereIntersectsAabb(Vector3 center, float radius, Vector3 min, Vector3 max)
    {
        var closest = Vector3.Clamp(center, min, max);
        var delta = center - closest;
        return delta.LengthSquared() <= radius * radius;
    }

    private static Quaternion Upright(Quaternion orientation, Vector3 up, float amount)
    {
        var heading = Vector3.Transform(Vector3.UnitY, orientation);
        if (up.Z <= 1e-3f || (heading.X * heading.X) + (heading.Y * heading.Y) <= 1e-6f)
        {
            return orientation;
        }

        var forward = Vector3.Normalize(new Vector3(heading.X, heading.Y, -((up.X * heading.X) + (up.Y * heading.Y)) / up.Z));
        var right = Vector3.Normalize(Vector3.Cross(forward, up));
        var basis = new Matrix4x4(right.X, right.Y, right.Z, 0f, forward.X, forward.Y, forward.Z, 0f, up.X, up.Y, up.Z, 0f, 0f, 0f, 0f, 1f);
        var target = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(basis));
        return Quaternion.Normalize(Quaternion.Slerp(orientation, target, amount));
    }

    private static Quaternion ToBodyOrientation(Quaternion orientation)
    {
        return Quaternion.Normalize(Quaternion.Inverse(orientation));
    }

    private static Vector3 ClampLength(Vector3 value, float maxLength)
    {
        var length = value.Length();
        if (length <= maxLength || length <= 0f)
        {
            return value;
        }

        return value / length * maxLength;
    }

    /// <summary>
    ///     Appends the points of a circle perpendicular to the cone axis, for the hull's end caps.
    /// </summary>
    /// <param name="points">The point list to append to.</param>
    /// <param name="center">The centre of the ring.</param>
    /// <param name="side">One of the two in-plane basis vectors.</param>
    /// <param name="up">The other in-plane basis vector.</param>
    /// <param name="radius">The ring radius.</param>
    private static void AddConeRing(List<Vector3> points, Vector3 center, Vector3 side, Vector3 up, float radius)
    {
        for (var segment = 0; segment < _coneBaseSegments; segment++)
        {
            var angle = segment * ((MathF.PI * 2f) / _coneBaseSegments);
            points.Add(center + (((side * MathF.Cos(angle)) + (up * MathF.Sin(angle))) * radius));
        }
    }

    private static bool IsRagdollCrit(ActivePoseShapeData data) => data.ShapeFlags.RagdollQueryOnly && !string.IsNullOrEmpty(data.HitTagType);

    private static bool RayVerticalCylinder(Vector3 origin, Vector3 direction, Vector3 center, float radius, float halfHeight, out float t)
    {
        t = 0f;
        if (!RayVerticalCylinderSpan(origin, direction, center, radius, halfHeight, out var enter, out _))
        {
            return false;
        }

        t = MathF.Max(enter, 0f);
        return true;
    }

    private static bool RayVerticalCylinderSpan(Vector3 origin, Vector3 direction, Vector3 center, float radius, float halfHeight, out float enter, out float exit)
    {
        var o = origin - center;
        var a = (direction.X * direction.X) + (direction.Y * direction.Y);
        var b = 2f * ((o.X * direction.X) + (o.Y * direction.Y));
        var c = (o.X * o.X) + (o.Y * o.Y) - (radius * radius);
        enter = float.NegativeInfinity;
        exit = float.PositiveInfinity;
        if (a > 1e-8f)
        {
            var disc = (b * b) - (4f * a * c);
            if (disc < 0f)
            {
                return false;
            }

            var root = MathF.Sqrt(disc);
            enter = (-b - root) / (2f * a);
            exit = (-b + root) / (2f * a);
        }
        else if (c > 0f)
        {
            return false;
        }

        if (MathF.Abs(direction.Z) > 1e-8f)
        {
            var t0 = (-halfHeight - o.Z) / direction.Z;
            var t1 = (halfHeight - o.Z) / direction.Z;
            enter = MathF.Max(enter, MathF.Min(t0, t1));
            exit = MathF.Min(exit, MathF.Max(t0, t1));
        }
        else if (MathF.Abs(o.Z) > halfHeight)
        {
            return false;
        }

        return exit >= enter && exit >= 0f;
    }

    private static float DistanceToSegment(Vector3 point, Vector3 from, Vector3 to)
    {
        var segment = to - from;
        var lengthSquared = segment.LengthSquared();
        var t = lengthSquared > 0f ? Math.Clamp(Vector3.Dot(point - from, segment) / lengthSquared, 0f, 1f) : 0f;
        return Vector3.Distance(point, from + (segment * t));
    }

    /// <summary>
    ///     Splash damage's target gather: a broadphase AABB pass followed by a sphere-vs-bounds test. It stays
    ///     its own route rather than sharing <see cref="QueryEntityIdsInSphere" /> because a blast wants the
    ///     cheap conservative sweep over everything it might have touched, and the damage falloff already
    ///     forgives the corners where a body's bounds reach further than the body does.
    /// </summary>
    /// <param name="center">The blast centre.</param>
    /// <param name="radius">The blast radius.</param>
    /// <param name="ignoreEntityId">The entity at the centre of the blast, which takes its direct hit separately.</param>
    /// <returns>The ids of every entity whose bounds fall inside the blast.</returns>
    private List<ulong> QuerySplashEntityIdsInSphere(Vector3 center, float radius, ulong ignoreEntityId)
    {
        AssertSimulationThread();

        var results = new List<ulong>();
        if (radius <= 0f)
        {
            return results;
        }

        bool hasIgnoreBody = _entityIdToBody.TryGetValue(ignoreEntityId, out var ignoreBody);
        var enumerator = new EntitySphereEnumerator
        {
            Center = center,
            Radius = radius,
            IgnoreEntityId = ignoreEntityId,
            IgnoreBody = ignoreBody,
            HasIgnoreBody = hasIgnoreBody,
            Engine = this,
            Results = results,
            Seen = new HashSet<ulong>()
        };

        Simulation.BroadPhase.GetOverlaps(center - new Vector3(radius), center + new Vector3(radius), BufferPool, ref enumerator);
        return results;
    }

    /// <summary>
    ///     Runs a volume query through Bepu's swept-shape path: the broadphase trees narrow the candidates by
    ///     their cached bounds, then the narrowphase sweep task for the shape pair tests the real shapes.
    /// </summary>
    /// <typeparam name="TShape">The Bepu shape describing the query volume.</typeparam>
    /// <param name="shape">The query volume.</param>
    /// <param name="pose">Where the volume sits.</param>
    /// <param name="nudge">How far the volume is swept, kept small enough to stay an overlap test.</param>
    /// <param name="ignoreEntityId">An entity to leave out of the results.</param>
    /// <param name="results">The list that touched entity ids are appended to.</param>
    private void SweepShape<TShape>(TShape shape, in RigidPose pose, Vector3 nudge, ulong ignoreEntityId, List<ulong> results)
        where TShape : unmanaged, IConvexShape
    {
        var velocity = new BodyVelocity(nudge, Vector3.Zero);
        var handler = new SweepEntityHitHandler
        {
            Engine = this,
            IgnoreEntityId = ignoreEntityId,
            Results = results,
            Seen = new HashSet<ulong>(),
        };

        Simulation.Sweep(shape, pose, velocity, 1f, BufferPool, ref handler, _sweepMinimumProgression, _sweepConvergenceThreshold, _sweepMaximumIterations);
    }

    private void DrainPending()
    {
        while (_pendingPhysicsCommands.TryDequeue(out var command))
        {
            switch (command.Op)
            {
                case PhysicsOp.CreateKineticCharacter:
                    ApplyCreateKinetic((CharacterEntity)command.Entity);
                    break;
                case PhysicsOp.CreateDynamicCharacter:
                    ApplyCreateDynamic((CharacterEntity)command.Entity);
                    break;
                case PhysicsOp.CreateKineticBase:
                    ApplyCreateKinetic((BaseEntity)command.Entity);
                    break;
                case PhysicsOp.UpdateCharacter:
                    ApplyUpdate((CharacterEntity)command.Entity);
                    break;
                case PhysicsOp.UpdateBase:
                    ApplyUpdate((BaseEntity)command.Entity);
                    break;
                case PhysicsOp.Remove:
                    ApplyRemove(command.Entity);
                    break;
                case PhysicsOp.StartVehicleCoast:
                    ApplyStartVehicleCoast((VehicleEntity)command.Entity);
                    break;
                case PhysicsOp.StopVehicleCoast:
                    ApplyStopVehicleCoast(command.Entity.EntityId);
                    break;
            }
        }
    }

    [Conditional("DEBUG")]
    private void AssertSimulationThread([CallerMemberName] string caller = "")
    {
        if (_simThreadId != 0 && Environment.CurrentManagedThreadId != _simThreadId)
        {
            Debug.Fail($"{caller} touched the simulation from thread {Environment.CurrentManagedThreadId}, it belongs to the shard thread {_simThreadId}.");
        }
    }

    private void ApplyCreateKinetic(CharacterEntity entity)
    {
        AssertSimulationThread();
        _logger.Debug("CreateKineticEntity Character {entityId}", entity.EntityId);
        var pose = new RigidPose { Position = entity.Position, Orientation = ToBodyOrientation(entity.Orientation) };
        AssetCompoundKey key = GetCharacterPoseAsset(entity);
        var shape = GetAssetShape(key);
        var body = Simulation.Bodies.Add(BodyDescription.CreateKinematic(pose, shape, -1));
        _bodyToEntityId[body] = entity.EntityId;
        _entityIdToBody[entity.EntityId] = body;
    }

    private void ApplyCreateDynamic(CharacterEntity entity)
    {
        AssertSimulationThread();
        float mass = entity.GetMass;
        _logger.Debug("CreateDynamicEntity Character {entityId} mass={mass}", entity.EntityId, mass);
        var pose = new RigidPose { Position = entity.Position, Orientation = ToBodyOrientation(entity.Orientation) };
        AssetCompoundKey key = GetCharacterPoseAsset(entity);
        var shape = GetAssetShape(key);
        if (shape.Equals(_fallbackShape))
        {
            shape = GetBodySizeShape(entity.BodySize);
        }

        var body = Simulation.Bodies.Add(BodyDescription.CreateKinematic(pose, shape, -1));
        _bodyToEntityId[body] = entity.EntityId;
        _entityIdToBody[entity.EntityId] = body;

        var size = entity.BodySize;
        var inertia = ComputeNpcInertia(mass);
        var mover = Simulation.Bodies.Add(BodyDescription.CreateDynamic(pose, inertia, new CollidableDescription(MoverShape(size.Radius, size.Height), 0.1f), 0.1f));
        _moverBodies[entity.EntityId] = mover;
        _moverToEntity[mover] = entity.EntityId;
        _logger.Debug("CreateDynamicEntity Character {entityId} moves with radius {Radius} height {Height}", entity.EntityId, size.Radius, size.Height);
    }

    private ulong? EntityOfBody(BodyHandle body)
    {
        if (_moverToEntity.TryGetValue(body, out var moverEntity))
        {
            return moverEntity;
        }

        return _bodyToEntityId.TryGetValue(body, out var entityId) ? entityId : null;
    }

    private void ApplyStartVehicleCoast(VehicleEntity vehicle)
    {
        AssertSimulationThread();
        if (_coastingVehicles.ContainsKey(vehicle.EntityId) || !_entityIdToBody.TryGetValue(vehicle.EntityId, out var hitBody))
        {
            return;
        }

        var hit = Simulation.Bodies[hitBody];
        Simulation.Shapes.UpdateBounds(RigidPose.Identity, hit.Collidable.Shape, out var bounds);
        var start = hit.Pose.Position;
        var below = SegmentRayCast(start, start - new Vector3(0f, 0f, _vehicleMaxRideHeight), vehicle.EntityId, ignoreNpcs: true, passThrough: _entityIdToBody.Keys);
        var rideHeight = below.Hit ? below.T : MathF.Max(0f, -bounds.Min.Z);
        var top = MathF.Max(bounds.Max.Z, 0.5f);
        var size = new Vector3(MathF.Max(bounds.Max.X - bounds.Min.X, 0.5f), MathF.Max(bounds.Max.Y - bounds.Min.Y, 0.5f), top + rideHeight);
        var box = Simulation.Shapes.Add(new Box(size.X, size.Y, size.Z));
        BufferPool.Take<CompoundChild>(1, out var children);
        children[0] = new CompoundChild
        {
            ShapeIndex = box,
            LocalPosition = new Vector3((bounds.Min.X + bounds.Max.X) / 2f, (bounds.Min.Y + bounds.Max.Y) / 2f, (top - rideHeight) / 2f),
            LocalOrientation = Quaternion.Identity,
        };
        var shape = Simulation.Shapes.Add(new Compound(children));
        var inertia = new BodyInertia { InverseMass = 1f / _vehicleCoastMass };
        var description = BodyDescription.CreateDynamic(hit.Pose, new BodyVelocity(vehicle.Velocity), inertia, new CollidableDescription(shape, 0.1f), 0.01f);
        var mover = Simulation.Bodies.Add(description);
        _moverBodies[vehicle.EntityId] = mover;
        _moverToEntity[mover] = vehicle.EntityId;
        _coastingVehicles[vehicle.EntityId] = new VehicleCoastState
        {
            Vehicle = vehicle,
            Shape = shape,
            Box = box,
            RideHeight = rideHeight,
            FootprintMin = new Vector2(bounds.Min.X, bounds.Min.Y) * _vehicleFootprintInset,
            FootprintMax = new Vector2(bounds.Max.X, bounds.Max.Y) * _vehicleFootprintInset,
        };
        _logger.Debug("Vehicle {Entity} coasts from {Position} at {Velocity}, riding {RideHeight} m up", vehicle.EntityId, hit.Pose.Position, vehicle.Velocity, rideHeight);
    }

    private void ApplyStopVehicleCoast(ulong entityId)
    {
        AssertSimulationThread();
        if (!_coastingVehicles.Remove(entityId, out var state))
        {
            return;
        }

        if (_moverBodies.Remove(entityId, out var mover))
        {
            _moverToEntity.Remove(mover);
            Simulation.Bodies.Remove(mover);
        }

        Simulation.Shapes.Remove(state.Shape);
        Simulation.Shapes.Remove(state.Box);
        _logger.Debug("Vehicle {Entity} stops coasting", entityId);
    }

    private void ApplyVehicleCoast(float dt)
    {
        foreach (var (entityId, state) in _coastingVehicles)
        {
            if (!_moverBodies.TryGetValue(entityId, out var mover))
            {
                continue;
            }

            var body = Simulation.Bodies[mover];
            var position = body.Pose.Position;
            var ground = SegmentRayCast(position + new Vector3(0f, 0f, _vehicleGroundProbe), position - new Vector3(0f, 0f, state.RideHeight + _vehicleGroundProbe), entityId, ignoreNpcs: true, passThrough: _entityIdToBody.Keys);
            state.Grounded = ground.Hit;
            body.Velocity.Angular = Vector3.Zero;
            var up = VehicleGroundNormal(entityId, state, body.Pose, ground);
            body.Pose.Orientation = Upright(body.Pose.Orientation, up, 1f - MathF.Exp(-_vehicleUprightRate * dt));
            if (state.Grounded)
            {
                var keep = MathF.Exp(-_vehicleCoastDamping * dt);
                var velocity = body.Velocity.Linear;
                body.Velocity.Linear = new Vector3(velocity.X * keep, velocity.Y * keep, velocity.Z);
            }

            body.Awake = true;
        }
    }

    private Vector3 VehicleGroundNormal(ulong entityId, VehicleCoastState state, RigidPose pose, SegmentRaycastHit centre)
    {
        var min = state.FootprintMin;
        var max = state.FootprintMax;
        var reach = MathF.Max(max.X - min.X, max.Y - min.Y) * 0.5f;
        Span<Vector2> corners = [new(min.X, min.Y), new(max.X, min.Y), new(max.X, max.Y), new(min.X, max.Y)];
        Span<Vector3> points = stackalloc Vector3[4];
        Span<bool> hits = stackalloc bool[4];
        var count = 0;
        for (var i = 0; i < 4; i++)
        {
            var corner = pose.Position + Vector3.Transform(new Vector3(corners[i], 0f), pose.Orientation);
            var from = new Vector3(corner.X, corner.Y, pose.Position.Z + reach + _vehicleGroundProbe);
            var to = new Vector3(corner.X, corner.Y, pose.Position.Z - state.RideHeight - _vehicleGroundProbe - reach);
            var hit = SegmentRayCast(from, to, entityId, ignoreNpcs: true, passThrough: _entityIdToBody.Keys);
            hits[i] = hit.Hit;
            points[i] = hit.HitPosition;
            count += hit.Hit ? 1 : 0;
        }

        var normal = Vector3.Zero;
        if (count == 4)
        {
            normal = Vector3.Cross(points[2] - points[0], points[3] - points[1]);
        }
        else if (count == 3)
        {
            var missing = hits.IndexOf(false);
            var a = points[(missing + 1) % 4];
            var b = points[(missing + 2) % 4];
            var c = points[(missing + 3) % 4];
            normal = Vector3.Cross(b - a, c - a);
        }
        else if (centre.Hit)
        {
            normal = centre.Normal;
        }

        if (normal.LengthSquared() <= 1e-6f)
        {
            return Vector3.UnitZ;
        }

        normal = Vector3.Normalize(normal.Z < 0f ? -normal : normal);
        return normal.Z < _vehicleMinGroundNormalZ ? Vector3.UnitZ : normal;
    }

    private void SyncCoastingVehicles(ulong currentTime)
    {
        List<VehicleEntity>? settled = null;
        foreach (var (entityId, state) in _coastingVehicles)
        {
            if (!_moverBodies.TryGetValue(entityId, out var mover))
            {
                continue;
            }

            var body = Simulation.Bodies[mover];
            var vehicle = state.Vehicle;
            vehicle.Velocity = body.Velocity.Linear;
            vehicle.SetPoseData(new AeroMessages.GSS.Vehicle.Command.MovementInput
            {
                Position = body.Pose.Position,
                Rotation = Quaternion.Normalize(Quaternion.Inverse(body.Pose.Orientation)),
                Direction = vehicle.AimDirection,
                MovementState = (ushort)vehicle.MovementState,
                Time = (uint)currentTime,
            });
            FollowMover(entityId, mover);

            if (state.Grounded && body.Velocity.Linear.Length() < _vehicleSettleSpeed)
            {
                state.SettledSeconds += TimeStepSeconds;
                if (state.SettledSeconds >= _vehicleSettleSeconds)
                {
                    (settled ??= []).Add(vehicle);
                }
            }
            else
            {
                state.SettledSeconds = 0f;
            }
        }

        if (settled != null)
        {
            foreach (var vehicle in settled)
            {
                ApplyStopVehicleCoast(vehicle.EntityId);
            }
        }
    }

    private TypedIndex MoverShape(float radius, float height)
    {
        radius = MathF.Max(radius, 0.05f);
        height = MathF.Max(height, radius * 2f);
        if (_moverShapes.TryGetValue((radius, height), out var cached))
        {
            return cached;
        }

        QuaternionEx.GetQuaternionBetweenNormalizedVectors(Vector3.UnitY, Vector3.UnitZ, out Quaternion rotateYToZ);
        var capsule = Simulation.Shapes.Add(new Capsule(radius, height - (radius * 2f)));
        BufferPool.Take<CompoundChild>(1, out var children);
        children[0] = new CompoundChild { ShapeIndex = capsule, LocalPosition = new Vector3(0f, 0f, height / 2f), LocalOrientation = rotateYToZ };
        var shape = Simulation.Shapes.Add(new Compound(children));
        _moverShapes[(radius, height)] = shape;
        return shape;
    }

    private bool TryGetMovingBody(ulong entityId, out BodyHandle bodyHandle)
    {
        return _moverBodies.TryGetValue(entityId, out bodyHandle) || _entityIdToBody.TryGetValue(entityId, out bodyHandle);
    }

    private void FollowMover(ulong entityId, BodyHandle mover)
    {
        if (!_entityIdToBody.TryGetValue(entityId, out var hitBody))
        {
            return;
        }

        var moverPose = Simulation.Bodies[mover].Pose;
        var body = Simulation.Bodies[hitBody];
        body.Pose.Position = moverPose.Position;
        body.Pose.Orientation = moverPose.Orientation;
        body.UpdateBounds();
    }

    private void ApplyCreateKinetic(BaseEntity entity)
    {
        AssertSimulationThread();
        _logger.Debug("CreateKineticEntity Base {entityId}", entity.EntityId);
        var assetId = entity.Collision.HitboxCollisionId;
        var offset = Vector3.Zero;
        var scale = entity.Collision.Scale;
        var pose = new RigidPose { Position = entity.Position, Orientation = ToBodyOrientation(entity.Orientation) };
        var key = new AssetCompoundKey(assetId, offset, scale);
        var shape = GetAssetShape(key);
        var body = Simulation.Bodies.Add(BodyDescription.CreateKinematic(pose, shape, -1));
        _bodyToEntityId[body] = entity.EntityId;
        _entityIdToBody[entity.EntityId] = body;
    }

    private void ApplyUpdate(CharacterEntity entity)
    {
        AssertSimulationThread();

        if (!_entityIdToBody.TryGetValue(entity.EntityId, out var bodyHandle))
        {
            return;
        }

        var body = Simulation.Bodies[bodyHandle];

        // Dynamic NPC bodies are integrated by the engine and steered via velocity; do not teleport their pose.
        // (Players are kinematic and keep the existing relay behavior below.)
        if (!body.Kinematic || _moverBodies.ContainsKey(entity.EntityId))
        {
            return;
        }

        ref var currentPose = ref body.Pose;
        var currentShape = body.Collidable.Shape;
        AssetCompoundKey key = GetCharacterPoseAsset(entity);
        var shape = GetAssetShape(key);

        var orientation = ToBodyOrientation(entity.Orientation);
        if (currentPose.Position != entity.Position || currentPose.Orientation != orientation || currentShape != shape)
        {
            body.Awake = true;
            body.SetShape(shape);
            currentPose.Position = entity.Position;
            currentPose.Orientation = orientation;
        }
    }

    private void ApplyUpdate(BaseEntity entity)
    {
        AssertSimulationThread();

        if (!_entityIdToBody.TryGetValue(entity.EntityId, out var bodyHandle))
        {
            return;
        }

        var body = Simulation.Bodies[bodyHandle];
        var currentPose = body.Pose;

        var orientation = ToBodyOrientation(entity.Orientation);
        if (currentPose.Position != entity.Position || currentPose.Orientation != orientation)
        {
            body.Awake = true;

            ref var pose = ref body.Pose;
            pose.Position = entity.Position;
            pose.Orientation = orientation;
        }
    }

    private void ApplyRemove(IEntity entity)
    {
        AssertSimulationThread();

        if (!_entityIdToBody.TryGetValue(entity.EntityId, out var bodyHandle))
        {
            // Every entity removal is queued, including the many that never had a body.
            _logger.Verbose("RemoveEntity for {entity} found no body", entity.ToString());
            return;
        }

        _entityIdToBody.Remove(entity.EntityId);
        _bodyToEntityId.Remove(bodyHandle);
        _npcEntityIds.Remove(entity.EntityId);
        _hitboxlessEntityIds.Remove(entity.EntityId);
        _unhittableStateEntityIds.Remove(entity.EntityId);
        _unhittableSince.Remove(entity.EntityId);
        _npcHover.Remove(entity.EntityId);
        _npcMotors.Remove(entity.EntityId);
        Simulation.Bodies.Remove(bodyHandle);
        if (_moverBodies.Remove(entity.EntityId, out var mover))
        {
            _moverToEntity.Remove(mover);
            Simulation.Bodies.Remove(mover);
        }

        _coastingVehicles.Remove(entity.EntityId);
    }

    private bool BecameUnhittableAfter(ulong entityId, uint shotTime)
    {
        return shotTime != 0 && _unhittableSince.TryGetValue(entityId, out var since) && ShardTime.After(since, shotTime);
    }

    private HashSet<BodyHandle>? BodiesOf(IReadOnlyCollection<ulong>? entityIds)
    {
        if (entityIds == null || entityIds.Count == 0)
        {
            return null;
        }

        var bodies = new HashSet<BodyHandle>();
        foreach (var entityId in entityIds)
        {
            if (_entityIdToBody.TryGetValue(entityId, out var body))
            {
                bodies.Add(body);
            }
        }

        return bodies;
    }

    private (Vector3 Position, Vector3 Normal) CatchAllEntry(SegmentRaycastHit hit, Vector3 posePosition)
    {
        if (hit.RayDirection == Vector3.Zero || !_movement.TryGetCharacter(hit.HitEntityId, out var character) || character.Collision == null || CatchAllCylinder(character) is not { } cylinder)
        {
            return (hit.HitPosition, hit.Normal);
        }

        var scale = character.Collision.Scale > 0f ? character.Collision.Scale : 1f;
        var center = posePosition + (cylinder.Origin * scale);
        var radius = (cylinder.Radius * scale) + _catchAllMarkerMargin;
        var halfHeight = (cylinder.HalfHeight * scale) + _catchAllMarkerMargin;
        if (!RayVerticalCylinder(hit.RayOrigin, hit.RayDirection, center, radius, halfHeight, out var t) || t <= 0f)
        {
            return (hit.HitPosition, hit.Normal);
        }

        var position = hit.RayOrigin + (hit.RayDirection * t);
        var local = position - center;
        var normal = MathF.Abs(local.Z) >= halfHeight - 0.001f
            ? new Vector3(0f, 0f, MathF.Sign(local.Z))
            : Vector3.Normalize(new Vector3(local.X, local.Y, 0f));
        return (position, normal);
    }

    private List<(Vector3 Origin, float Radius, float HalfHeight)> PoseCylinders(CharacterEntity character)
    {
        var collisionId = GetCharacterPoseAsset(character).AssetId;
        if (_poseCylinders.TryGetValue(collisionId, out var cached))
        {
            return cached;
        }

        var cylinders = new List<(Vector3, float, float)>();
        if (PoseLoader.TryLoad(collisionId.ToString("D8"), out var poseDef) && poseDef != null)
        {
            foreach (var shape in poseDef.Shapes.Values)
            {
                if (shape.Flags.NpcWarning || shape.Flags.NpcQueryOnly || shape.Flags.IgnoreProjectiles)
                {
                    continue;
                }

                if (shape is PoseLoader.PoseData.CylinderShapeDef cylinder)
                {
                    cylinders.Add((cylinder.Origin, cylinder.Radius, cylinder.Height / 2f));
                }
                else if (shape is PoseLoader.PoseData.SphereShapeDef sphere)
                {
                    cylinders.Add((sphere.Origin, sphere.Radius, -1f));
                }
            }
        }

        _poseCylinders[collisionId] = cylinders;
        return cylinders;
    }

    private (Vector3 Origin, float Radius, float HalfHeight)? CatchAllCylinder(CharacterEntity character)
    {
        var collisionId = GetCharacterPoseAsset(character).AssetId;
        if (_catchAllCylinders.TryGetValue(collisionId, out var cached))
        {
            return cached;
        }

        (Vector3, float, float)? cylinder = null;
        if (PoseLoader.TryLoad(collisionId.ToString("D8"), out var poseDef) && poseDef != null
            && poseDef.Shapes.TryGetValue("CatchAll", out var shapeDef) && shapeDef is PoseLoader.PoseData.CylinderShapeDef catchAll)
        {
            cylinder = (catchAll.Origin, catchAll.Radius, catchAll.Height / 2f);
        }
        else if (poseDef?.Shapes.TryGetValue("CatchAll", out var hkxDef) == true && hkxDef is PoseLoader.PoseData.HKXShapeDef hkx)
        {
            cylinder = HkxCatchAllCylinder(hkx);
        }

        _catchAllCylinders[collisionId] = cylinder;
        return cylinder;
    }

    private (Vector3 Origin, float Radius, float HalfHeight)? HkxCatchAllCylinder(PoseLoader.PoseData.HKXShapeDef hkx)
    {
        var statics = LoadRigidBody(hkx.Filename);
        if (statics.Length == 0)
        {
            return null;
        }

        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var stat in statics)
        {
            Simulation.Shapes.UpdateBounds(stat.Pose, stat.Shape, out var bounds);
            min = Vector3.Min(min, bounds.Min);
            max = Vector3.Max(max, bounds.Max);
        }

        var half = (max - min) / 2f;
        return (hkx.Origin + ((min + max) / 2f), MathF.Max(half.X, half.Y), half.Z);
    }

    private bool TryPickReportedChild(TypedIndex shape, uint reportedMaterial, out int childIndex)
    {
        childIndex = -1;
        if (!_poseCompoundData.TryGetValue(shape, out var poseData))
        {
            return false;
        }

        var wantCrit = SDBInterface.GetPhysicsMaterial(reportedMaterial)?.IsCritHit == 1;
        foreach (var (index, data) in poseData)
        {
            if (data.Material == reportedMaterial)
            {
                childIndex = index;
                return true;
            }

            var crit = data.ShapeFlags.Headshot || SDBInterface.GetPhysicsMaterial((uint)data.Material)?.IsCritHit == 1;
            if (crit == wantCrit && childIndex < 0)
            {
                childIndex = index;
            }
        }

        if (childIndex < 0 && poseData.Count > 0)
        {
            childIndex = System.Linq.Enumerable.Min(poseData.Keys);
        }

        return childIndex >= 0;
    }

    private ActivePoseShapeData ResolveReportedShape(CollidableReference collidable, SegmentRaycastHit hit, ActivePoseShapeData serverShape, uint reportedMaterial)
    {
        var shape = Simulation.Bodies[collidable.BodyHandle].Collidable.Shape;
        if (!_poseCompoundData.TryGetValue(shape, out var poseData))
        {
            return serverShape;
        }

        ActivePoseShapeData? match = null;
        foreach (var (_, data) in poseData)
        {
            if (data.Material == reportedMaterial && (match == null || (IsRagdollCrit(data) && !IsRagdollCrit(match.Value))))
            {
                match = data;
            }
        }

        if (match is { } reported)
        {
            _logger.Debug("Reported hit material {Material} moves the hit from {ServerShape} to {ReportedShape}", reportedMaterial, serverShape.Name, reported.Name);
            return reported;
        }

        if (IsRagdollCrit(serverShape) && hit.SurfaceChildIndex != hit.ChildIndex && poseData.TryGetValue(hit.SurfaceChildIndex, out var surface))
        {
            _logger.Debug("Reported hit material {Material} is not on {ServerShape}, falling back to {SurfaceShape}", reportedMaterial, serverShape.Name, surface.Name);
            return surface;
        }

        return serverShape;
    }

    private void PreferRagdollCritChild(ref SegmentRaycastHit hit, Vector3 from, Vector3 direction, float distance)
    {
        var body = Simulation.Bodies[hit.Collidable.BodyHandle];
        var shape = body.Collidable.Shape;
        if (shape.Type != Compound.TypeId || !_poseCompoundData.TryGetValue(shape, out var poseData))
        {
            return;
        }

        if (poseData.TryGetValue(hit.ChildIndex, out var current) && IsRagdollCrit(current))
        {
            return;
        }

        ref var compound = ref Simulation.Shapes.GetShape<Compound>(shape.Index);
        var bodyPose = body.Pose;
        var limit = MathF.Min(distance, hit.T + _ragdollCritDepth);
        var bestT = float.MaxValue;
        var bestChild = -1;
        var bestNormal = Vector3.Zero;
        for (var i = 0; i < compound.ChildCount; i++)
        {
            if (!poseData.TryGetValue(i, out var data) || !IsRagdollCrit(data))
            {
                continue;
            }

            ref var child = ref compound.Children[i];
            var childPose = new RigidPose(bodyPose.Position + Vector3.Transform(child.LocalPosition, bodyPose.Orientation), Quaternion.Concatenate(child.LocalOrientation, bodyPose.Orientation));
            if (TryRayTestConvex(child.ShapeIndex, childPose, from, direction, out var t, out var normal) && t >= 0f && t <= limit && t < bestT)
            {
                bestT = t;
                bestChild = i;
                bestNormal = normal;
            }
        }

        if (bestChild >= 0)
        {
            hit.T = bestT;
            hit.HitPosition = from + (direction * bestT);
            hit.Normal = bestNormal;
            hit.ChildIndex = bestChild;
        }
    }

    private bool TryRayTestConvex(TypedIndex index, in RigidPose pose, Vector3 origin, Vector3 direction, out float t, out Vector3 normal)
    {
        t = 0f;
        normal = Vector3.Zero;
        var shapes = Simulation.Shapes;
        if (index.Type == Sphere.TypeId)
        {
            return shapes.GetShape<Sphere>(index.Index).RayTest(pose, origin, direction, out t, out normal);
        }

        if (index.Type == Capsule.TypeId)
        {
            return shapes.GetShape<Capsule>(index.Index).RayTest(pose, origin, direction, out t, out normal);
        }

        if (index.Type == Box.TypeId)
        {
            return shapes.GetShape<Box>(index.Index).RayTest(pose, origin, direction, out t, out normal);
        }

        if (index.Type == Cylinder.TypeId)
        {
            return shapes.GetShape<Cylinder>(index.Index).RayTest(pose, origin, direction, out t, out normal);
        }

        if (index.Type == ConvexHull.TypeId)
        {
            return shapes.GetShape<ConvexHull>(index.Index).RayTest(pose, origin, direction, out t, out normal);
        }

        return false;
    }

    private bool TryEmitDirectHit(CharacterEntity source, uint trace, SegmentRaycastHit hit, int damageAmount, byte damageType, bool isAbilityProjectile, bool dealDamage = true, float headshotMult = 1f, uint reportedMaterial = 0)
    {
        var collidable = hit.Collidable;
        var childIndex = hit.ChildIndex;
        var hitPosition = hit.HitPosition;
        var hitEntityId = hit.HitEntityId;
        AssertSimulationThread();

        // Both players (kinematic) and NPCs (dynamic) use pose-based hit detection.
        if (collidable.Mobility != CollidableMobility.Kinematic && collidable.Mobility != CollidableMobility.Dynamic)
        {
            return false;
        }

        var testedPose = hit.HasTestedBodyPose ? hit.TestedBodyPose : Simulation.Bodies[collidable.BodyHandle].Pose;
        if (DebugProjectileHitCallbacks is { } debugCallbacks)
        {
            var (markerPosition, markerNormal) = CatchAllEntry(hit, testedPose.Position);
            debugCallbacks.SendDebugProjectilePoseHit(source, trace, markerPosition, markerNormal, hitEntityId, testedPose.Position, Quaternion.Inverse(testedPose.Orientation));
        }

        if (hitEntityId == 0)
        {
            return false;
        }

        if (!TryGetActivePoseShapeData(collidable, childIndex, out var poseShapeData))
        {
            return false;
        }

        if (reportedMaterial != 0 && poseShapeData.Material != reportedMaterial)
        {
            poseShapeData = ResolveReportedShape(collidable, hit, poseShapeData, reportedMaterial);
        }

        var physicsMaterial = SDBInterface.GetPhysicsMaterial((uint)poseShapeData.Material);

        var headshot = poseShapeData.ShapeFlags.Headshot;
        var crit = physicsMaterial?.IsCritHit == 1;
        var damageMod = poseShapeData.DamageMod;

        _logger.Debug("ProjectileSim Impact on {ShapeName} (headshot={Headshot}, crit={Crit}, damageMod={DamageMod})", poseShapeData.Name, headshot, crit, damageMod);
        if (!dealDamage)
        {
            return true;
        }

        _eventBus.Enqueue(new ProjectileHitEvent(poseShapeData.Name, hitEntityId, damageAmount, source.EntityId, headshot, crit, damageType, damageMod, isAbilityProjectile, HeadshotMult: headshotMult, HitMaterial: (uint)poseShapeData.Material));
        return true;
    }

    private void EmitGenericProjectileHit(ulong targetId, int damageAmount, byte damageType, ulong sourceId, bool isAbilityProjectile, bool isSplash)
    {
        if (damageAmount <= 0)
        {
            return;
        }

        _eventBus.Enqueue(new ProjectileHitEvent("body", targetId, damageAmount, sourceId, false, false, damageType, -1f, isAbilityProjectile, isSplash));
    }

    /// <summary>
    ///     Inertia for a steered NPC body. Keeps the translational mass (so gravity and contact response push it)
    ///     but zeroes the inverse inertia tensor, giving the body infinite rotational inertia. The result is a
    ///     body that can translate and fall but can never tip over or acquire angular momentum from ground
    ///     contact — it is only ever rotated explicitly via <see cref="SetNpcSteering" />.
    /// </summary>
    /// <param name="mass">The body's translational mass.</param>
    /// <returns>The inertia for a steered NPC body (finite mass, infinite rotational inertia).</returns>
    private BodyInertia ComputeNpcInertia(float mass)
    {
        return new BodyInertia { InverseMass = mass > 0f ? 1f / mass : 0f };
    }

    private void ApplyNpcHover(float dt)
    {
        foreach (var (entityId, height) in _npcHover)
        {
            if (!TryGetMovingBody(entityId, out var bodyHandle))
            {
                continue;
            }

            var body = Simulation.Bodies[bodyHandle];
            if (body.Kinematic)
            {
                continue;
            }

            var position = body.Pose.Position;
            var hit = SegmentRayCast(position + new Vector3(0f, 0f, 0.05f), position - new Vector3(0f, 0f, height + _hoverProbeDepth), entityId, ignoreNpcs: true);
            var ground = hit.Hit ? hit.HitPosition.Z : float.MinValue;
            var level = new Vector3(body.Velocity.Linear.X, body.Velocity.Linear.Y, 0f);
            var speed = level.Length();
            if (speed > _hoverLookAheadMinSpeed)
            {
                var ahead = position + (level / speed * (_hoverLookAheadDistance + (speed * _hoverLookAheadSeconds)));
                var aheadHit = SegmentRayCast(ahead + new Vector3(0f, 0f, _hoverLookAheadRise), ahead - new Vector3(0f, 0f, height + _hoverProbeDepth), entityId, ignoreNpcs: true);
                if (aheadHit.Hit && aheadHit.Normal.Z > 0f)
                {
                    ground = MathF.Max(ground, aheadHit.HitPosition.Z);
                }
            }

            if (ground == float.MinValue)
            {
                continue;
            }

            var error = ground + height - position.Z;
            var verticalSpeed = Math.Clamp(error * _hoverStiffness, -_hoverMaxSpeed, _hoverMaxSpeed);
            body.Velocity.Linear.Z = verticalSpeed - (_gravityVector.Z * dt);
            body.Awake = true;
        }
    }

    private void ApplyNpcMotors(float dt)
    {
        foreach (var pair in _npcMotors)
        {
            if (!pair.Value.Enabled)
            {
                continue;
            }

            if (!TryGetMovingBody(pair.Key, out var bodyHandle))
            {
                continue;
            }

            var body = Simulation.Bodies[bodyHandle];
            if (body.Kinematic)
            {
                continue;
            }

            // A body that was just pushed keeps its knockback velocity for a while instead of having the
            // motor steer it straight back to the AI's desired velocity.
            if (pair.Value.PushRemainingSeconds > 0f)
            {
                pair.Value.PushRemainingSeconds -= dt;
                if (pair.Value.PushRemainingSeconds <= 0f)
                {
                    _logger.Debug("NpcMotor {entityId} push window expired at velocity={Velocity}, resuming toward desired={Desired} maxAcceleration={MaxAcceleration}",
                        pair.Key,
                        body.Velocity.Linear,
                        pair.Value.DesiredVelocity,
                        pair.Value.MaxAcceleration);
                }
            }
            else if (pair.Value.MaxAcceleration > 0f)
            {
                var current = body.Velocity.Linear;
                var desired = new Vector3(pair.Value.DesiredVelocity.X, pair.Value.DesiredVelocity.Y, current.Z);
                var normal = pair.Value.GroundNormal;
                if (pair.Value.Grounded && normal.Z >= pair.Value.WalkableNormalZ)
                {
                    var rise = -((normal.X * desired.X) + (normal.Y * desired.Y)) / normal.Z;
                    if (normal.Z < _npcWalkableNormalZ)
                    {
                        var level = MathF.Sqrt((desired.X * desired.X) + (desired.Y * desired.Y));
                        var along = MathF.Sqrt((level * level) + (rise * rise));
                        if (along > level && along > 0f)
                        {
                            var scale = level / along;
                            desired.X *= scale;
                            desired.Y *= scale;
                            rise *= scale;
                        }
                    }

                    desired.Z = MathF.Max(current.Z, rise);
                }

                if (pair.Value.Lift > 0f)
                {
                    desired.Z = MathF.Max(desired.Z, pair.Value.Lift);
                }
                else if (!pair.Value.Grounded && current.Z > 0f && !_npcHover.ContainsKey(pair.Key))
                {
                    desired.Z = 0f;
                }

                var deltaVelocity = desired - current;
                var maxDeltaVelocity = pair.Value.MaxAcceleration * dt;
                var inverseMass = body.LocalInertia.InverseMass;
                if (inverseMass > 0f)
                {
                    var impulse = ClampLength(deltaVelocity, maxDeltaVelocity) / inverseMass;
                    body.ApplyLinearImpulse(impulse);
                }
            }

            body.Velocity.Angular = Vector3.Zero;
            body.Pose.Orientation = ToBodyOrientation(pair.Value.Orientation);
            body.Awake = true;
        }
    }

    partial void DebugInitialize(bool isDebugPipeClient, uint zoneId);

    partial void InitDebugRenderer();

    private BodyDescription CreateTestBall(Vector3 pos)
    {
        var bulletShape = new Sphere(3f);
        var bulletDescription = BodyDescription.CreateDynamic(new Vector3(), bulletShape.ComputeInertia(100), new(Simulation.Shapes.Add(bulletShape), 0.1f), 0.01f);
        bulletDescription.Pose.Position = pos;
        Simulation.Bodies.Add(bulletDescription);
        return bulletDescription;
    }

    private readonly record struct PhysicsCommand(PhysicsOp Op, IEntity Entity);

    private struct RayHitHandler : IRayHitHandler
    {
        public float T;
        public CollidableReference HitCollidable;
        public bool AvoidSourceBody;
        public BodyHandle SourceBody;
        public bool AvoidSecondBody;
        public BodyHandle SecondBody;
        public bool IgnoreNpcs;
        public bool SkipUnhittable;
        public uint ShotTime;
        public HashSet<BodyHandle>? AvoidBodies;
        public PhysicsEngine? Engine;
        public Vector3 Normal;
        public int ChildIndex;
        public bool ProjectileShapeFlags;
        public bool LineOfSight;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool AllowTest(CollidableReference collidable)
        {
            if (collidable.Mobility != CollidableMobility.Static)
            {
                var bodyHandle = collidable.BodyHandle;
                if (Engine is { } moverEngine && moverEngine.IsMoverBody(bodyHandle))
                {
                    return false;
                }

                if (AvoidSourceBody && bodyHandle.Equals(SourceBody))
                {
                    return false;
                }

                if (AvoidSecondBody && bodyHandle.Equals(SecondBody))
                {
                    return false;
                }

                if (AvoidBodies != null && AvoidBodies.Contains(bodyHandle))
                {
                    return false;
                }

                if (IgnoreNpcs && Engine is { } engine && engine.IsNpcBody(bodyHandle))
                {
                    return false;
                }

                if (SkipUnhittable && Engine is { } hitboxEngine && hitboxEngine.IsUnhittableBody(bodyHandle, ShotTime))
                {
                    return false;
                }
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool AllowTest(CollidableReference collidable, int childIndex)
        {
            if (collidable.Mobility != CollidableMobility.Static)
            {
                var bodyHandle = collidable.BodyHandle;
                if (AvoidSourceBody && bodyHandle.Equals(SourceBody))
                {
                    return false;
                }

                if (AvoidSecondBody && bodyHandle.Equals(SecondBody))
                {
                    return false;
                }

                if (AvoidBodies != null && AvoidBodies.Contains(bodyHandle))
                {
                    return false;
                }

                if (IgnoreNpcs && Engine is { } engine && engine.IsNpcBody(bodyHandle))
                {
                    return false;
                }

                if (SkipUnhittable && Engine is { } hitboxEngine && hitboxEngine.IsUnhittableBody(bodyHandle, ShotTime))
                {
                    return false;
                }
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void OnRayHit(in RayData ray, ref float maximumT, float t, Vector3 normal, CollidableReference collidable, int childIndex)
        {
            if (ProjectileShapeFlags && Engine is { } engine && engine.ProjectilePassesShape(collidable, childIndex, t))
            {
                return;
            }

            if (LineOfSight && Engine is { } sightEngine && sightEngine.IsTransparentShape(collidable, childIndex))
            {
                return;
            }

            maximumT = t;
            T = t;
            HitCollidable = collidable;
            Normal = normal;
            ChildIndex = childIndex;
        }
    }

    private struct StaticOnlyRayHitHandler : IRayHitHandler
    {
        public float T;
        public bool Hit;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool AllowTest(CollidableReference collidable)
            => collidable.Mobility == CollidableMobility.Static;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool AllowTest(CollidableReference collidable, int childIndex)
            => collidable.Mobility == CollidableMobility.Static;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void OnRayHit(in RayData ray, ref float maximumT, float t, Vector3 normal, CollidableReference collidable, int childIndex)
        {
            maximumT = t;
            T = t;
            Hit = true;
        }
    }

    private struct EntitySphereEnumerator : IBreakableForEach<CollidableReference>
    {
        public Vector3 Center;
        public float Radius;
        public ulong IgnoreEntityId;
        public BodyHandle IgnoreBody;
        public bool HasIgnoreBody;
        public PhysicsEngine Engine;
        public List<ulong> Results;
        public HashSet<ulong> Seen;

        public bool LoopBody(CollidableReference collidable)
        {
            if (collidable.Mobility == CollidableMobility.Static)
            {
                return true;
            }

            var bodyHandle = collidable.BodyHandle;
            if (HasIgnoreBody && bodyHandle.Equals(IgnoreBody))
            {
                return true;
            }

            if (!Engine._bodyToEntityId.TryGetValue(bodyHandle, out var entityId))
            {
                return true;
            }

            if (entityId == IgnoreEntityId || !Seen.Add(entityId))
            {
                return true;
            }

            var body = Engine.Simulation.Bodies[bodyHandle];
            var shape = body.Collidable.Shape;
            if (!shape.Exists)
            {
                return true;
            }

            Engine.Simulation.Shapes[shape.Type].ComputeBounds(shape.Index, body.Pose, out var min, out var max);
            if (SphereIntersectsAabb(Center, Radius, min, max))
            {
                Results.Add(entityId);
            }

            return true;
        }
    }

    /// <summary>
    ///     Collects the entities touched by the swept volume queries. Statics are skipped because they are
    ///     level geometry rather than targets, and an entity is reported once however many of its compound
    ///     children the volume happens to cross.
    /// </summary>
    private struct SweepEntityHitHandler : ISweepHitHandler
    {
        public PhysicsEngine Engine;
        public ulong IgnoreEntityId;
        public List<ulong> Results;
        public HashSet<ulong> Seen;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool AllowTest(CollidableReference collidable)
        {
            return collidable.Mobility != CollidableMobility.Static;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool AllowTest(CollidableReference collidable, int childIndex)
        {
            return true;
        }

        public void OnHit(ref float maximumT, float t, Vector3 hitLocation, Vector3 hitNormal, CollidableReference collidable)
        {
            RecordHit(collidable);
        }

        public void OnHitAtZeroT(ref float maximumT, CollidableReference collidable)
        {
            RecordHit(collidable);
        }

        private readonly void RecordHit(CollidableReference collidable)
        {
            if (!Engine._bodyToEntityId.TryGetValue(collidable.BodyHandle, out var entityId))
            {
                return;
            }

            if (entityId == IgnoreEntityId || !Seen.Add(entityId))
            {
                return;
            }

            Results.Add(entityId);
        }
    }

    private sealed class VehicleCoastState
    {
        public required VehicleEntity Vehicle;
        public TypedIndex Shape;
        public TypedIndex Box;
        public bool Grounded;
        public float SettledSeconds;
        public float RideHeight;
        public Vector2 FootprintMin;
        public Vector2 FootprintMax;
    }

    private sealed class NpcMotorState
    {
        public Vector3 DesiredVelocity;
        public float MaxAcceleration;
        public Quaternion Orientation;
        public bool Enabled;
        public bool Grounded;
        public Vector3 GroundNormal = Vector3.UnitZ;
        public float WalkableNormalZ = _npcWalkableNormalZ;
        public float Lift;
        public float RestFriction = _npcRestFriction;

        /// <summary>
        ///     Seconds of external push still being honoured. While this runs the motor skips its velocity
        ///     correction so the AI does not instantly cancel out a knockback, but keeps driving the pose.
        /// </summary>
        public float PushRemainingSeconds;
    }
}
