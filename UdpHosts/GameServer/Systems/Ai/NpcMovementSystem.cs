#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using DotRecast.Detour.Crowd;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Entities.Deployable;
using GameServer.Entities.Vehicle;
using GameServer.Navigation;
using GameServer.Physics;
using GameServer.Systems.Ai.Behavior;
using GameServer.Systems.SystemEvents;
using Serilog;
using Serilog.Events;
using Shared.Collision.Navigation;

namespace GameServer.Systems.Ai;

/// <summary>
///     Drives NPC steering each shard tick. Runs after the physics step so it can read the physics-synced
///     pose back from each dynamic body and publish a new desired velocity. The physics engine applies a bounded
///     impulse toward that velocity during the next fixed timestep, so gravity and external knockback impulses
///     are not overwritten.
/// </summary>
public sealed class NpcMovementSystem
{
    // Default leash radius for follow mode (world units, horizontal). Used when a caller omits an explicit radius.
    public const float FollowDefaultRadius = 10f;

    // Default wander radius when a caller omits one (world units, horizontal).
    public const float WanderDefaultRadius = 15f;

    private const float _repathInterval = 1.0f;
    private const float _tilePrefetchRadius = 128f;
    private const float _goalMoveTolerance = 0.5f;
    private const float _airControlMultiplier = 0.25f;
    private const int _stepAssistControlTicks = 10;
    private const float _stepProbeBeyondBody = 0.2f;
    private const float _stepProbeAbove = 0.3f;
    private const float _stepTolerance = 0.1f;
    private const float _obstacleCellSize = 16f;
    private const float _obstacleReach = 10f;
    private const float _walkMinSpeed = 0.5f; // horizontal speed below which a grounded NPC reads Standing, at/above reads Walking
    private const float _timeToTopSpeed = 0.25f;
    private const float _brakeAccelerationMultiplier = 1.5f;
    private const float _groundProbeRange = 0.5f;
    private const float _hoverProbeSlack = 1f;
    // A level body rests on its uphill edge, its center sits radius * tan(slope) above the ground, 0.7 covers up to 35°.
    private const float _groundProbeRangePerBodyRadius = 0.7f;
    private const float _climberProbeRangePerBodyRadius = 3f;
    private const float _climberLedgeProbeDistance = 0.4f;
    private const float _climberLedgeProbeUp = 2.5f;
    private const float _climberMaxLedge = 2.3f;
    private const float _minStepLift = 0.1f;

    // How still a body without ground under its probe has to be, and for how long, to count as standing on something
    private const float _supportedMaxFallSpeed = 0.1f;
    private const float _supportedDelay = 0.3f;

    // Biped traverse assist: small ledges are climbed; gaps are left to the navmesh, which routes around them.
    // Do not add a Z-velocity "hop" for stalled bipeds: when the ahead-ground probe misses, the hop re-fires as its
    // cooldown cycles and the Z-velocity additions compound, launching the biped ~30ft into the air.
    private const float _bipedMaxStepHeight = 0.8f;
    private const float _bipedStepProbeDown = 0.6f;
    private const float _bipedStepClearance = 0.15f;

    // A forward surface must face up at least this much (dot with +Z) to count as a climbable top rather than a wall face.
    private const float _bipedStepMinSurfaceZ = 0.5f;

    // --- Launch watchdog diagnostics ---
    // Flag a biped rising faster than this, or whose per-tick Z-velocity changed by more than this.
    private const float _launchWatchVelZ = 5f;
    private const float _launchWatchVelDelta = 3f;
    private const float _launchLogCooldown = 0.25f;

    private const float _stuckDuration = 0.6f;
    private const float _stuckMinDisplacement = 0.15f;
    private const int _maxRepathAttempts = 3;

    // Horizontal distance at which a crowd-driven NPC counts as having reached its destination. Matches
    // NavMeshPathStrategy's arrival radius so both paths stop in the same place.
    private const float _arrivalRadius = 1.0f;

    // A goal already occupied by other agents cannot also hold this one — the crowd parks it just short and
    // stops. Within this distance, an NPC the crowd has settled counts as arrived. Sized to a couple of agent
    // diameters, which is where a queue at a point actually forms.
    private const float _crowdRestRadius = 2.0f;
    private const float _crowdRestSpeed = 0.1f;
    private const int _parkedTicks = 20;
    private const int _jamTicks = 30;
    private const float _jamDistance = 0.5f;
    private const int _maxYieldTicks = 160;
    private const float _parkedSpeedShare = 0.1f;
    private const int _maxSlotMoves = 2;

    // Movement ticks between steering traces (20 Hz, so 20 ticks is one second per NPC).
    private const int _traceCadence = 20;

    // Local avoidance. The feelers reach past the body by the distance covered in this long, at least the minimum, at about
    // knee height capped for tall creatures. A heading turns in steps until one is free, the side it turned to is kept until
    // the way has been clear for a moment.
    private const float _avoidLookAheadSeconds = 0.6f;
    private const float _avoidMinLookAhead = 1.5f;
    private const float _avoidMaxProbeHeight = 1.5f;
    private const float _avoidStepDegrees = 20f;
    private const int _avoidSteps = 6;
    private const float _avoidForgetSeconds = 1f;

    // The feelers reach at least 0.6 s ahead, so a clear way only needs a look every few ticks
    private const float _avoidRecheckSeconds = 0.15f;
    // The physics' walkable limit (50°), a steeper face is a wall
    private const float _avoidWalkableNormalZ = 0.643f;

    // Stuck: when an NPC hardly moves for a while it walks a short detour off to one side, then plans its path again. The
    // sides alternate between attempts and the angle and length vary, so it doesn't run into the same rock again.
    private const float _detourMinDegrees = 70f;
    private const float _detourMaxDegrees = 130f;
    private const float _detourMinBodies = 2f;
    private const float _detourMaxBodies = 4f;
    private const float _detourMinLength = 3f;
    private const float _detourExtraSeconds = 1f;
    private const int _maxDetours = 6;
    private const float _detourProgress = 5f; // a guess
    private const float _touchMargin = 0.5f;

    // Patrol: horizontal distance at/under which the current waypoint counts as reached (advance to the next).
    private const float _patrolArriveRadius = 2f;

    // Patrol: how far a waypoint is projected onto the navmesh when the route is assigned. A waypoint off the mesh
    // would otherwise be unreachable (the path ends at the nearest on-mesh point but arrival is judged against the raw
    // coordinate), leaving the NPC pressed against the mesh edge and never advancing.
    private const float _patrolSnapRadius = 25f;

    // Wander: random dwell between legs (seconds), and the retry delay when no roam point could be picked.
    private const float _wanderPauseMin = 1.5f;
    private const float _wanderPauseMax = 4f;
    private const float _wanderRetryDelay = 1f;

    // Combat maneuvering: how far a strafe/juke leg steps sideways, the random dwell between legs, the navmesh snap
    // radius for the leg endpoint, and the minimum leg length below which that side is treated as blocked (hold instead
    // of strafing into a wall).
    private const float _strafeLegDistance = 3.5f;
    private const float _strafePauseMin = 2f;
    private const float _strafePauseMax = 4f;
    private const float _maneuverSnapRadius = 6f;
    private const float _strafeMinLeg = 1f;

    // Standoff band hysteresis: only re-approach once the target is this far beyond CombatDist, so a strafe leg that
    // nudges the gap slightly past CombatDist doesn't immediately trigger a full approach (which would drag the NPC in).
    internal const float CombatApproachHysteresis = 1.5f;
    private const float _nestReleaseDistance = 3f;

    // Pets: a moving pet re-plans once the point it follows has drifted this far from the goal it is heading to, so
    // it keeps up with a moving owner instead of arriving at a stale point and stopping.
    private const float _petRegoalDistance = 1.5f;

    // Pets: how far follow and warp points are projected onto the navmesh, and how far below an airborne owner the
    // ground is looked for.
    private const float _petSnapRadius = 4f;
    private const float _petGroundProbe = 150f;

    // Pets: the owner has to stay out of reach this long before the pet warps (a quick jet or jump doesn't count),
    // a height gap this big with a grounded owner counts as out of reach (a cliff the pet can't path up), and after a
    // warp, or a failed one, the pet waits this long before the next.
    private const float _petWarpDelay = 1.5f;
    private const float _petWarpHeight = 15f;
    private const float _petWarpCooldown = 4f;
    private const float _petWarpRetry = 1f;
    private const float _petOwnerSettledSpeed = 2f;

    // Pets: an owner this much higher than the pet is up a ledge or rock, and the pet heads up after it even within its
    // rest radius. A pet trying to reach its owner that gets no closer (by _petStuckProgress) for _petStuckDelay
    // (the path can't climb there, or leads nowhere) warps up to the owner, like the 1962 pets jumping to theirs.
    private const float _petLedgeHeight = 2.5f;
    private const float _petStuckProgress = 0.5f;
    private const float _petStuckDelay = 3f;

    // Pets of a seated owner (vehicle, turret): the pet keeps this much farther off than usual, so it neither stands
    // nor strolls inside the vehicle's body. A vehicle's velocity only updates with its driver's input, so one with no
    // input for this long counts as standing.
    private const float _petSeatClearance = 2.5f;
    private const uint _petVehicleInputStaleMs = 500;

    // Pets: a pet within its rest radius keeps strolling about, pausing _petWanderMin.._petWanderMax seconds between
    // strolls, each to a random spot within this fraction of the rest radius around the owner, at least
    // _petWanderMinFromOwner from the owner and _petWanderMinStep from where it stands.
    private const float _petWanderMin = 0.3f;

    // Pets: an owner faster than this is walking somewhere; a pet farther than its slot + _petAlongSlack walks along.
    private const float _petOwnerWalkingSpeed = 1f;
    private const float _petAlongSlack = 1.5f;
    private const float _petWanderMax = 1.5f;
    private const float _petWanderRadiusFraction = 0.85f;
    private const float _petWanderMinFromOwner = 2f;
    private const float _petWanderMinStep = 3f;
    private const float _petWanderHalfArc = MathF.PI * 0.45f;
    private const float _petWanderSnap = 1f;
    private const float _petWanderRetry = 1.5f;

    // Pets: a resting pet turns to face its owner once its facing is off by more than this.
    private const float _petFaceToleranceDegrees = 45f;

    // Pets: one answering an emote turns to face the emoter squarely.
    private const float _petFaceEmoteToleranceDegrees = 8f;

    private static readonly float _bipedMinNormalZ = MathF.Cos(75f * MathF.PI / 180f);
    private static readonly float _climberMinNormalZ = MathF.Cos(85f * MathF.PI / 180f);

    private readonly IShard _shard;
    private readonly ILogger _logger;
    private readonly Random _rand = new();

    private readonly List<MovingStep> _movingSteps = [];
    private readonly List<CharacterEntity> _stoppedNpcs = [];
    private readonly Dictionary<(int X, int Y), List<Obstacle>> _obstacleCells = [];
    private readonly HashSet<ulong> _liveNpcIds = [];

    private double _accumulator;
    private int _traceTick;

    public NpcMovementSystem(IShard shard)
    {
        _shard = shard;
        _logger = Log.Logger.ForContext<NpcMovementSystem>();
    }

    /// <summary>
    ///     Where a freshly summoned pet appears: <paramref name="distance" /> from the owner, diagonally behind the owner's
    ///     facing on the pet's side, projected onto the navmesh when there is one.
    /// </summary>
    /// <param name="owner">The pet's owner.</param>
    /// <param name="distance">How far from the owner the slot is.</param>
    /// <param name="side">1 for the owner's right, -1 for the left.</param>
    /// <param name="nav">The navmesh to project onto, or null.</param>
    /// <returns>The slot position.</returns>
    public static Vector3 PetSlot(CharacterEntity owner, float distance, int side, NavMeshService? nav)
    {
        var aim = owner.AimDirection;
        var forward = new Vector3(aim.X, aim.Y, 0f);
        forward = forward.LengthSquared() > 0.0001f ? Vector3.Normalize(forward) : Vector3.UnitY;

        // Z-up: the owner's right is the facing turned clockwise.
        var right = new Vector3(forward.Y, -forward.X, 0f);
        var offset = Vector3.Normalize((-forward) + (right * side)) * distance;
        var slot = owner.Position + offset;

        if (nav != null && nav.FindNearestPoly(slot, _petSnapRadius, out _, out var onMesh) && MathF.Abs(onMesh.Z - owner.Position.Z) < _petSnapRadius)
        {
            return onMesh;
        }

        return slot;
    }

    /// <summary>
    ///     Where a pet following its owner stops: <paramref name="distance" /> from the owner on the line toward the pet,
    ///     so the pet comes up behind a walking owner on its own side instead of running around it. A pet standing on the
    ///     owner falls back to <paramref name="side" />. Projected onto the navmesh near the owner when there is one.
    /// </summary>
    /// <param name="pet">The pet's position.</param>
    /// <param name="owner">The owner's ground position.</param>
    /// <param name="distance">How far from the owner the pet stops.</param>
    /// <param name="side">1 for the owner's right (+X), -1 for the left, when the pet has no direction of its own.</param>
    /// <param name="nav">The navmesh to project onto, or null.</param>
    /// <returns>The point to head for.</returns>
    public static Vector3 PetFollowPoint(Vector3 pet, Vector3 owner, float distance, int side, NavMeshService? nav)
    {
        var away = new Vector3(pet.X - owner.X, pet.Y - owner.Y, 0f);
        away = away.LengthSquared() > 0.01f ? Vector3.Normalize(away) : new Vector3(side, 0f, 0f);
        var point = owner + (away * distance);

        if (nav != null)
        {
            if (nav.FindNearestPoly(point, _petSnapRadius, out _, out var onMesh) && MathF.Abs(onMesh.Z - owner.Z) < _petSnapRadius)
            {
                return onMesh;
            }

            if (nav.FindNearestPoly(owner, _petSnapRadius, out _, out var nearOwner))
            {
                return nearOwner;
            }
        }

        return point;
    }

    public void Tick(double deltaTimeMs, ulong currentTime, CancellationToken ct)
    {
        // Gate the per-tick movement logic to the physics timestep rate.
        _accumulator += deltaTimeMs;
        if (_accumulator < PhysicsEngine.TimeStepMs)
        {
            return;
        }

        // Run one step; keep the remainder but cap it so a long stall can't cause a catch-up burst of steps.
        _accumulator = Math.Min(_accumulator - PhysicsEngine.TimeStepMs, PhysicsEngine.TimeStepMs);

        const float dt = PhysicsEngine.TimeStepSeconds;

        _traceTick++;
        _movingSteps.Clear();
        _stoppedNpcs.Clear();
        _liveNpcIds.Clear();

        CollectObstacles();

        // Phase 1: behaviour goals, ground probes, arrival, and (for non-crowd NPCs) steering. Crowd agents are
        // synced from the real body poses here so the shared simulation plans from where the NPCs actually are.
        foreach (var entity in _shard.Entities.Values)
        {
            if (entity is not CharacterEntity npc || npc.NpcMovement is not { } comp)
            {
                continue;
            }

            // A dead NPC (corpse lingering until removal) must stop moving.
            if (!npc.IsAlive)
            {
                if (comp.IsMoving || comp.HasCombat || comp.HasTarget || comp.HasPatrol || comp.HasWander)
                {
                    comp.ClearCombat();
                    comp.ClearTarget();
                    comp.ClearPatrol();
                    comp.ClearWander();
                    npc.Velocity = Vector3.Zero;
                    StopNpc(npc, comp);
                }

                ReleaseCrowdAgent(npc, comp);
                TickStoppedNpc(npc, comp, dt);
                continue;
            }

            _liveNpcIds.Add(npc.EntityId);
            comp.DecrementLaunchLogCooldown(dt);
            comp.AgeAssist();

            // Launch-investigation: sample the real body Z-velocity (before this tick's assist runs) and flag upward spikes.
            LogNpcLaunch(npc, comp);

            // Idle-behavior pre-pass (priority: combat > follow > patrol > wander). Each re-points/starts the destination or
            // brakes before the move/stop dispatch below. Higher-priority modes override lower ones, and because the
            // patrol route / wander area are retained on the component, clearing a higher mode resumes the idle one.
            // The gait follows the active behavior: patrol/wander walk, everything else uses the default (sprint) gait.
            if (comp.HasCombat)
            {
                comp.Walk = false;
                TickCombat(npc, comp, dt);
            }
            else if (comp.HasPetFollow)
            {
                // The gait (comp.Walk / comp.Sprint) is set by the pet's own walk/run/sprint hysteresis.
                TickPetFollow(npc, comp, dt);
            }
            else if (comp.HasTarget)
            {
                comp.Walk = false;
                TickTargetFollow(npc, comp, dt);
            }
            else if (comp.HasPatrol)
            {
                comp.Walk = !comp.PatrolRun;
                TickPatrol(npc, comp, dt);
            }
            else if (comp.HasWander)
            {
                comp.Walk = true;
                TickWander(npc, comp, dt);
            }
            else
            {
                comp.Walk = false;
            }

            if (npc.HasCombatFlag(CombatFlag.RestrictSprint))
            {
                comp.Walk = true;
            }

            if (comp.IsMoving && npc.HasCombatFlag(CombatFlag.RestrictMovement | CombatFlag.KnockDown))
            {
                npc.Velocity = Vector3.Zero;
                StopNpc(npc, comp);
            }

            SyncCrowdAgent(npc, comp);

            if (comp.IsMoving)
            {
                if (BeginMovingNpc(npc, comp, dt) is { } step)
                {
                    _movingSteps.Add(step);
                }
            }
            else
            {
                TickStoppedNpc(npc, comp, dt);
                _stoppedNpcs.Add(npc);
            }
        }

        // Phase 2: one shared crowd step for the whole shard. This is the whole point of the crowd — planning
        // every agent in one pass is what lets each NPC account for the others.
        _shard.Navigation.Update(dt, _liveNpcIds);

        // Phase 3: read back the planned velocities and run the motor, assists and broadcast state.
        foreach (var step in _movingSteps)
        {
            FinishMovingNpc(step, dt);
        }

        foreach (var npc in _stoppedNpcs)
        {
            MakeRoom(npc, npc.NpcMovement!);
        }
    }

    public void MoveTo(CharacterEntity npc, Vector3 destination)
    {
        if (npc.NpcMovement is { } comp)
        {
            comp.SetDestination(destination, true);
        }
    }

    public void Stop(CharacterEntity npc)
    {
        if (npc.NpcMovement is { } comp)
        {
            StopNpc(npc, comp);
        }
    }

    /// <summary>
    ///     Puts an NPC into follow mode: it continuously trails <paramref name="targetId" />, closing the horizontal
    ///     gap until within <paramref name="leashRadius" /> and holding there until the target moves out of range.
    /// </summary>
    /// <param name="npc">The NPC to put into follow mode.</param>
    /// <param name="targetId">The entity id to trail.</param>
    /// <param name="leashRadius">The horizontal gap at which the NPC stops and holds.</param>
    public void Follow(CharacterEntity npc, ulong targetId, float leashRadius = FollowDefaultRadius)
    {
        if (npc.NpcMovement is { } comp)
        {
            comp.SetTarget(targetId, leashRadius);
        }
    }

    /// <summary>Drops an NPC's follow target and brakes it to a stop.</summary>
    /// <param name="npc">The NPC whose follow target is cleared.</param>
    public void ClearTarget(CharacterEntity npc)
    {
        if (npc.NpcMovement is { } comp)
        {
            comp.ClearTarget();
            StopNpc(npc, comp);
        }
    }

    /// <summary>
    ///     Puts an NPC into patrol mode: it walks <paramref name="route" /> in sequence (cyclically), starting from the
    ///     waypoint nearest its current position. The route is retained, so clearing a follow target or a manual move
    ///     resumes patrol.
    /// </summary>
    /// <param name="npc">The NPC to put into patrol mode.</param>
    /// <param name="route">The waypoints to walk cyclically.</param>
    /// <param name="run">True to run the route instead of walking it.</param>
    public void Patrol(CharacterEntity npc, IReadOnlyList<Vector3> route, bool run = false)
    {
        if (npc.NpcMovement is { } comp && route is { Count: > 0 })
        {
            comp.SetPatrol(SnapRouteToNavmesh(NavigationOf(npc, comp).Mesh, route), run);
        }
    }

    /// <summary>Drops an NPC's patrol route and brakes it to a stop.</summary>
    /// <param name="npc">The NPC whose patrol route is cleared.</param>
    public void ClearPatrol(CharacterEntity npc)
    {
        if (npc.NpcMovement is { } comp)
        {
            comp.ClearPatrol();
            StopNpc(npc, comp);
        }
    }

    /// <summary>
    ///     Puts an NPC into wander mode: it roams within <paramref name="radius" /> of <paramref name="center" />,
    ///     picking a new navmesh-accessible point after each idle pause.
    /// </summary>
    /// <param name="npc">The NPC to put into wander mode.</param>
    /// <param name="center">The wander area center.</param>
    /// <param name="radius">The wander area radius.</param>
    public void Wander(CharacterEntity npc, Vector3 center, float radius = WanderDefaultRadius)
    {
        if (npc.NpcMovement is { } comp)
        {
            comp.SetWander(center, radius);
        }
    }

    /// <summary>Disables an NPC's wander mode and brakes it to a stop.</summary>
    /// <param name="npc">The NPC whose wander mode is disabled.</param>
    public void ClearWander(CharacterEntity npc)
    {
        if (npc.NpcMovement is { } comp)
        {
            comp.ClearWander();
            StopNpc(npc, comp);
        }
    }

    /// <summary>
    ///     Puts an NPC into pet follow mode behind <paramref name="ownerId" />.
    /// </summary>
    /// <param name="npc">The pet.</param>
    /// <param name="ownerId">The owner's entity id.</param>
    /// <param name="settings">How the pet trails its owner.</param>
    /// <param name="passive">True to keep the pet out of combat.</param>
    public void PetFollow(CharacterEntity npc, ulong ownerId, PetFollowSettings settings, bool passive = true)
    {
        if (npc.NpcMovement is { } comp)
        {
            var speeds = _shard.AI.Pets.Animations.SpeedsOf(npc.StaticInfo.CharacterTypeId) ?? PetSpeeds.Fallback;
            comp.SetPetFollow(ownerId, settings, speeds, _rand.Next(2) == 0 ? -1 : 1, passive);
        }
    }

    // Owners in these states are off the ground (or in a vehicle): the pet follows the ground below and never warps.
    private static bool IsPetOwnerAirborne(CharacterEntity owner)
    {
        return owner.MovementStateContainer.Movestate is Movestate.Falling or Movestate.Jetpack or Movestate.JetpackSprint
            or Movestate.Glider or Movestate.GliderThrusters or Movestate.GliderStalling or Movestate.KnockdownFalling
            or Movestate.Occupant;
    }

    private static bool IsSlow(CharacterEntity npc)
    {
        return npc.Velocity.LengthSquared() < 0.04f;
    }

    private static float HorizontalDistance(Vector3 a, Vector3 b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return MathF.Sqrt((dx * dx) + (dy * dy));
    }

    // Index of the waypoint nearest `from` (horizontal), used to (re)join a patrol route at the closest point.
    private static int NearestWaypointIndex(IReadOnlyList<Vector3> route, Vector3 from)
    {
        var best = 0;
        var bestDist = float.MaxValue;
        for (var i = 0; i < route.Count; i++)
        {
            var d = HorizontalDistance(from, route[i]);
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }

        return best;
    }

    /// <summary>
    ///     Composes the broadcast movement state from the live NPC condition:
    ///     - Movestate: Falling when not grounded (falling via gravity); otherwise Running at/above the run speed, Walking at/above
    ///       <see cref="_walkMinSpeed" />, else Standing.
    ///     - Movement flag: raised only while we are actually steering (giving input).
    ///     - Sprint/Crouch flags: from the behavior-driven toggles, only while steering.
    /// </summary>
    /// <param name="comp">The NPC's movement component (behavior toggles and speed thresholds).</param>
    /// <param name="grounded">Whether the NPC is currently grounded.</param>
    /// <param name="effectiveSpeed">The NPC's current horizontal speed.</param>
    /// <param name="isSteering">Whether the NPC is currently being given steering input.</param>
    /// <returns>The packed broadcast movement-state value.</returns>
    private static short BuildMovementState(NpcMovementComponent comp, bool grounded, float effectiveSpeed, bool isSteering)
    {
        var flags = (MovementFlags)0;
        if (isSteering)
        {
            flags |= MovementFlags.Movement;
            if (comp.Crouch)
            {
                flags |= MovementFlags.Crouch;
            }
            else if (comp.Sprint && !comp.Walk && !comp.HasCombat)
            {
                // Suppress the Sprint flag while in combat: the NPC still moves at the fast (sprint) speed (TargetSpeed
                // is unaffected), but broadcasting the Sprint flag during combat maneuvering causes odd client animations.
                flags |= MovementFlags.Sprint;
            }
        }

        Movestate movestate;
        if (!grounded)
        {
            movestate = Movestate.Falling;
        }
        else if (effectiveSpeed < _walkMinSpeed)
        {
            movestate = Movestate.Standing;
        }
        else if (comp.Walk || effectiveSpeed < comp.RunStateSpeed)
        {
            // Walk gait forces the Walking animation even at Normal speed; below run speed also reads Walking.
            movestate = Movestate.Walking;
        }
        else
        {
            movestate = Movestate.Running;
        }

        return (short)((byte)movestate << 8 | (byte)flags);
    }

    private static float GetMaxAcceleration(NpcMovementComponent comp)
    {
        return MathF.Max(1f, comp.Speeds.Sprint / _timeToTopSpeed);
    }

    private static float GetBrakeAcceleration(NpcMovementComponent comp)
    {
        return GetMaxAcceleration(comp) * _brakeAccelerationMultiplier;
    }

    private static Quaternion CreateBipedOrientation(CharacterEntity npc, Vector3 direction)
    {
        if (new Vector3(direction.X, direction.Y, 0f).LengthSquared() <= 0.01f)
        {
            return npc.Orientation;
        }

        return Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.Atan2(direction.X, direction.Y));
    }

    // Turns towards the direction at most at the chassis' turn rate, a large creature that snaps around looks far too quick
    private static Quaternion CreateBipedOrientation(CharacterEntity npc, NpcMovementComponent comp, Vector3 direction, float dt)
    {
        if (new Vector3(direction.X, direction.Y, 0f).LengthSquared() <= 0.01f)
        {
            return npc.Orientation;
        }

        var yaw = MathF.Atan2(direction.X, direction.Y);
        if (comp.Speeds.TurnRate > 0f)
        {
            var current = 2f * MathF.Atan2(npc.Orientation.Z, npc.Orientation.W);
            var delta = MathF.IEEERemainder(yaw - current, MathF.Tau);
            var step = comp.Speeds.TurnRate * (MathF.PI / 180f) * dt;
            yaw = current + Math.Clamp(delta, -step, step);
        }

        return Quaternion.CreateFromAxisAngle(Vector3.UnitZ, yaw);
    }

    private static float AngleOf(Vector3 horizontal)
    {
        return MathF.Atan2(horizontal.Y, horizontal.X) * (180f / MathF.PI);
    }

    private static float AngleDifference(float a, float b)
    {
        var d = MathF.Abs(a - b) % 360f;
        return d > 180f ? 360f - d : d;
    }

    private static void UpdateJam(CharacterEntity npc, NpcMovementComponent comp, DtCrowdAgent agent)
    {
        var crowd = comp.Navigation!.Crowd;
        if (crowd.IsYielding(agent))
        {
            if (++comp.YieldTicks >= _maxYieldTicks || crowd.CanEndYield(agent))
            {
                crowd.EndYield(agent);
                comp.YieldTicks = 0;
                comp.JamTicks = 0;
            }

            return;
        }

        if (agent.targetState != DtMoveRequestState.DT_CROWDAGENT_TARGET_VALID || Vector3.DistanceSquared(npc.Position, comp.JamAnchor) > _jamDistance * _jamDistance)
        {
            comp.JamAnchor = npc.Position;
            comp.JamTicks = 0;
            return;
        }

        if (++comp.JamTicks >= _jamTicks && crowd.TryYield(agent))
        {
            comp.JamTicks = 0;
            comp.YieldTicks = 0;
        }
    }

    /// <summary>
    ///     Horizontal arrival check for the crowd path. Judged against the goal navigation was last given, not the
    ///     live stored destination, matching what <see cref="NavMeshPathStrategy" /> does with its own copy. Also
    ///     accepts an NPC the crowd has parked just short of a goal other agents already occupy — otherwise a group
    ///     sent to one point never finishes, because only one agent fits inside the strict radius.
    /// </summary>
    private static bool HasReachedDestination(CharacterEntity npc, NpcMovementComponent comp, DtCrowdAgent agent)
    {
        if (!comp.HasRequestedGoal)
        {
            return false;
        }

        var toDest = new Vector3(comp.ArrivalGoal.X - npc.Position.X, comp.ArrivalGoal.Y - npc.Position.Y, 0f);
        var distance = toDest.Length();
        // The crowd slows a big body down so much near its goal, that friction stops it on a slope a meter short
        if (distance <= MathF.Max(_arrivalRadius, npc.BodySize.Radius * 0.5f))
        {
            return true;
        }

        if (comp.Navigation!.Crowd.IsYielding(agent))
        {
            comp.ParkedTicks = 0;
            return false;
        }

        // Requiring a resolved target matters: an agent whose path request has not been answered yet also has
        // no velocity, and would otherwise be treated as parked the instant it was given a nearby goal.
        var vel = agent.vel;
        var speed = MathF.Sqrt((vel.X * vel.X) + (vel.Z * vel.Z));
        if (agent.targetState != DtMoveRequestState.DT_CROWDAGENT_TARGET_VALID)
        {
            comp.ParkedTicks = 0;
            return false;
        }

        if (distance <= _crowdRestRadius && speed <= _crowdRestSpeed)
        {
            return true;
        }

        var wanted = MathF.Sqrt((agent.dvel.X * agent.dvel.X) + (agent.dvel.Z * agent.dvel.Z));
        if (speed > MathF.Max(_crowdRestSpeed, wanted * _parkedSpeedShare))
        {
            comp.ParkedTicks = 0;
            return false;
        }

        var crowd = comp.Navigation!.Crowd;
        var toGoal = new Vector2(comp.RequestedGoal.X - npc.Position.X, comp.RequestedGoal.Y - npc.Position.Y).Length();
        if (++comp.ParkedTicks < _parkedTicks || toGoal > crowd.GoalFootprint(agent))
        {
            return false;
        }

        if (comp.SlotMoves < _maxSlotMoves && crowd.TryMoveToNearestSlot(agent, npc.Position, out var slot))
        {
            comp.NoteSlotMove(slot);
            return false;
        }

        return true;
    }

    // Counts a body that doesn't fall as grounded, even when the probe misses what holds it up, e.g. a rock's edge or another
    // NPC. Otherwise it steers at air control without a stuck check and stays perched there.
    private bool ProbeGround(CharacterEntity npc, NpcMovementComponent comp, float dt)
    {
        var grounded = ProbeGround(npc, comp, out var groundNormal);
        comp.SupportedSeconds = !grounded && MathF.Abs(_shard.Physics.GetNpcVelocity(npc).Z) < _supportedMaxFallSpeed ? comp.SupportedSeconds + dt : 0f;
        grounded |= comp.SupportedSeconds >= _supportedDelay;
        comp.UpdateGrounded(grounded, groundNormal);
        _shard.Physics.SetNpcGround(npc, grounded, groundNormal);
        return grounded;
    }

    private static float GroundProbeRange(CharacterEntity npc) => npc.HoverHeight > 0f
        ? npc.HoverHeight + _hoverProbeSlack
        : MathF.Max(_groundProbeRange, npc.BodySize.Radius * (npc.IsClimber ? _climberProbeRangePerBodyRadius : _groundProbeRangePerBodyRadius));

    // Red 5 set moveChance and maxMove on its ranged humanoids. In the replays only those move sideways, melee creatures
    // swing, chargers run through their target and ranged creatures stand inside their range.
    private static (float Chance, float Leg) StrafeOf(NpcMovementComponent comp)
    {
        var combat = comp.Behavior.CurrentResolved;
        var chance = combat.Spacing.MoveChance ?? (combat.Style == BehaviorStyle.Ranged ? 1f : 0f);
        return (Math.Clamp(chance, 0f, 1f), combat.Spacing.MaxMove ?? _strafeLegDistance);
    }

    // Toward the detour point, then back on the route with a fresh path
    private static Vector3 SteerDetour(CharacterEntity npc, NpcMovementComponent comp, Vector3 desired, float dt)
    {
        comp.DecrementDetourTimer(dt);
        var toPoint = comp.DetourPoint - npc.Position;
        toPoint.Z = 0f;
        var distance = toPoint.Length();
        if (distance <= MathF.Max(1f, npc.BodySize.Radius * 0.5f) || comp.DetourTimer <= 0f)
        {
            comp.EndDetour();
            comp.Strategy.SetDestination(comp.Destination);
            comp.ForgetRequestedGoal();
            comp.ResetRepathTimer(0f);
            return desired;
        }

        return toPoint / distance * MathF.Max(desired.Length(), comp.TargetSpeed * 0.75f);
    }

    private static Vector3 Rotate(Vector3 horizontal, float radians)
    {
        var (sin, cos) = MathF.SinCos(radians);
        return new Vector3((horizontal.X * cos) - (horizontal.Y * sin), (horizontal.X * sin) + (horizontal.Y * cos), 0f);
    }

    /// <summary>
    ///     Launch watchdog: reads the real integrated body Z-velocity (not the entity's reported velocity, which is
    ///     overwritten with the desired steering each tick) and logs a detailed snapshot when a biped is rising fast
    ///     or its Z-velocity just jumped. The "lastAssist" field attributes the spike to the most recent traverse
    ///     assist; the step-up nudge is the only assist that records one.
    /// </summary>
    /// <param name="npc">The NPC whose integrated body velocity is sampled.</param>
    /// <param name="comp">The NPC's movement component (holds the last body Z-velocity and log cooldown).</param>
    private void LogNpcLaunch(CharacterEntity npc, NpcMovementComponent comp)
    {
        var bodyVel = _shard.Physics.GetNpcVelocity(npc);
        var velZ = bodyVel.Z;
        var velDelta = velZ - comp.LastBodyVelZ;
        comp.NoteBodyVelZ(velZ);

        if ((velZ > _launchWatchVelZ || MathF.Abs(velDelta) > _launchWatchVelDelta) && comp.LaunchLogCooldown <= 0f)
        {
            comp.TriggerLaunchLogCooldown(_launchLogCooldown);
            _logger.Warning(
                "[NpcLaunch] entity={EntityId} pos=({PX:F1},{PY:F1},{PZ:F1}) bodyVel=({VX:F2},{VY:F2},{VZ:F2}) dZ={DZ:F2} lastAssist={Assist}(val={AV:F2}, {Age}t ago) grounded={G} slow={S} stepAcc={SA:F2}",
                npc.EntityId,
                npc.Position.X,
                npc.Position.Y,
                npc.Position.Z,
                bodyVel.X,
                bodyVel.Y,
                bodyVel.Z,
                velDelta,
                comp.LastAssist,
                comp.LastAssistValue,
                comp.LastAssistTicksAgo == int.MaxValue ? "inf" : comp.LastAssistTicksAgo.ToString(),
                comp.Grounded,
                IsSlow(npc),
                comp.StepUpAccumulator);
        }
    }

    /// <summary>
    ///     Follow-mode pre-pass. While the target is alive and farther than the leash radius (horizontal), keep the
    ///     destination pointed at the target's live position so the biped pipeline chases it; once inside the radius,
    ///     brake to a hold. If the target despawns or dies, stop but keep the id so the NPC resumes if it reappears.
    /// </summary>
    /// <param name="npc">The NPC in follow mode.</param>
    /// <param name="comp">The NPC's movement component.</param>
    /// <param name="dt">The timestep, in seconds.</param>
    private void TickTargetFollow(CharacterEntity npc, NpcMovementComponent comp, float dt)
    {
        if (_shard.Entities.TryGetValue(comp.TargetId, out var entity) &&
            entity is CharacterEntity { IsAlive: true } target)
        {
            var distance = HorizontalDistance(npc.Position, target.Position);
            if (distance > comp.LeashRadius)
            {
                // Out of range: chase. Keep the stored destination fresh for the periodic repath, and start the
                // body moving if it is currently holding.
                comp.UpdateDestination(target.Position);
                if (!comp.IsMoving)
                {
                    comp.SetDestination(target.Position);
                }
            }
            else if (comp.IsMoving)
            {
                // Inside the leash: hold position (the target id is retained, so it re-engages when the target leaves).
                StopNpc(npc, comp);
            }
        }
        else if (comp.IsMoving)
        {
            // Target gone or dead: stop in place, keep the id for automatic re-acquisition on respawn.
            StopNpc(npc, comp);
        }
    }

    /// <summary>
    ///     Pet follow pre-pass. A pet within <c>ResumeDistance</c> of its owner keeps strolling from one random spot
    ///     within that radius to the next, pausing briefly to face the owner in between.
    ///     Once the owner gets farther the pet heads for a spot <c>SlotDistance</c> from the owner
    ///     on the side it is already on (so it trails behind a walking owner without circling), walking, running or
    ///     sprinting with the distance, at the speeds its model is animated for. Where the owner is airborne (jumping,
    ///     jetting, gliding) the pet follows the ground below. A pet the owner has left more than <c>WarpDistance</c>
    ///     behind for a while is put back behind the owner, but only once the owner stands on navigable ground again,
    ///     so it never lands in mid-air.
    /// </summary>
    /// <param name="npc">The pet.</param>
    /// <param name="comp">The pet's movement component.</param>
    /// <param name="dt">The timestep, in seconds.</param>
    private void TickPetFollow(CharacterEntity npc, NpcMovementComponent comp, float dt)
    {
        comp.DecrementPetTimers(dt);
        if (!_shard.Entities.TryGetValue(comp.PetOwnerId, out var entity) || entity is not CharacterEntity owner)
        {
            // Owner gone: hold still, PetService despawns the pet.
            if (comp.IsMoving)
            {
                StopNpc(npc, comp);
            }

            return;
        }

        var settings = comp.PetSettings;
        var nav = NavigationOf(npc, comp).Mesh;

        // A rising or falling owner counts as airborne whatever its movestate says (an NPC owner, or a state the
        // client hasn't sent yet), so a warp never catches it mid-jump.
        var anchor = PetAnchorOf(owner);
        var ownerAirborne = anchor.Airborne;
        var ground = ownerAirborne || anchor.Seated ? GroundBelow(anchor) : anchor.Position;
        var distance = HorizontalDistance(npc.Position, ground);
        var height = MathF.Abs(npc.Position.Z - ground.Z);
        var slotDistance = settings.SlotDistance + (anchor.Seated ? _petSeatClearance : 0f);
        comp.PetOwnerSpeed = new Vector2(anchor.Velocity.X, anchor.Velocity.Y).Length();

        var far = distance > settings.WarpDistance || (height > _petWarpHeight && distance > settings.ResumeDistance);
        var above = !ownerAirborne && ground.Z - npc.Position.Z > _petLedgeHeight;
        var needsOwner = distance > settings.ResumeDistance || above;
        var stuck = comp.UpdatePetProgress(needsOwner && !ownerAirborne, distance + height, dt, _petStuckProgress) >= _petStuckDelay;
        if ((comp.UpdatePetFarTime(far, dt) >= _petWarpDelay || stuck) && !ownerAirborne && comp.PetWarpCooldown <= 0f
            && TryWarpPet(npc, comp, anchor, slotDistance, nav))
        {
            return;
        }

        comp.PetGait = settings.NextGait(comp.PetGait, distance);
        comp.Walk = comp.PetGait == PetGait.Walk;
        comp.Sprint = comp.PetGait == PetGait.Sprint;

        if (comp.IsMoving)
        {
            // A stroll runs to its own spot unless the owner walks off meanwhile, or it gets stuck (its time is up).
            if (comp.PetWandering && !needsOwner)
            {
                if (comp.PetWanderTimer <= 0f)
                {
                    StopNpc(npc, comp);
                    comp.PetWandering = false;
                    comp.ResetPetWanderTimer(NextPetWander());
                }

                return;
            }

            comp.PetWandering = false;
            comp.ResetPetWanderTimer(NextPetWander());
            var goal = PetFollowPoint(npc.Position, ground, slotDistance, comp.PetSide, nav);
            comp.UpdateDestination(goal);
            if (comp.HasRequestedGoal && HorizontalDistance(comp.RequestedGoal, goal) > _petRegoalDistance)
            {
                comp.ResetRepathTimer(0f);
            }

            return;
        }

        if (comp.PetWandering)
        {
            comp.PetWandering = false;
            comp.ResetPetWanderTimer(NextPetWander());
        }

        if (needsOwner)
        {
            comp.SetDestination(PetFollowPoint(npc.Position, ground, slotDistance, comp.PetSide, nav));
            comp.ResetPetWanderTimer(NextPetWander());
            return;
        }

        // Resting: keep an eye on whoever it answers an emote of, else on the owner.
        if (comp.PetLookTimer > 0f && _shard.Entities.TryGetValue(comp.PetLookAtId, out var lookAt))
        {
            comp.ResetPetWanderTimer(MathF.Max(comp.PetWanderTimer, comp.PetLookTimer + _petWanderMin));
            FacePet(npc, lookAt.Position, _petFaceEmoteToleranceDegrees);
            return;
        }

        FacePet(npc, anchor.Position, _petFaceToleranceDegrees);

        // Near its owner the pet keeps strolling about within its rest radius, unless the owner is in the air (where
        // there's no ground to stroll around). A walking owner it walks along with instead, staying at its slot.
        if (ownerAirborne)
        {
            comp.ResetPetWanderTimer(MathF.Max(comp.PetWanderTimer, _petWanderMin));
            return;
        }

        if (comp.PetOwnerSpeed > _petOwnerWalkingSpeed)
        {
            comp.ResetPetWanderTimer(MathF.Max(comp.PetWanderTimer, _petWanderMin));
            if (distance > slotDistance + _petAlongSlack)
            {
                comp.SetDestination(PetFollowPoint(npc.Position, ground, slotDistance, comp.PetSide, nav));
            }

            return;
        }

        if (comp.PetWanderTimer > 0f)
        {
            return;
        }

        // No spot this time (a cramped ledge): look again shortly.
        comp.ResetPetWanderTimer(_petWanderRetry);
        if (TryPetWanderSpot(npc, ground, settings, anchor.Seated ? _petSeatClearance : 0f, nav, out var spot))
        {
            // The timer now bounds the stroll: twice the walk plus a little, in case the pet gets stuck.
            comp.PetWandering = true;
            comp.ResetPetWanderTimer((2f * HorizontalDistance(npc.Position, spot) / MathF.Max(0.5f, comp.PetSpeeds.Walk)) + 2f);
            comp.SetDestination(spot);
        }
    }

    private float NextPetWander() => _petWanderMin + ((_petWanderMax - _petWanderMin) * _rand.NextSingle());

    // A random spot on the navmesh within the rest radius around the owner, clear of the owner, far enough from the pet
    // to be worth the walk, and on the pet's side of the owner (within 81 degrees of it) so the stroll doesn't run
    // through the owner.
    private bool TryPetWanderSpot(CharacterEntity npc, Vector3 owner, PetFollowSettings settings, float clearance, NavMeshService? nav, out Vector3 spot)
    {
        spot = default;
        if (nav == null)
        {
            return false;
        }

        // Sampled here rather than with Detour's random point, which picks among the polygons touching the circle
        // and on large polygons mostly lands outside it.
        var minFromOwner = _petWanderMinFromOwner + clearance;
        var radius = MathF.Max(settings.ResumeDistance * _petWanderRadiusFraction, minFromOwner + 1f);
        var side = new Vector2(npc.Position.X - owner.X, npc.Position.Y - owner.Y);
        var baseAngle = side.LengthSquared() > 0.01f ? MathF.Atan2(side.Y, side.X) : _rand.NextSingle() * MathF.Tau;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var angle = baseAngle + (((_rand.NextSingle() * 2f) - 1f) * _petWanderHalfArc);
            var reach = minFromOwner + (_rand.NextSingle() * (radius - minFromOwner));
            var candidate = owner + new Vector3(MathF.Cos(angle) * reach, MathF.Sin(angle) * reach, 0f);
            if (nav.FindNearestPoly(candidate, _petWanderSnap, out _, out spot)
                && HorizontalDistance(spot, candidate) < _petWanderSnap
                && HorizontalDistance(spot, owner) is var fromOwner && fromOwner >= minFromOwner && fromOwner <= radius
                && HorizontalDistance(spot, npc.Position) >= _petWanderMinStep
                && MathF.Abs(spot.Z - owner.Z) < _petSnapRadius)
            {
                return true;
            }
        }

        return false;
    }

    // The ground under an airborne or seated owner, or the owner's own position when nothing is below within range.
    // The probe skips the vehicle (or turret) a seated owner sits in.
    private Vector3 GroundBelow(PetAnchor anchor)
    {
        var hit = _shard.Physics.SegmentRayCast(anchor.Position, anchor.Position - new Vector3(0f, 0f, _petGroundProbe), anchor.BodyId, ignoreNpcs: true);
        return hit.Hit ? hit.HitPosition : anchor.Position;
    }

    /// <summary>
    ///     Where a pet's owner is for following: the owner itself, or, while it sits in a vehicle or turret, the thing
    ///     it sits in (a passenger's own position isn't kept up). A seated owner counts as grounded unless its vehicle
    ///     rises or falls, so the pet strolls around a parked vehicle and can warp back to one that drove off.
    /// </summary>
    /// <param name="owner">The pet's owner.</param>
    /// <returns>Where the owner is.</returns>
    private PetAnchor PetAnchorOf(CharacterEntity owner)
    {
        if (owner.AttachedToEntity is VehicleEntity vehicle)
        {
            var fresh = ShardTime.Since(_shard.CurrentTime, vehicle.LastInputTime) < _petVehicleInputStaleMs;
            var velocity = fresh ? vehicle.Velocity : Vector3.Zero;
            return new PetAnchor(vehicle.Position, velocity, vehicle.AimDirection, vehicle.EntityId, true, MathF.Abs(velocity.Z) > _petOwnerSettledSpeed);
        }

        if (owner.AttachedToEntity is { } seat)
        {
            return new PetAnchor(seat.Position, Vector3.Zero, owner.AimDirection, seat.EntityId, true, false);
        }

        var airborne = IsPetOwnerAirborne(owner) || MathF.Abs(owner.Velocity.Z) > _petOwnerSettledSpeed;
        return new PetAnchor(owner.Position, owner.Velocity, owner.AimDirection, owner.EntityId, false, airborne);
    }

    /// <summary>
    ///     Puts a pet back <c>SlotDistance</c> behind its grounded owner (opposite the way the owner is moving, or
    ///     facing when standing), on the navmesh, and stops it there. Returns false, leaving the pet be, when there is no
    ///     navigable spot there, e.g. the owner stands on a rooftop or a vehicle.
    /// </summary>
    /// <param name="npc">The pet.</param>
    /// <param name="comp">The pet's movement component.</param>
    /// <param name="owner">Where the pet's owner is (its vehicle when seated).</param>
    /// <param name="slotDistance">How far behind the owner to put the pet.</param>
    /// <param name="nav">The pet's navmesh.</param>
    /// <returns>Whether the pet was put back.</returns>
    private bool TryWarpPet(CharacterEntity npc, NpcMovementComponent comp, PetAnchor owner, float slotDistance, NavMeshService? nav)
    {
        var moving = new Vector3(owner.Velocity.X, owner.Velocity.Y, 0f);
        var aim = new Vector3(owner.Facing.X, owner.Facing.Y, 0f);
        var ahead = moving.LengthSquared() > 1f ? moving : aim.LengthSquared() > 0.0001f ? aim : Vector3.UnitY;
        var behind = owner.Position - (Vector3.Normalize(ahead) * slotDistance);

        Vector3 spot;
        if (nav == null)
        {
            spot = behind;
        }
        else if (!(nav.FindNearestPoly(behind, _petSnapRadius, out _, out spot) && MathF.Abs(spot.Z - owner.Position.Z) < _petSnapRadius)
                 && !(nav.FindNearestPoly(owner.Position, _petSnapRadius, out _, out spot) && MathF.Abs(spot.Z - owner.Position.Z) < _petSnapRadius))
        {
            comp.ResetPetWarpCooldown(_petWarpRetry);
            return false;
        }

        _logger.Debug("[Pet] npc={EntityId} warps {Distance:F1} m back to its owner {OwnerId}", npc.EntityId, HorizontalDistance(npc.Position, owner.Position), owner.BodyId);

        StopNpc(npc, comp);
        _shard.Physics.TeleportNpc(npc, spot);
        var facing = CreateBipedOrientation(npc, owner.Position - spot);
        npc.Orientation = facing;
        _shard.Physics.SetNpcOrientation(npc, facing);
        comp.PetGait = PetGait.Walk;
        comp.PetWandering = false;
        comp.UpdatePetFarTime(false, 0f);
        comp.ResetPetProgress();
        comp.ResetPetWarpCooldown(_petWarpCooldown);

        if (comp.CrowdAgent != null)
        {
            comp.Navigation!.Crowd.Teleport(comp.CrowdAgent, spot);
        }

        return true;
    }

    /// <summary>Turns a holding pet toward its owner (or whoever it answers an emote of) once its facing is noticeably off.</summary>
    /// <param name="npc">The pet.</param>
    /// <param name="target">The position to face.</param>
    /// <param name="toleranceDegrees">How far off the facing may be before the pet turns.</param>
    private void FacePet(CharacterEntity npc, Vector3 target, float toleranceDegrees)
    {
        var toOwner = new Vector3(target.X - npc.Position.X, target.Y - npc.Position.Y, 0f);
        if (toOwner.LengthSquared() < 0.04f || !IsSlow(npc))
        {
            return;
        }

        // CreateBipedOrientation's yaw turns +Y with X mirrored (as EntityManager.SpawnCharacter reads a facing back).
        var rotated = Vector3.Transform(Vector3.UnitY, npc.Orientation);
        var current = new Vector3(-rotated.X, rotated.Y, 0f);
        var wanted = Vector3.Normalize(toOwner);
        if (current.LengthSquared() > 0.0001f
            && Vector3.Dot(Vector3.Normalize(current), wanted) > MathF.Cos(toleranceDegrees * MathF.PI / 180f))
        {
            return;
        }

        var facing = CreateBipedOrientation(npc, toOwner);
        npc.Orientation = facing;
        npc.AimDirection = wanted;
        _shard.Physics.SetNpcOrientation(npc, facing);
    }

    /// <summary>
    ///     Combat-mode pre-pass. Holds a horizontal standoff of <see cref="NpcMovementComponent.CombatDist" /> from the
    ///     combat target and keeps the body facing it (via <see cref="NpcMovementComponent.CombatFacing" />, re-pointed at
    ///     the target's live position every tick so the NPC turns to track it even when it moves out of sight). Priority:
    ///     back off under <see cref="NpcMovementComponent.CombatMinDist" />, close in beyond <c>CombatDist</c>, then — when
    ///     in the band — flank toward the target to regain line of sight if it is behind cover, or strafe/juke (short
    ///     alternating side-steps) while it is visible. Aiming/firing is done by the outer behavior system.
    /// </summary>
    /// <param name="npc">The NPC in combat mode.</param>
    /// <param name="comp">The NPC's movement component.</param>
    /// <param name="dt">The timestep, in seconds.</param>
    private void TickCombat(CharacterEntity npc, NpcMovementComponent comp, float dt)
    {
        if (!_shard.Entities.TryGetValue(comp.CombatTargetId, out var entity) || !NpcTargets.IsValid(entity, out var target))
        {
            return;
        }

        // Always face the target's live position, whether or not it is visible: the body yaw is driven from this facing
        // (FinishMovingNpc / TickStoppedBiped), so the NPC rotates to track the target as it moves around, including when
        // it breaks line of sight behind cover.
        var toTarget = new Vector3(target.Position.X - npc.Position.X, target.Position.Y - npc.Position.Y, 0f);
        if (toTarget.LengthSquared() > 0.0001f)
        {
            comp.SetCombatFacing(Vector3.Normalize(toTarget));
        }

        if (comp.Behavior.CurrentResolved.HoldsNest && !comp.NestReleased)
        {
            if (comp.Nest is not { } nest)
            {
                comp.SetNest(npc.Position);
                if (comp.IsMoving)
                {
                    StopNpc(npc, comp);
                }

                return;
            }

            if (HorizontalDistance(npc.Position, nest) <= _nestReleaseDistance)
            {
                return;
            }

            comp.ReleaseNest();
        }

        var distance = HorizontalDistance(npc.Position, target.Position);
        if (comp.CombatMinDist > 0f && distance < comp.CombatMinDist)
        {
            // Too close: back away along the target->npc line to re-establish the standoff band.
            var away = new Vector3(npc.Position.X - target.Position.X, npc.Position.Y - target.Position.Y, 0f);
            if (away.LengthSquared() > 0.01f)
            {
                var dest = npc.Position + (Vector3.Normalize(away) * comp.CombatDist);
                if (comp.IsMoving)
                {
                    comp.UpdateDestination(dest);
                }
                else
                {
                    comp.SetDestination(dest);
                }
            }
        }
        else if (distance > MathF.Min(comp.CombatDist + CombatApproachHysteresis, comp.CombatReach))
        {
            // Out of standoff range (beyond the hysteresis band): close in (keep the stored destination fresh for the
            // periodic repath).
            comp.UpdateDestination(target.Position);
            if (!comp.IsMoving)
            {
                comp.SetDestination(target.Position);
            }
        }
        else if (!comp.CombatHasLos)
        {
            // In range but the target is behind cover: flank toward it (the navmesh routes around the obstruction) to
            // regain line of sight. The body stays facing the target via CombatFacing.
            comp.UpdateDestination(target.Position);
            if (!comp.IsMoving)
            {
                comp.SetDestination(target.Position);
            }
        }
        else if (comp.IsMoving)
        {
            // A strafe leg is already in progress: let it play out (arrival re-arms this branch next tick).
            return;
        }
        else
        {
            // In range, visible, and idle: strafe/juke. Dwell, then take a short leg sideways, alternating sides.
            comp.DecrementCombatManeuverTimer(dt);
            if (comp.CombatManeuverTimer > 0f)
            {
                return;
            }

            var (chance, leg) = StrafeOf(comp);
            if (chance <= 0f)
            {
                return;
            }

            if (_rand.NextSingle() >= chance)
            {
                comp.ResetCombatManeuverTimer(_strafePauseMin + ((_strafePauseMax - _strafePauseMin) * _rand.NextSingle()));
            }
            else if (TryBeginStrafeLeg(npc, comp, target.Position, leg))
            {
                comp.ResetCombatManeuverTimer(_strafePauseMin + ((_strafePauseMax - _strafePauseMin) * _rand.NextSingle()));
            }
            else
            {
                // No room to step this way (blocked side): hold and retry shortly.
                comp.ResetCombatManeuverTimer(_strafePauseMin);
            }
        }
    }

    /// <summary>
    ///     Starts one strafe/juke leg: a short step along the standoff circle around the target (rotating the NPC's
    ///     offset-from-target around Z), snapped to the navmesh so it is walkable. Following the circle keeps the gap to
    ///     the target ~constant — a pure sideways step would grow it past CombatDist and re-trigger the approach, dragging
    ///     the NPC inward over successive legs. Returns false (caller holds and flips side) when the side is blocked: no
    ///     navmesh point, or the snapped leg would close the standoff by more than the step allows.
    /// </summary>
    /// <param name="npc">The NPC performing the strafe.</param>
    /// <param name="comp">The NPC's movement component (holds the strafe side and maneuver timer).</param>
    /// <param name="targetPos">The combat target's world position (the standoff circle center).</param>
    /// <param name="legDistance">How far the leg goes along the standoff circle.</param>
    /// <returns>True when a walkable strafe leg was started; false when the side is blocked.</returns>
    private bool TryBeginStrafeLeg(CharacterEntity npc, NpcMovementComponent comp, Vector3 targetPos, float legDistance)
    {
        var offset = new Vector3(npc.Position.X - targetPos.X, npc.Position.Y - targetPos.Y, 0f);
        var radius = offset.Length();
        if (radius <= 0.01f)
        {
            return false;
        }

        var side = comp.CombatStrafeSide >= 0 ? 1f : -1f;
        var angle = (legDistance / MathF.Max(radius, 1f)) * side;
        var cos = MathF.Cos(angle);
        var sin = MathF.Sin(angle);
        var rotated = new Vector3((offset.X * cos) - (offset.Y * sin), (offset.X * sin) + (offset.Y * cos), 0f);
        var dest = new Vector3(targetPos.X + rotated.X, targetPos.Y + rotated.Y, npc.Position.Z);

        var nav = NavigationOf(npc, comp).Mesh;
        if (nav.IsLoaded)
        {
            if (!nav.FindNearestPoly(dest, _maneuverSnapRadius, out _, out var snapped))
            {
                return false;
            }

            dest = snapped;
        }

        // Reject a leg that closes the standoff more than the step allows (that side is blocked) so the NPC holds and
        // tries the other side next tick instead of drifting toward the target.
        if (HorizontalDistance(dest, targetPos) < radius - _strafeMinLeg)
        {
            return false;
        }

        comp.SetDestination(dest);
        comp.SetCombatStrafeSide(-comp.CombatStrafeSide);
        return true;
    }

    /// <summary>
    ///     Points the NPC's aim at its combat target as far as its body has turned. Runs after the move/stop dispatch so it
    ///     is the final word on aim for the tick; the WeaponSim reads <see cref="CharacterEntity.AimDirection" /> (pose
    ///     fallback) when it fires, so a slow turner misses a target that circles it.
    /// </summary>
    /// <param name="npc">The NPC whose aim and body yaw are set.</param>
    /// <param name="comp">The NPC's movement component (holds the combat target id).</param>
    /// <param name="facing">The body yaw of this tick, already held to the turn rate.</param>
    private void AimAtCombatTarget(CharacterEntity npc, NpcMovementComponent comp, Quaternion facing)
    {
        if (!_shard.Entities.TryGetValue(comp.CombatTargetId, out var entity) || !NpcTargets.IsValid(entity, out var target))
        {
            return;
        }

        var muzzle = new Vector3(npc.Position.X, npc.Position.Y, npc.Position.Z + npc.AimHeights.Muzzle);
        var chest = new Vector3(target.Position.X, target.Position.Y, target.Position.Z + ((target as CharacterEntity)?.AimHeights ?? AimHeights.Biped).Torso);
        var aim = chest - muzzle;
        if (aim.LengthSquared() <= 0.0001f)
        {
            return;
        }

        aim = Vector3.Normalize(aim);
        var yaw = 2f * MathF.Atan2(facing.Z, facing.W);
        var horizontal = MathF.Sqrt((aim.X * aim.X) + (aim.Y * aim.Y));
        npc.AimDirection = new Vector3(MathF.Sin(yaw) * horizontal, MathF.Cos(yaw) * horizontal, aim.Z);
        npc.Orientation = facing;
    }

    /// <summary>
    ///     Projects each patrol waypoint onto the nearest walkable navmesh point so every leg is actually reachable.
    ///     Without this, a waypoint that sits off the mesh is unreachable: the path ends at the nearest on-mesh point
    ///     but arrival is judged against the raw coordinate, so the NPC never gets close enough to advance. When no
    ///     navmesh is loaded the route is returned unchanged (direct steering reaches the exact point).
    /// </summary>
    /// <param name="route">The raw patrol waypoints to snap.</param>
    /// <returns>The waypoints snapped to the nearest walkable navmesh points, or the original route when no navmesh is loaded.</returns>
    private IReadOnlyList<Vector3> SnapRouteToNavmesh(NavMeshService nav, IReadOnlyList<Vector3> route)
    {
        if (!nav.IsLoaded)
        {
            return route;
        }

        var snapped = new Vector3[route.Count];
        for (var i = 0; i < route.Count; i++)
        {
            snapped[i] = nav.FindNearestPoly(route[i], _patrolSnapRadius, out _, out var closest) ? closest : route[i];
        }

        return snapped;
    }

    /// <summary>
    ///     Patrol-mode pre-pass. When the NPC is idle it either advances to the next waypoint (it has reached the one it
    ///     was heading to) or rejoins the route at the nearest waypoint (it is far off the route, e.g. after an aggro
    ///     interruption), then paths there. While already moving it does nothing — the moving pipeline drives the leg and
    ///     the arrival StopNpc re-arms this pre-pass on the next tick.
    /// </summary>
    /// <param name="npc">The NPC in patrol mode.</param>
    /// <param name="comp">The NPC's movement component (holds the route and current waypoint index).</param>
    /// <param name="dt">The timestep, in seconds.</param>
    private void TickPatrol(CharacterEntity npc, NpcMovementComponent comp, float dt)
    {
        if (comp.IsMoving || comp.PatrolRoute is not { Count: > 0 } route)
        {
            return;
        }

        var current = route[comp.PatrolIndex];
        if (HorizontalDistance(npc.Position, current) <= _patrolArriveRadius)
        {
            // Reached the current waypoint: advance to the next (a single-point route just holds in place).
            if (route.Count <= 1)
            {
                return;
            }

            comp.SetPatrolIndex((comp.PatrolIndex + 1) % route.Count);
        }
        else
        {
            // Off the route (resuming after another mode took over): rejoin at the nearest waypoint.
            comp.SetPatrolIndex(NearestWaypointIndex(route, npc.Position));
        }

        comp.SetDestination(route[comp.PatrolIndex]);
    }

    /// <summary>
    ///     Wander-mode pre-pass. While idle it counts down a random dwell, then picks a new accessible point within the
    ///     wander circle and paths there (setting the dwell for the next leg). While moving it does nothing; the arrival
    ///     StopNpc re-arms this pre-pass on the next tick.
    /// </summary>
    /// <param name="npc">The NPC in wander mode.</param>
    /// <param name="comp">The NPC's movement component (holds the wander area and pause timer).</param>
    /// <param name="dt">The timestep, in seconds.</param>
    private void TickWander(CharacterEntity npc, NpcMovementComponent comp, float dt)
    {
        if (comp.IsMoving)
        {
            return;
        }

        comp.DecrementWanderPauseTimer(dt);
        if (comp.WanderPauseTimer > 0f)
        {
            return;
        }

        if (!TryPickWanderPoint(npc, comp, out var point))
        {
            comp.ResetWanderPauseTimer(_wanderRetryDelay);
            return;
        }

        comp.SetDestination(point);
        comp.ResetWanderPauseTimer(_wanderPauseMin + ((_wanderPauseMax - _wanderPauseMin) * _rand.NextSingle()));
    }

    /// <summary>
    ///     Picks the next wander target: a random navmesh-accessible point within the wander circle, falling back to a
    ///     uniformly random point in the disk when no navmesh is reachable (the strategy then steers directly).
    /// </summary>
    /// <param name="npc">The NPC in wander mode.</param>
    /// <param name="comp">The NPC's movement component (holds the wander center and radius).</param>
    /// <param name="point">Receives the chosen wander target point.</param>
    /// <returns>True when a point was found; false when the wander area yielded none.</returns>
    private bool TryPickWanderPoint(CharacterEntity npc, NpcMovementComponent comp, out Vector3 point)
    {
        var nav = NavigationOf(npc, comp).Mesh;
        if (nav.TryFindRandomPointWithinCircle(comp.WanderCenter, comp.WanderRadius, out point))
        {
            return true;
        }

        // No navmesh (or none reachable): a uniform random point in the disk keeps wander working via direct steering.
        var angle = _rand.NextSingle() * (2f * MathF.PI);
        var r = comp.WanderRadius * MathF.Sqrt(_rand.NextSingle());
        point = comp.WanderCenter + new Vector3(MathF.Cos(angle) * r, MathF.Sin(angle) * r, 0f);
        return true;
    }

    /// <summary>
    ///     First half of the moving-NPC tick: pushes the goal, probes ground, checks arrival, and computes the
    ///     steering inline only when the NPC has no crowd agent. Crowd NPCs defer their steering to
    ///     <see cref="FinishMovingNpc" />, after the shared simulation has run.
    /// </summary>
    /// <param name="npc">The NPC being stepped.</param>
    /// <param name="comp">The NPC's movement component.</param>
    /// <param name="dt">The timestep, in seconds.</param>
    /// <returns>The state to resume with after the crowd step, or null when the NPC was stopped here.</returns>
    private MovingStep? BeginMovingNpc(CharacterEntity npc, NpcMovementComponent comp, float dt)
    {
        var physics = _shard.Physics;
        var agent = comp.CrowdAgent;

        // 1. Refresh the goal periodically (and on the first tick after a destination change). The crowd keeps its
        //    own re-plan throttle (targetReplanDelay), so this cadence is an upper bound, not a re-path rate.
        comp.DecrementRepathTimer(dt);
        if (comp.RepathTimer <= 0f)
        {
            if (agent != null)
            {
                var crowd = comp.Navigation!.Crowd;
                if (!comp.HasRequestedGoal || !crowd.HasRoute(agent) || Vector3.DistanceSquared(comp.RequestedGoal, comp.Destination) > _goalMoveTolerance * _goalMoveTolerance)
                {
                    crowd.RequestGoal(agent, comp.Destination, out var arrival);
                    comp.NoteRequestedGoal(comp.Destination, arrival);
                }
            }
            else
            {
                comp.Strategy.SetDestination(comp.Destination);
            }

            comp.ResetRepathTimer(_repathInterval);
        }

        // 2. Probe for ground. This drives air control.
        var grounded = ProbeGround(npc, comp, dt);

        // 3. Arrival check. The crowd path judges arrival against the live stored destination; the path strategy
        //    keeps judging it against the destination it was last given, exactly as before.
        if (agent != null ? HasReachedDestination(npc, comp, agent) : comp.Strategy.HasArrived(npc.Position))
        {
            StopNpc(npc, comp, true);
            return null;
        }

        var desired = Vector3.Zero;
        if (agent == null)
        {
            comp.Strategy.Speed = comp.TargetSpeed;
            comp.Strategy.Tick(dt, npc.Position, out var steering);
            desired = new Vector3(steering.X, steering.Y, 0f);
            if (desired.LengthSquared() > 0.01f)
            {
                desired *= grounded || comp.LastAssistTicksAgo <= _stepAssistControlTicks ? 1f : _airControlMultiplier;
            }
        }

        return new MovingStep
        {
            Npc = npc,
            Comp = comp,
            Grounded = grounded,
            Agent = agent,
            Desired = desired,
        };
    }

    /// <summary>
    ///     Second half of the moving-NPC tick, after the crowd has planned every agent: take the planned velocity,
    ///     copy across the crowd's positional de-overlap, then run the assists, motor and broadcast state exactly
    ///     as the single-pass version did.
    /// </summary>
    /// <param name="step">The state carried over from <see cref="BeginMovingNpc" />.</param>
    /// <param name="dt">The timestep, in seconds.</param>
    private void FinishMovingNpc(MovingStep step, float dt)
    {
        var npc = step.Npc;
        var comp = step.Comp;
        var physics = _shard.Physics;
        var grounded = step.Grounded;
        var desired = step.Desired;

        // 3b. Crowd steering. Read the velocity planned for this agent; the crowd's own position integration is
        //     discarded (physics is authoritative) except for the bounded de-overlap share copied below.
        if (step.Agent is { } agent)
        {
            UpdateJam(npc, comp, agent);
            if (comp.Navigation!.Crowd.TryReadVelocity(agent, out var planned))
            {
                desired = planned;
                if (desired.LengthSquared() > 0.01f)
                {
                    desired *= grounded || comp.LastAssistTicksAgo <= _stepAssistControlTicks ? 1f : _airControlMultiplier;
                }
            }
            else
            {
                // No usable route (unreachable or off-mesh goal): steer straight at it, which is what the path
                // strategy did when FindPath returned nothing.
                desired = SteerDirectly(npc, comp, grounded);
            }
        }

        // 4a. A detour around something the NPC got stuck on goes before the planned route until it's walked.
        if (comp.HasDetour)
        {
            desired = SteerDetour(npc, comp, desired, dt);
        }

        // 4b. Local avoidance: the navmesh has no deployables, and a big body still catches on rocks the mesh goes around.
        //     NPC-versus-NPC avoidance is the crowd's job.
        desired = ApplyObstacleAvoidance(npc, comp, desired, dt);

        TraceCrowdDecision(npc, comp, step.Agent, desired);

        var climb = 0f;
        if (npc.IsClimber && desired.LengthSquared() > 0.01f
            && physics.TryProbeAheadGround(npc, desired, npc.BodySize.Radius + _climberLedgeProbeDistance, _climberLedgeProbeUp, _bipedStepProbeDown, out _, out var ledgeHeight, out var ledgeNormal)
            && ledgeHeight > _minStepLift && ledgeHeight <= _climberMaxLedge && ledgeNormal.Z >= _climberMinNormalZ)
        {
            climb = comp.TargetSpeed;
        }

        // 5. Traverse assist: a collision-based ledge step-up (the navmesh surface-follow and gap hop were removed).
        if (grounded && !npc.IsClimber && desired.LengthSquared() > 0.01f)
        {
            var maxStep = (comp.Navigation?.Agent.AgentMaxClimb ?? _bipedMaxStepHeight) + _stepTolerance;
            if (physics.TryProbeAheadGround(npc, desired, npc.BodySize.Radius + _stepProbeBeyondBody, maxStep + _stepProbeAbove, _bipedStepProbeDown, out _, out var aheadHeight, out var surfaceNormal))
            {
                var walkable = Vector3.Dot(surfaceNormal, Vector3.UnitZ) >= _bipedStepMinSurfaceZ;
                var lift = aheadHeight + _bipedStepClearance;
                if (aheadHeight > _minStepLift && aheadHeight <= maxStep && IsSlow(npc) && walkable && comp.StepUpAccumulator + lift <= maxStep + _bipedStepClearance)
                {
                    // Stalled against a climbable ledge (or the raised floor of a small hole) ahead: lift just enough to clear it so the
                    // motor carries it over. The nudge is a position teleport (no velocity change), so it's gated on IsSlow and capped by
                    // StepUpAccumulator to keep it from re-firing every tick against a face the biped can't climb.
                    physics.NudgeNpcPosition(npc, new Vector3(0f, 0f, lift));
                    comp.AccumulateStepUp(lift);
                    comp.RecordAssist("step-up", lift);
                    _logger.Information(
                        "[NpcAssist] entity={EntityId} STEP-UP lift={Lift:F2} aheadHeight={AH:F2} normZ={NZ:F2} stepAcc={SA:F2} pos=({PX:F1},{PY:F1},{PZ:F1})",
                        npc.EntityId,
                        lift,
                        aheadHeight,
                        surfaceNormal.Z,
                        comp.StepUpAccumulator,
                        npc.Position.X,
                        npc.Position.Y,
                        npc.Position.Z);
                }
                else if (aheadHeight <= _minStepLift)
                {
                    // The forward surface is now level with (or below) the NPC: it has cleared the ledge, so open the lift budget again.
                    comp.ResetStepUp();
                }
            }
        }
        else
        {
            // Not grounded / not moving: the stall is over, so open the lift budget for the next one.
            comp.ResetStepUp();
        }

        // 6. Stuck: an NPC that wants to move but hardly does walks a detour, and gives up after a few.
        if (grounded && desired.LengthSquared() > 0.01f && !comp.HasDetour && !TouchesTarget(npc, comp))
        {
            if (comp.UpdateStuckTracking(npc.Position, dt, _stuckMinDisplacement, _stuckDuration))
            {
                // Detours that got it closer worked, only the ones in a row at the same spot count
                if (HorizontalDistance(npc.Position, comp.Destination) < comp.DetourStartDistance - _detourProgress)
                {
                    comp.ResetDetours();
                }

                if (comp.DetourAttempts < _maxDetours)
                {
                    BeginDetour(npc, comp, desired);
                }
                else
                {
                    _logger.Warning("NPC {entityId} is stuck at {position} while trying to reach {destination}", npc.EntityId, npc.Position, comp.Destination);
                    _shard.EventBus.Enqueue(new NpcStuckEvent(npc.EntityId, npc.Position, comp.Destination));
                    StopNpc(npc, comp);
                    return;
                }
            }
        }
        else
        {
            comp.ResetStuckTracking();
        }

        // 7. Orientation: bipeds yaw around Z. While in combat the body faces the combat target (CombatFacing) rather
        //    than the movement direction, so it strafes / backs off / flanks while keeping its aim on the target.
        var orientation = comp.HasCombatFacing
            ? CreateBipedOrientation(npc, comp, comp.CombatFacing, dt)
            : CreateBipedOrientation(npc, comp, desired, dt);

        // 8. Publish the desired velocity; physics applies the bounded motor during the next fixed timestep.
        physics.SetNpcSteering(npc, desired, GetMaxAcceleration(comp), orientation, climb);

        // 9. Update the entity's reported state for same-tick systems and the next physics broadcast.
        npc.Velocity = desired;
        if (desired.LengthSquared() > 0.01f)
        {
            npc.Orientation = orientation;
            npc.AimDirection = comp.HasCombatFacing ? Vector3.Normalize(comp.CombatFacing) : Vector3.Normalize(desired);
        }

        // 10. Publish the movement state: Falling when airborne, else Running/Walking/Standing from the input speed; the Movement
        //     flag tracks whether we are steering, and Sprint/Crouch come from the behavior toggles.
        npc.MovementState = BuildMovementState(comp, grounded, desired.Length(), desired.LengthSquared() > 0.01f);

        // Combat: face/aim the target after steering so the WeaponSim (which runs later this tick) shoots where the
        // NPC looks, whether it is approaching, strafing, or holding. Overrides the movement-direction aim set above.
        if (comp.HasCombat)
        {
            AimAtCombatTarget(npc, comp, orientation);
        }
    }

    /// <summary>
    ///     Straight-at-the-goal steering, used when the crowd has no usable route. Mirrors what
    ///     <see cref="NavMeshPathStrategy" /> does when <see cref="NavMeshService.FindPath" /> returns nothing,
    ///     including steering at the fixed goal rather than the live destination so a self-anchored destination
    ///     cannot pull the NPC indefinitely.
    /// </summary>
    /// <param name="npc">The NPC being steered.</param>
    /// <param name="comp">The NPC's movement component (holds the goal and gait).</param>
    /// <param name="grounded">Whether the NPC is currently grounded (air control scales the input down).</param>
    /// <returns>The desired horizontal velocity.</returns>
    private Vector3 SteerDirectly(CharacterEntity npc, NpcMovementComponent comp, bool grounded)
    {
        if (!comp.HasRequestedGoal)
        {
            return Vector3.Zero;
        }

        var to = new Vector3(comp.ArrivalGoal.X - npc.Position.X, comp.ArrivalGoal.Y - npc.Position.Y, 0f);
        var dist = to.Length();
        if (dist <= 0.001f)
        {
            return Vector3.Zero;
        }

        var desired = (to / dist) * comp.TargetSpeed;
        if (desired.LengthSquared() > 0.01f)
        {
            desired *= grounded || comp.LastAssistTicksAgo <= _stepAssistControlTicks ? 1f : _airControlMultiplier;
        }

        return desired;
    }

    private void MakeRoom(CharacterEntity npc, NpcMovementComponent comp)
    {
        if (comp.CrowdAgent is not { } agent || comp.Navigation is not { } navigation || comp.Behavior.CurrentResolved.HoldsNest
            || npc.HasCombatFlag(CombatFlag.RestrictMovement | CombatFlag.KnockDown)
            || !navigation.Crowd.TryReadPush(agent, out var push))
        {
            if (comp.Pushed)
            {
                comp.Pushed = false;
                _shard.Physics.StopNpcSteering(npc, GetBrakeAcceleration(comp), npc.Orientation);
            }

            return;
        }

        comp.Pushed = true;
        _shard.Physics.SetNpcSteering(npc, push, GetMaxAcceleration(comp), npc.Orientation);
    }

    private bool ProbeGround(CharacterEntity npc, NpcMovementComponent comp, out Vector3 normal)
    {
        var physics = _shard.Physics;
        if (!npc.IsClimber)
        {
            return physics.TryGroundProbe(npc, GroundProbeRange(npc), _bipedMinNormalZ, out _, out normal);
        }

        return physics.TryGroundProbe(npc, GroundProbeRange(npc), _climberMinNormalZ, out _, out normal)
            || physics.TryGroundProbeToward(npc, -comp.GroundNormal, _groundProbeRange, _climberMinNormalZ, out normal);
    }

    private void CollectObstacles()
    {
        foreach (var list in _obstacleCells.Values)
        {
            list.Clear();
        }

        if (_shard.Settings.CrowdObstacles)
        {
            foreach (var entity in _shard.Entities.Values)
            {
                NavigationLayer? layer = null;
                Vector3 velocity;
                switch (entity)
                {
                    case CharacterEntity { IsAlive: true } character:
                        layer = character.NpcMovement?.Navigation;
                        velocity = character.Velocity;
                        break;
                    case VehicleEntity vehicle:
                        velocity = vehicle.Velocity;
                        break;
                    case DeployableEntity:
                        velocity = Vector3.Zero;
                        break;
                    default:
                        continue;
                }

                if (!_shard.Physics.TryGetBodyExtent(entity.EntityId, out var radius, out var height))
                {
                    continue;
                }

                var cell = ((int)MathF.Floor(entity.Position.X / _obstacleCellSize), (int)MathF.Floor(entity.Position.Y / _obstacleCellSize));
                if (!_obstacleCells.TryGetValue(cell, out var list))
                {
                    list = [];
                    _obstacleCells[cell] = list;
                }

                list.Add(new Obstacle(entity.EntityId, entity.Position, velocity, radius, height, layer));
            }
        }
    }

    private void SyncObstaclesAround(CharacterEntity npc, NavigationLayer navigation)
    {
        int cellX = (int)MathF.Floor(npc.Position.X / _obstacleCellSize);
        int cellY = (int)MathF.Floor(npc.Position.Y / _obstacleCellSize);
        for (int y = cellY - 1; y <= cellY + 1; y++)
        {
            for (int x = cellX - 1; x <= cellX + 1; x++)
            {
                if (!_obstacleCells.TryGetValue((x, y), out var list))
                {
                    continue;
                }

                foreach (var obstacle in list)
                {
                    if (obstacle.EntityId == npc.EntityId || ReferenceEquals(obstacle.Layer, navigation))
                    {
                        continue;
                    }

                    var reach = _obstacleReach + obstacle.Radius + npc.BodySize.Radius;
                    if (Vector3.DistanceSquared(obstacle.Position, npc.Position) <= reach * reach)
                    {
                        navigation.Crowd.SyncObstacle(obstacle.EntityId, obstacle.Position, obstacle.Velocity, obstacle.Radius, obstacle.Height);
                    }
                }
            }
        }
    }

    /// <summary>
    ///     Feels ahead with rays at the body's center and edges. When something solid that isn't walkable ground is in
    ///     the way (a deployable, a rock, a wall), the NPC turns to the closest free heading, trying the side it already
    ///     turned to first, so it slides along the obstacle instead of pressing into it.
    /// </summary>
    /// <param name="npc">The NPC being steered.</param>
    /// <param name="comp">The NPC's movement component.</param>
    /// <param name="desired">The desired steering velocity before avoidance.</param>
    /// <param name="dt">The timestep, in seconds.</param>
    /// <returns>The steering velocity with the commanded speed kept.</returns>
    private Vector3 ApplyObstacleAvoidance(CharacterEntity npc, NpcMovementComponent comp, Vector3 desired, float dt)
    {
        // A climber goes up the ledges a walker would steer around, the climb probe needs to see them straight ahead
        var speed = desired.Length();
        if (speed <= 0.1f || npc.IsClimber)
        {
            return desired;
        }

        if (comp.AvoidRecheckTimer > 0f && comp.AvoidSide == 0)
        {
            comp.AvoidRecheckTimer -= dt;
            return desired;
        }

        var forward = desired / speed;
        var look = npc.BodySize.Radius + MathF.Max(_avoidMinLookAhead, speed * _avoidLookAheadSeconds);

        // A wall behind the goal isn't in the way, e.g. the rock a player stands with their back to
        if (comp.IsMoving)
        {
            look = MathF.Min(look, HorizontalDistance(npc.Position, comp.Destination));
        }

        if (FreeDistance(npc, comp, forward, look, out var blockNormal) >= look)
        {
            comp.TickAvoidClear(dt, _avoidForgetSeconds);
            comp.AvoidRecheckTimer = _avoidRecheckSeconds;
            return desired;
        }

        var side = comp.AvoidSide;
        if (side == 0)
        {
            // Slide along the obstacle toward where the wall leans away, a coin flip when it's square on
            var lean = (forward.X * blockNormal.Y) - (forward.Y * blockNormal.X);
            side = MathF.Abs(lean) > 0.2f ? MathF.Sign(-lean) : (_rand.Next(2) == 0 ? -1 : 1);
        }

        var best = forward;
        var bestFree = 0f;
        foreach (var turnSide in (ReadOnlySpan<int>)[side, -side])
        {
            for (var step = 1; step <= _avoidSteps; step++)
            {
                var heading = Rotate(forward, turnSide * step * _avoidStepDegrees * (MathF.PI / 180f));
                var free = FreeDistance(npc, comp, heading, look, out _);
                if (free >= look)
                {
                    comp.KeepAvoidSide(turnSide);
                    return heading * speed;
                }

                if (free > bestFree)
                {
                    best = heading;
                    bestFree = free;
                }
            }
        }

        // Boxed in, take the heading with the most room, the stuck detour takes over if that doesn't get it anywhere
        comp.KeepAvoidSide(side);
        return best * speed;
    }

    // Shortest distance to a wall from the body's center and both edges. Other NPCs don't block, the crowd logic handles
    // them, and neither does the target, since that's where the NPC wants to go.
    private float FreeDistance(CharacterEntity npc, NpcMovementComponent comp, Vector3 heading, float distance, out Vector3 normal)
    {
        normal = Vector3.Zero;
        var radius = npc.BodySize.Radius;
        var height = MathF.Max(_bipedMaxStepHeight + _bipedStepClearance, MathF.Min(npc.BodySize.Height * 0.3f, _avoidMaxProbeHeight));
        var center = npc.Position + new Vector3(0f, 0f, height);
        var across = new Vector3(-heading.Y, heading.X, 0f) * (radius * 0.9f);
        var free = distance;

        foreach (var offset in (ReadOnlySpan<Vector3>)[Vector3.Zero, across, -across])
        {
            var from = center + offset;
            var hit = _shard.Physics.SegmentRayCast(from, from + (heading * distance), npc.EntityId, ignoreNpcs: true);
            if (!hit.Hit || hit.Normal.Z >= _avoidWalkableNormalZ || (hit.HitEntityId != 0 && (hit.HitEntityId == comp.CombatTargetId || hit.HitEntityId == comp.TargetId)))
            {
                continue;
            }

            if (hit.T < free)
            {
                free = hit.T;
                normal = hit.Normal;
            }
        }

        return free;
    }

    // A chase ends at the target's center, so the bodies meet before it arrives, that's not being stuck
    private bool TouchesTarget(CharacterEntity npc, NpcMovementComponent comp)
    {
        foreach (var id in (ReadOnlySpan<ulong>)[comp.CombatTargetId, comp.TargetId])
        {
            if (id != 0 && _shard.Entities.TryGetValue(id, out var entity) && entity is CharacterEntity target
                && HorizontalDistance(npc.Position, target.Position) <= npc.BodySize.Radius + target.BodySize.Radius + _touchMargin)
            {
                return true;
            }
        }

        return false;
    }

    // Off to the side it already turned to, the other one on every second attempt, at a random angle and length. A way that
    // is blocked right away tries the other side, if both are, the NPC backs off.
    private void BeginDetour(CharacterEntity npc, NpcMovementComponent comp, Vector3 desired)
    {
        var forward = Vector3.Normalize(new Vector3(desired.X, desired.Y, 0f));
        var side = comp.AvoidSide != 0 ? comp.AvoidSide : (_rand.Next(2) == 0 ? -1 : 1);
        if (comp.DetourAttempts % 2 == 1)
        {
            side = -side;
        }

        var radius = MathF.Max(npc.BodySize.Radius, 0.5f);
        Vector3? point = null;
        foreach (var turnSide in (ReadOnlySpan<int>)[side, -side])
        {
            var degrees = _detourMinDegrees + (_rand.NextSingle() * (_detourMaxDegrees - _detourMinDegrees));
            var heading = Rotate(forward, turnSide * degrees * (MathF.PI / 180f));
            var length = MathF.Max(_detourMinLength, radius * (_detourMinBodies + (_rand.NextSingle() * (_detourMaxBodies - _detourMinBodies))));
            var free = FreeDistance(npc, comp, heading, length + radius, out _) - radius;
            if (free >= length * 0.5f)
            {
                point = npc.Position + (heading * MathF.Min(length, free));
                side = turnSide;
                break;
            }
        }

        point ??= npc.Position + (Rotate(forward, MathF.PI + ((_rand.NextSingle() - 0.5f) * 0.8f)) * MathF.Max(_detourMinLength, radius * _detourMinBodies));

        if (comp.Navigation?.Mesh is { IsLoaded: true } mesh && mesh.FindNearestPoly(point.Value, radius * 2f, out _, out var onMesh))
        {
            point = onMesh;
        }

        var distance = Vector3.Distance(new Vector3(npc.Position.X, npc.Position.Y, 0f), new Vector3(point.Value.X, point.Value.Y, 0f));
        comp.KeepAvoidSide(side);
        comp.BeginDetour(point.Value, (distance / MathF.Max(desired.Length(), 1f)) + _detourExtraSeconds, HorizontalDistance(npc.Position, comp.Destination));
        _logger.Debug("NPC {EntityId} is stuck at {Position}, detour {Attempt} to {Point}", npc.EntityId, npc.Position, comp.DetourAttempts, point.Value);
    }

    private NavigationLayer NavigationOf(CharacterEntity npc, NpcMovementComponent comp)
    {
        if (comp.Navigation != null)
        {
            return comp.Navigation;
        }

        var layer = _shard.Navigation.For(npc);
        _logger.Debug("NPC {EntityId} with a body radius of {Radius:F1} uses the navmesh for radius {AgentRadius}", npc.EntityId, npc.BodySize.Radius, layer.Agent.AgentRadius);
        comp.Navigation = layer;
        if (comp.Strategy is NavMeshPathStrategy path)
        {
            path.DropLinks = npc.UsesDropLinks;
            path.NavMesh = layer.Mesh;
        }

        return layer;
    }

    private void TickStoppedNpc(CharacterEntity npc, NpcMovementComponent comp, float dt)
    {
        TickStoppedBiped(npc, comp, dt);
    }

    private void TickStoppedBiped(CharacterEntity npc, NpcMovementComponent comp, float dt)
    {
        // Steer the body to a stop while the brake is active, then let the motor sleep. While in combat the body keeps
        // rotating to face the target (CombatFacing) even as it brakes/holds, so it tracks a target that moves off-line.
        var facing = comp.HasCombatFacing ? CreateBipedOrientation(npc, comp, comp.CombatFacing, dt) : npc.Orientation;
        if (comp.BrakeTimer > 0f)
        {
            comp.DecrementBrakeTimer(dt);
            _shard.Physics.StopNpcSteering(npc, GetBrakeAcceleration(comp), facing);
        }
        else if (IsSlow(npc))
        {
            _shard.Physics.DisableNpcSteering(npc);
        }

        // Always recompute the movement state so it keeps tracking the live condition once the brake expires (fixes the state
        // getting "stuck", e.g. in Falling, after arriving). Use the ground probe for Falling and the real (decaying) horizontal
        // velocity for the Running -> Walking -> Standing coast-out. No steering input here, so the Movement flag is off.
        var grounded = ProbeGround(npc, comp, dt);
        var bodyVel = _shard.Physics.GetNpcVelocity(npc);
        var horizontalSpeed = new Vector3(bodyVel.X, bodyVel.Y, 0f).Length();
        npc.MovementState = BuildMovementState(comp, grounded, horizontalSpeed, isSteering: false);

        if (comp.HasCombat)
        {
            AimAtCombatTarget(npc, comp, facing);
            _shard.Physics.SetNpcOrientation(npc, npc.Orientation);
        }
    }

    private void StopNpc(CharacterEntity npc, NpcMovementComponent comp, bool arrived = false)
    {
        comp.Stop();

        // Drop the crowd goal too: an agent with a live target keeps being planned and would re-accelerate the
        // body against the brake. The agent itself stays registered so the others still walk around a standing NPC.
        if (comp.CrowdAgent is { } agent)
        {
            comp.Navigation!.Crowd.ResetGoal(agent, arrived);
        }

        _shard.Physics.StopNpcSteering(npc, GetBrakeAcceleration(comp), npc.Orientation);
        npc.MovementState = (short)((byte)Movestate.Standing << 8);
    }

    /// <summary>
    ///     One Debug-level line per NPC per second comparing the heading the NPC is actually given against the
    ///     heading to its destination, with the crowd's own state alongside it. The crowd's failure modes are
    ///     invisible from outside: an agent that is off-mesh, or whose target it could not route to, yields a
    ///     velocity unrelated to the destination, and that reads as "the NPCs are moving strangely" rather than
    ///     as a diagnosable state. Heading divergence is the number that separates a steering bug from a
    ///     behaviour bug. Gated behind <see cref="GameServerSettings.CrowdDebugLogging" /> so the trace can be
    ///     silenced without also silencing every other Debug-level message.
    /// </summary>
    private void TraceCrowdDecision(CharacterEntity npc, NpcMovementComponent comp, DtCrowdAgent? agent, Vector3 desired)
    {
        if (!_shard.Settings.CrowdDebugLogging || !_logger.IsEnabled(LogEventLevel.Debug) || _traceTick % _traceCadence != 0)
        {
            return;
        }

        var toDest = new Vector3(comp.Destination.X - npc.Position.X, comp.Destination.Y - npc.Position.Y, 0f);
        var heading = desired.LengthSquared() > 0.0001f ? AngleOf(desired) : float.NaN;
        var destHeading = toDest.LengthSquared() > 0.0001f ? AngleOf(toDest) : float.NaN;

        // How far the body sits from the walkable mesh. PIN's own pathfinding searches with a 200u extent, so an
        // NPC can path fine while standing nowhere near the mesh — and the crowd, which places agents with a
        // reach of about one agent radius, marks such an agent invalid and stops steering it entirely.
        var meshGap = NavigationOf(npc, comp).Mesh.FindNearestPoly(npc.Position, 200f, out _, out var onMesh)
            ? (onMesh - npc.Position).Length()
            : float.NaN;

        _logger.Debug(
            "NPC {EntityId} steer: mode={Mode} destDist={DestDist:F1} meshGap={MeshGap:F1} state={State} target={Target} speed={Speed:F1} heading={Heading:F0} destHeading={DestHeading:F0} diverge={Diverge:F0}",
            npc.EntityId,
            comp.Mode,
            toDest.Length(),
            meshGap,
            agent?.state.ToString() ?? "none",
            agent?.targetState.ToString() ?? "none",
            desired.Length(),
            heading,
            destHeading,
            float.IsNaN(heading) || float.IsNaN(destHeading) ? float.NaN : AngleDifference(heading, destHeading));
    }

    /// <summary>
    ///     Keeps the NPC's crowd agent present and in step with its real body. Agents are created lazily so the
    ///     order of navmesh load versus NPC spawn does not matter, and idle NPCs keep one because a standing NPC is
    ///     still something the others have to walk around.
    /// </summary>
    /// <param name="npc">The NPC to sync.</param>
    /// <param name="comp">The NPC's movement component (holds the agent and current gait).</param>
    private void SyncCrowdAgent(CharacterEntity npc, NpcMovementComponent comp)
    {
        // Without a body there's no size to pick a crowd by yet
        NavigationOf(npc, comp).Mesh.Prefetch(npc.Position, _tilePrefetchRadius);
        if (comp.Navigation is not { Crowd.IsEnabled: true } navigation)
        {
            return;
        }

        var crowd = navigation.Crowd;

        comp.CrowdAgent ??= crowd.AcquireAgent(npc.EntityId, npc.Position, npc.BodySize, comp.TargetSpeed, GetMaxAcceleration(comp), npc.UsesDropLinks);
        if (comp.CrowdAgent is not { } agent)
        {
            return;
        }

        // The crowd integrates its own positions; without this it plans from poses nothing occupies.
        if (agent.state != DtCrowdAgentState.DT_CROWDAGENT_STATE_OFFMESH)
        {
            crowd.SyncPose(agent, npc.Position);
        }

        SyncObstaclesAround(npc, navigation);

        crowd.SetSpeed(agent, comp.TargetSpeed, GetMaxAcceleration(comp));
    }

    /// <summary>Drops a dead NPC's crowd agent so the corpse stops occupying space in the simulation.</summary>
    /// <param name="npc">The NPC whose agent is released.</param>
    /// <param name="comp">The NPC's movement component.</param>
    private void ReleaseCrowdAgent(CharacterEntity npc, NpcMovementComponent comp)
    {
        if (comp.CrowdAgent == null)
        {
            return;
        }

        comp.Navigation!.Crowd.RemoveAgent(npc.EntityId);
        comp.CrowdAgent = null;
    }

    private readonly record struct Obstacle(ulong EntityId, Vector3 Position, Vector3 Velocity, float Radius, float Height, NavigationLayer? Layer);

    /// <summary>
    ///     Per-NPC state carried from the goal/steering pre-pass to the post-crowd pass, so the shard is walked
    ///     twice per tick without re-probing the ground or re-deriving the movement mode.
    /// </summary>
    private struct MovingStep
    {
        public CharacterEntity Npc;
        public NpcMovementComponent Comp;
        public bool Grounded;
        public DtCrowdAgent? Agent;
        public Vector3 Desired;
    }

    /// <summary>Where a pet's owner is, for following (see <see cref="PetAnchorOf" />).</summary>
    /// <param name="Position">The owner's position, or its vehicle's.</param>
    /// <param name="Velocity">How fast that moves.</param>
    /// <param name="Facing">Which way the owner (or vehicle) looks.</param>
    /// <param name="BodyId">The entity the ground probe skips: the owner, or what it sits in.</param>
    /// <param name="Seated">The owner sits in a vehicle or turret.</param>
    /// <param name="Airborne">The owner (or its vehicle) is off the ground.</param>
    private readonly record struct PetAnchor(Vector3 Position, Vector3 Velocity, Vector3 Facing, ulong BodyId, bool Seated, bool Airborne);
}
