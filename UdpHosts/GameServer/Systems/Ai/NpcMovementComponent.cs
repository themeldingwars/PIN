#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using DotRecast.Detour.Crowd;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Entities.Vehicle;
using GameServer.Enums;
using GameServer.Navigation;
using GameServer.Systems.Ai.Behavior;
using GameServer.Systems.Combat;

namespace GameServer.Systems.Ai;

/// <summary>Precomputed NPC movement speeds (see <see cref="NpcSpeedCalculator" />), the turn rate in degrees per second, 0 for no limit.</summary>
public readonly record struct NpcSpeeds(float Run, float Sprint, float Crouch, float TurnRate = 0f);

/// <summary>
///     Per-NPC movement state, owned by a <see cref="CharacterEntity" />.
///     Created on spawn for NPCs; the active <see cref="Strategy" /> is swapped in Phase 2 (Crowd) with no other changes.
/// </summary>
public sealed class NpcMovementComponent
{
    private float _stuckTime;
    private Vector3 _stuckReferencePosition;
    private bool _hasStuckReference;
    private float _petBestGap = float.MaxValue; // the closest a following pet got to its owner (UpdatePetProgress)

    public NpcMovementComponent(CharacterEntity owner, INavigationStrategy strategy, NpcBehaviorConfig behavior, NpcSpeeds speeds)
    {
        Owner = owner;
        Strategy = strategy;
        Behavior = behavior;
        Speeds = speeds;
        Mode = NpcMovementMode.Idle;
        GroundNormal = Vector3.UnitZ;
    }

    public CharacterEntity Owner { get; }
    public INavigationStrategy Strategy { get; }

    /// <summary>
    ///     The NPC's agent in the shard's shared crowd simulation, assigned by <see cref="NpcMovementSystem" /> on
    ///     the tick it is created. Null while the NPC is steered by <see cref="Strategy" /> instead — no navmesh,
    ///     crowd disabled, or the goal could not be placed on the mesh.
    /// </summary>
    public DtCrowdAgent? CrowdAgent { get; set; }

    public NavigationLayer? Navigation { get; set; }

    public NpcBehaviorConfig Behavior { get; }

    /// <summary>The herd or squad the NPC fights with, null for one on its own.</summary>
    public NpcGroup? Group { get; set; }

    /// <summary>Gave up a chase and walks back to its home, it only fights again once it gets hit.</summary>
    public bool IsReturning { get; set; }

    /// <summary>When it was last damaged, in shard time.</summary>
    public ulong LastDamagedAt { get; set; }

    public NpcSpeeds Speeds { get; }
    public Vector3 Destination { get; private set; }

    /// <summary>
    ///     The goal the navigation layer was last actually given, as opposed to <see cref="Destination" /> which
    ///     behaviors keep re-anchoring. Arrival must be judged against this: a destination recomputed relative to
    ///     the NPC's own position each tick — combat's back-off always points <c>CombatDist</c> away from where the
    ///     NPC now stands — is by construction unreachable, so checking against it means the NPC never arrives and
    ///     retreats forever. Navigation refreshes this at repath cadence: the fixed point the route was built to.
    /// </summary>
    public Vector3 RequestedGoal { get; private set; }

    public Vector3 ArrivalGoal { get; private set; }

    public int ParkedTicks { get; set; }

    public int SlotMoves { get; private set; }

    public bool Pushed { get; set; }

    public int JamTicks { get; set; }

    public Vector3 JamAnchor { get; set; }

    public int YieldTicks { get; set; }

    public bool HasRequestedGoal { get; private set; }

    public bool IsMoving { get; private set; }

    public bool Commanded { get; private set; }
    public NpcMovementMode Mode { get; private set; }
    public float RepathTimer { get; private set; }
    public bool Grounded { get; private set; } = true;
    public Vector3 GroundNormal { get; private set; }

    /// <summary>How long the body has been still without ground under its probe.</summary>
    public float SupportedSeconds { get; set; }
    public float BrakeTimer { get; private set; }

    // Follow mode: the NPC continuously trails a target entity, closing the gap until it is within
    // LeashRadius and holding there until the target moves out of range again. TargetId == 0 means no target.
    public ulong TargetId { get; private set; }
    public float LeashRadius { get; private set; }
    public bool HasTarget => TargetId != 0;

    // Patrol mode: the NPC walks a fixed route of waypoints in sequence (cyclically). The route is retained across
    // higher-priority modes (follow / manual move), so clearing those resumes patrol from PatrolIndex. PatrolIndex
    // is the waypoint the NPC is currently heading to; the movement system advances it on arrival and re-picks the
    // nearest waypoint when the NPC is far off the route (e.g. after an aggro interruption).
    public IReadOnlyList<Vector3>? PatrolRoute { get; private set; }
    public int PatrolIndex { get; private set; }
    public bool HasPatrol => PatrolRoute is { Count: > 0 };

    public bool PatrolRun { get; private set; }

    // Wander mode: the NPC roams within a circle (WanderCenter / WanderRadius), picking a new navmesh-accessible
    // point after each idle pause. WanderPauseTimer counts down only while the NPC is stopped, giving a random
    // dwell between legs. WanderRadius <= 0 means wander is off.
    public Vector3 WanderCenter { get; private set; }
    public float WanderRadius { get; private set; }
    public float WanderPauseTimer { get; private set; }
    public bool HasWander => WanderRadius > 0f;

    // Combat mode: the NPC holds a standoff distance from a combat target. The outer behavior system decides aggro and
    // sets this goal; the movement system steers to keep the horizontal gap at CombatDist (approach if farther, back off
    // under CombatMinDist, hold otherwise). CombatTargetId == 0 means not in combat.
    public ulong CombatTargetId { get; private set; }

    // What the NPC was sent for, e.g. the thumper of a wave. It goes for it whenever nobody else is in reach.
    public ulong ObjectiveId { get; set; }

    /// <summary>
    ///     Whether it goes for the nearest player around its objective and for the objective only when nobody is near. The
    ///     others stick to the objective, "half the time, half of them will ignore you and attack a thumper" (forums,
    ///     2016-06-13).
    /// </summary>
    public bool HuntsNearObjective { get; set; }

    /// <summary>
    ///     How much of its health an attacker's threat has to reach before it leaves its objective for them. Drawn per NPC,
    ///     so a group doesn't turn at once; the range is a guess.
    /// </summary>
    public float ObjectiveDamageShare { get; set; } = 0.3f;

    /// <summary>How long it keeps at an attacker that stopped hurting it before it goes back to its objective.</summary>
    public uint ObjectivePatienceMs { get; set; } = 12_000;

    /// <summary>The damage each attacker dealt it while it had an objective, fading with time.</summary>
    public Dictionary<ulong, float> Threat { get; } = [];

    public ulong ThreatDecayedAt { get; set; }

    public float CombatDist { get; private set; }
    public float CombatMinDist { get; private set; }

    /// <summary>The farthest gap it can still hit from, it closes in beyond that whatever its standoff.</summary>
    public float CombatReach { get; private set; } = float.MaxValue;
    public bool HasCombat => CombatTargetId != 0;

    // Pet follow mode: a cosmetic pet trails its owner (see PetFollowSettings). PetOwnerId == 0 means not a pet.
    // PetGait is the pace with hysteresis and PetSpeeds the speeds the pet's model is animated for; PetOwnerSpeed is
    // the owner's pace, which a sprinting pet matches. PetSide is the owner's side a pet without a previous position
    // settles on. PetFarTime counts how long the owner has been beyond warp distance, and PetWarpCooldown keeps a warp
    // from repeating while the pet's body settles.
    public ulong PetOwnerId { get; private set; }
    public PetFollowSettings PetSettings { get; private set; } = PetFollowSettings.Default;
    public bool HasPetFollow => PetOwnerId != 0;
    public PetGait PetGait { get; set; }
    public PetSpeeds PetSpeeds { get; private set; } = PetSpeeds.Fallback;
    public float PetOwnerSpeed { get; set; }
    public int PetSide { get; private set; } = 1;
    public float PetFarTime { get; private set; }

    // How long a following pet has got no closer to its owner (see UpdatePetProgress).
    public float PetStuckTime { get; private set; }

    // PetWandering marks a stroll to a random spot near a standing owner (it isn't re-pointed at the owner), and
    // PetWanderTimer the rest before the next one.
    public bool PetWandering { get; set; }
    public float PetWanderTimer { get; private set; }
    public float PetWarpCooldown { get; private set; }

    // While PetLookTimer runs the pet faces PetLookAtId (someone it answers an emote of) instead of its owner.
    public ulong PetLookAtId { get; private set; }
    public float PetLookTimer { get; private set; }

    public Vector3? Nest { get; private set; }
    public bool NestReleased { get; private set; }

    public float AggroRangeMultiplier { get; set; } = 1f;

    public bool Passive { get; set; }

    public ulong ProvokedBy { get; private set; }

    /// <summary>When <see cref="ProvokedBy" /> last changed to someone else.</summary>
    public ulong ProvokedAt { get; private set; }

    public ulong ForcedTargetId { get; private set; }

    public ulong ForcedTargetUntil { get; private set; }

    // Combat maneuvering. CombatHasLos is set by the behavior system each tick (whether the target is visible) and drives
    // strafe-vs-reposition. CombatFacing is the horizontal body-yaw direction the NPC faces while fighting; the movement
    // system re-points it at the target's live position every tick, so the body keeps turning to track the target even
    // when it moves out of line of sight. CombatStrafeSide / CombatManeuverTimer drive the strafe/juke leg cadence.
    public bool CombatHasLos { get; private set; }
    public Vector3 CombatFacing { get; private set; }
    public bool HasCombatFacing { get; private set; }
    public int CombatStrafeSide { get; private set; } = 1;
    public float CombatManeuverTimer { get; private set; }

    public int RepathAttempts { get; private set; }
    public float StepUpAccumulator { get; private set; }

    /// <summary>The side an NPC turns to around an obstacle, kept while it is blocked so it doesn't swing back and forth.</summary>
    public int AvoidSide { get; private set; }
    public float AvoidClearTime { get; private set; }

    /// <summary>Until this runs out, a way found clear isn't probed again.</summary>
    public float AvoidRecheckTimer { get; set; }

    public bool HasDetour { get; private set; }
    public Vector3 DetourPoint { get; private set; }
    public float DetourTimer { get; private set; }
    public int DetourAttempts { get; private set; }

    /// <summary>How far from its destination the NPC was when it began its last detour.</summary>
    public float DetourStartDistance { get; private set; }

    // Sprint/crouch are behavior-driven movement-mode toggles (the Phase 4 behavior state machine sets these; they default
    // to sprint so the NPC keeps its current fast-speed behavior until the behavior opts out). They drive both the target
    // speed and the Sprint/Crouch movement flags broadcast to the client.
    public bool Sprint { get; set; } = true;
    public bool Crouch { get; set; }

    // Walk gait toggle: when set, the NPC moves at the base Normal speed and broadcasts the Walking gait (no Sprint
    // flag). Patrol/wander set this; follow/combat and manual moves leave it off.
    public bool Walk { get; set; }

    /// <summary>
    ///     Speed the NPC should move at, given its current gait (walk uses the base Normal speed). A pet moves at the
    ///     speed its model is animated for at its gait.
    /// </summary>
    public float TargetSpeed => (HasPetFollow ? PetSpeeds.For(PetGait, PetOwnerSpeed)
        : Crouch ? Speeds.Crouch : (Sprint && !Walk) ? Speeds.Sprint : Speeds.Run) * SpeedMultiplier;

    /// <summary>From this speed up the NPC broadcasts the Running movestate rather than Walking.</summary>
    public float RunStateSpeed => HasPetFollow ? (PetSpeeds.Walk + PetSpeeds.Run) / 2f : Speeds.Run;

    public float SpeedMultiplier => Owner == null ? 1f : MathF.Max(0f, Owner.GetCurrentStatModifierValue(AptitudeStat.Speed));

    // --- Launch-investigation diagnostics (temporary) ---
    // Tracks the last assist action and the real body Z-velocity so a launch can be attributed to a cause.
    public float LastBodyVelZ { get; private set; }
    public string LastAssist { get; private set; } = "none";
    public float LastAssistValue { get; private set; }
    public int LastAssistTicksAgo { get; private set; } = int.MaxValue;
    public float LaunchLogCooldown { get; private set; }

    public void KeepAvoidSide(int side)
    {
        AvoidSide = side;
        AvoidClearTime = 0f;
    }

    public void TickAvoidClear(float dt, float forgetAfter)
    {
        AvoidClearTime += dt;
        if (AvoidClearTime >= forgetAfter)
        {
            AvoidSide = 0;
        }
    }

    public void BeginDetour(Vector3 point, float seconds, float distanceToDestination)
    {
        HasDetour = true;
        DetourPoint = point;
        DetourTimer = seconds;
        DetourStartDistance = distanceToDestination;
        DetourAttempts++;
    }

    public void DecrementDetourTimer(float dt)
    {
        DetourTimer -= dt;
    }

    public void EndDetour()
    {
        HasDetour = false;
    }

    public void ResetDetours()
    {
        HasDetour = false;
        DetourAttempts = 0;
    }

    public void AccumulateStepUp(float amount)
    {
        StepUpAccumulator += amount;
    }

    public void ResetStepUp()
    {
        StepUpAccumulator = 0f;
    }

    public void RecordAssist(string kind, float value)
    {
        LastAssist = kind;
        LastAssistValue = value;
        LastAssistTicksAgo = 0;
    }

    public void AgeAssist()
    {
        if (LastAssistTicksAgo < int.MaxValue)
        {
            LastAssistTicksAgo++;
        }
    }

    public void NoteBodyVelZ(float z)
    {
        LastBodyVelZ = z;
    }

    public void DecrementLaunchLogCooldown(float dt)
    {
        LaunchLogCooldown = MathF.Max(0f, LaunchLogCooldown - dt);
    }

    public void TriggerLaunchLogCooldown(float cooldown)
    {
        LaunchLogCooldown = cooldown;
    }

    public void SetDestination(Vector3 destination, bool commanded = false)
    {
        Commanded = commanded;
        Destination = destination;
        Strategy.SetDestination(destination);
        Mode = NpcMovementMode.NavMesh;
        IsMoving = true;
        RepathTimer = 0f;
        RepathAttempts = 0;
        ResetStuckTracking();
        ResetDetours();
    }

    /// <summary>
    ///     Assigns a follow target. The movement system re-evaluates the target each tick: it chases while the
    ///     target is farther than <paramref name="leashRadius" /> (horizontal) and holds once inside it.
    /// </summary>
    /// <param name="targetId">The entity id to follow.</param>
    /// <param name="leashRadius">The horizontal distance at which the NPC stops and holds.</param>
    public void SetTarget(ulong targetId, float leashRadius)
    {
        TargetId = targetId;
        LeashRadius = leashRadius;
        Mode = NpcMovementMode.Follow;
    }

    /// <summary>Drops the follow target. The caller is responsible for braking the body.</summary>
    public void ClearTarget()
    {
        TargetId = 0;
        LeashRadius = 0f;
        Mode = NpcMovementMode.Idle;
    }

    /// <summary>
    ///     Assigns a patrol route. The NPC walks the waypoints in sequence (cyclically); the movement system picks the
    ///     starting waypoint by proximity and advances on arrival. The route is retained until <see cref="ClearPatrol" />,
    ///     so a higher-priority mode that interrupts patrol (follow / manual move) resumes it afterwards.
    /// </summary>
    /// <param name="route">The waypoints to walk cyclically.</param>
    /// <param name="run">True to run the route instead of walking it.</param>
    public void SetPatrol(IReadOnlyList<Vector3> route, bool run = false)
    {
        PatrolRoute = route;
        PatrolIndex = 0;
        PatrolRun = run;
        Mode = NpcMovementMode.Patrol;
    }

    /// <summary>Drops the patrol route. The caller is responsible for braking the body.</summary>
    public void ClearPatrol()
    {
        PatrolRoute = null;
        PatrolIndex = 0;
        PatrolRun = false;
    }

    /// <summary>
    ///     Enables wander mode: the NPC roams within <paramref name="radius" /> of <paramref name="center" />,
    ///     periodically picking a new navmesh-accessible point. A radius of 0 disables it.
    /// </summary>
    /// <param name="center">The wander area center.</param>
    /// <param name="radius">The wander area radius (0 disables wander).</param>
    public void SetWander(Vector3 center, float radius)
    {
        WanderCenter = center;
        WanderRadius = radius;
        WanderPauseTimer = 0f;
        Mode = NpcMovementMode.Wander;
    }

    /// <summary>Disables wander mode. The caller is responsible for braking the body.</summary>
    public void ClearWander()
    {
        WanderRadius = 0f;
        WanderPauseTimer = 0f;
    }

    /// <summary>
    ///     Puts the NPC into combat mode against <paramref name="targetId" />, holding a horizontal standoff of
    ///     <paramref name="combatDist" /> (and backing off if it closes under <paramref name="minDist" />). The outer
    ///     behavior system re-asserts this each tick while the target is aggroed.
    /// </summary>
    /// <param name="targetId">The combat target's entity id.</param>
    /// <param name="combatDist">The horizontal standoff distance to hold.</param>
    /// <param name="minDist">The minimum distance; the NPC backs off if it closes under this.</param>
    /// <param name="reach">The farthest distance it can still hit from.</param>
    public void SetCombat(ulong targetId, float combatDist, float minDist, float reach = float.MaxValue)
    {
        CombatTargetId = targetId;
        CombatDist = combatDist;
        CombatMinDist = minDist;
        CombatReach = reach;
        Mode = NpcMovementMode.Combat;
    }

    /// <summary>
    ///     Makes the NPC a pet of <paramref name="ownerId" />. A cosmetic pet is also made passive, so it never aggros.
    /// </summary>
    /// <param name="ownerId">The owner's entity id.</param>
    /// <param name="settings">How the pet trails its owner.</param>
    /// <param name="speeds">The speeds the pet's model is animated for.</param>
    /// <param name="side">Which side of the owner the pet settles on: 1 right, -1 left.</param>
    /// <param name="passive">True to keep the pet out of combat.</param>
    public void SetPetFollow(ulong ownerId, PetFollowSettings settings, PetSpeeds speeds, int side, bool passive = true)
    {
        PetOwnerId = ownerId;
        PetSettings = settings;
        PetSpeeds = speeds;
        PetSide = side < 0 ? -1 : 1;
        PetGait = PetGait.Walk;
        PetFarTime = 0f;
        ResetPetProgress();
        PetWanderTimer = 0f;
        PetWandering = false;
        PetWarpCooldown = 0f;
        Passive |= passive;
        Mode = NpcMovementMode.PetFollow;
    }

    /// <summary>Drops pet follow mode. The caller is responsible for braking the body.</summary>
    public void ClearPetFollow()
    {
        PetOwnerId = 0;
        PetGait = PetGait.Walk;
        Mode = NpcMovementMode.Idle;
    }

    public void DecrementPetTimers(float dt)
    {
        PetWarpCooldown = MathF.Max(0f, PetWarpCooldown - dt);
        PetWanderTimer = MathF.Max(0f, PetWanderTimer - dt);
        PetLookTimer = MathF.Max(0f, PetLookTimer - dt);
    }

    /// <summary>Has the pet face <paramref name="entityId" /> rather than its owner for a while.</summary>
    /// <param name="entityId">The entity to face.</param>
    /// <param name="seconds">For how long.</param>
    public void SetPetLook(ulong entityId, float seconds)
    {
        PetLookAtId = entityId;
        PetLookTimer = seconds;
    }

    public void ResetPetWanderTimer(float value)
    {
        PetWanderTimer = value;
    }

    /// <summary>Counts how long the owner has been out of reach; false resets it.</summary>
    /// <param name="far">Whether the owner is beyond warp distance this tick.</param>
    /// <param name="dt">The timestep, in seconds.</param>
    /// <returns>The time the owner has been out of reach.</returns>
    public float UpdatePetFarTime(bool far, float dt)
    {
        PetFarTime = far ? PetFarTime + dt : 0f;
        return PetFarTime;
    }

    /// <summary>
    ///     Tracks whether a following pet gets any closer to its owner: the time since its gap (horizontal distance plus
    ///     height difference) last shrank by <paramref name="minProgress" />. A pet the path can't take up a ledge or
    ///     around an obstacle stops getting closer, and this keeps counting.
    /// </summary>
    /// <param name="following">Whether the pet is trying to reach its owner this tick (else the count resets).</param>
    /// <param name="gap">The pet's horizontal distance plus height difference to its owner.</param>
    /// <param name="dt">The timestep, in seconds.</param>
    /// <param name="minProgress">How much closer counts as progress.</param>
    /// <returns>How long the pet has made no progress.</returns>
    public float UpdatePetProgress(bool following, float gap, float dt, float minProgress)
    {
        if (!following)
        {
            ResetPetProgress();
            return 0f;
        }

        if (gap < _petBestGap - minProgress)
        {
            _petBestGap = gap;
            PetStuckTime = 0f;
        }
        else
        {
            PetStuckTime += dt;
        }

        return PetStuckTime;
    }

    public void ResetPetProgress()
    {
        _petBestGap = float.MaxValue;
        PetStuckTime = 0f;
    }

    public void ResetPetWarpCooldown(float value)
    {
        PetWarpCooldown = value;
    }

    public void SetNest(Vector3 position)
    {
        Nest = position;
    }

    public void ReleaseNest()
    {
        Nest = null;
        NestReleased = true;
    }

    /// <summary>Drops the combat target. The caller is responsible for braking the body.</summary>
    public void ClearCombat()
    {
        CombatTargetId = 0;
        CombatDist = 0f;
        CombatMinDist = 0f;
        CombatReach = float.MaxValue;
        CombatHasLos = false;
        HasCombatFacing = false;
        CombatFacing = Vector3.Zero;
        CombatStrafeSide = 1;
        CombatManeuverTimer = 0f;
    }

    public void Provoke(ulong attackerId, ulong now)
    {
        if (ProvokedBy != attackerId)
        {
            ProvokedAt = now;
        }

        ProvokedBy = attackerId;
    }

    public void ForceTarget(ulong targetId, ulong until)
    {
        ForcedTargetId = targetId;
        ForcedTargetUntil = until;
    }

    public void ClearForcedTarget(ulong targetId)
    {
        if (ForcedTargetId == targetId)
        {
            ForcedTargetId = 0;
            ForcedTargetUntil = 0;
        }
    }

    public bool IsProvokedBy(ulong entityId) => ProvokedBy != 0 && ProvokedBy == entityId;

    public void Calm()
    {
        ProvokedBy = 0;
        Threat.Clear();
    }

    /// <summary>
    ///     Whether the NPC's attacks hurt <paramref name="target"/>: its enemies, players and their deployables it isn't
    ///     friendly to and whoever provoked it or a hostility hack forces on it. Otherwise never its own group, and not an NPC
    ///     it's only neutral to, e.g. a neighboring herd of another faction.
    /// </summary>
    public bool MayHurt(IEntity target, HostilityStance stance, ulong now)
    {
        if (target.EntityId == ForcedTargetId && now < ForcedTargetUntil)
        {
            return true;
        }

        if (Group?.Contains(target) == true)
        {
            return false;
        }

        return stance switch
        {
            HostilityStance.Hostile => true,
            HostilityStance.Neutral => target is CharacterEntity { IsPlayerControlled: true } or VehicleEntity { IsPlayerControlled: true } or BaseAptitudeEntity { Owner.IsPlayerControlled: true }
                                       || IsProvokedBy(target.EntityId),
            _ => false,
        };
    }

    /// <summary>Records whether the combat target is currently visible (set by the behavior system each tick).</summary>
    /// <param name="hasLos">True when line of sight to the combat target is currently clear.</param>
    public void SetCombatLos(bool hasLos)
    {
        CombatHasLos = hasLos;
    }

    /// <summary>
    ///     Sets the horizontal body-yaw direction the NPC faces while fighting. Re-pointed at the target's live position
    ///     every tick, so the body keeps tracking the target even when it moves out of line of sight.
    /// </summary>
    /// <param name="facing">The horizontal body-yaw direction to face while fighting.</param>
    public void SetCombatFacing(Vector3 facing)
    {
        CombatFacing = facing;
        HasCombatFacing = true;
    }

    public void SetCombatStrafeSide(int side)
    {
        CombatStrafeSide = side;
    }

    public void DecrementCombatManeuverTimer(float dt)
    {
        CombatManeuverTimer = MathF.Max(0f, CombatManeuverTimer - dt);
    }

    public void ResetCombatManeuverTimer(float value)
    {
        CombatManeuverTimer = value;
    }

    /// <summary>Sets the current patrol waypoint index (the waypoint the NPC is heading to).</summary>
    /// <param name="index">The index into the patrol route to head toward.</param>
    public void SetPatrolIndex(int index)
    {
        PatrolIndex = index;
    }

    public void DecrementWanderPauseTimer(float dt)
    {
        WanderPauseTimer = MathF.Max(0f, WanderPauseTimer - dt);
    }

    public void ResetWanderPauseTimer(float value)
    {
        WanderPauseTimer = value;
    }

    /// <summary>
    ///     Refreshes the stored destination (used to keep a follow chase pointed at the target's live position)
    ///     without forcing an immediate re-path; the periodic repath timer picks the new value up.
    /// </summary>
    /// <param name="destination">The new destination to store for the next repath.</param>
    public void UpdateDestination(Vector3 destination)
    {
        Destination = destination;
    }

    /// <summary>
    ///     Records the goal navigation was just handed, the point arrival is judged against. See
    ///     <see cref="RequestedGoal" />.
    /// </summary>
    public void NoteRequestedGoal(Vector3 goal, Vector3 arrival)
    {
        RequestedGoal = goal;
        ArrivalGoal = arrival;
        HasRequestedGoal = true;
        ParkedTicks = 0;
        SlotMoves = 0;
    }

    /// <summary>
    ///     Makes the next goal refresh ask the crowd for a new route, even to the same goal.
    /// </summary>
    public void ForgetRequestedGoal()
    {
        HasRequestedGoal = false;
    }

    public void NoteSlotMove(Vector3 arrival)
    {
        ArrivalGoal = arrival;
        ParkedTicks = 0;
        SlotMoves++;
    }

    public void Stop()
    {
        Strategy.Reset();
        IsMoving = false;
        Commanded = false;
        Mode = NpcMovementMode.Idle;
        BrakeTimer = 1.0f;
        RepathAttempts = 0;
        HasRequestedGoal = false;
        ResetStuckTracking();
        ResetDetours();
    }

    public void DecrementRepathTimer(float dt)
    {
        RepathTimer = MathF.Max(0f, RepathTimer - dt);
    }

    public void ResetRepathTimer(float value)
    {
        RepathTimer = value;
    }

    public void DecrementBrakeTimer(float dt)
    {
        BrakeTimer = MathF.Max(0f, BrakeTimer - dt);
    }

    public void UpdateGrounded(bool grounded, Vector3 normal)
    {
        Grounded = grounded;
        if (grounded && normal.LengthSquared() > 0.01f)
        {
            GroundNormal = Vector3.Normalize(normal);
        }
        else if (!grounded)
        {
            GroundNormal = Vector3.UnitZ;
        }
    }

    public void RegisterRepath()
    {
        RepathAttempts++;
    }

    public void BeginStuckTracking(Vector3 position)
    {
        _hasStuckReference = true;
        _stuckReferencePosition = position;
        _stuckTime = 0f;
    }

    public bool UpdateStuckTracking(Vector3 position, float dt, float minDisplacement, float stuckDuration)
    {
        if (!_hasStuckReference)
        {
            BeginStuckTracking(position);
            return false;
        }

        // Agents are judged on horizontal (X-Y) progress (Firefall is Z-up; vertical motion is gravity/step-up driven).
        var current = new Vector3(position.X, position.Y, 0f);
        var reference = new Vector3(_stuckReferencePosition.X, _stuckReferencePosition.Y, 0f);
        if ((current - reference).Length() > MathF.Max(0.01f, minDisplacement))
        {
            _stuckReferencePosition = position;
            _stuckTime = 0f;
            return false;
        }

        _stuckTime += dt;
        if (_stuckTime < stuckDuration)
        {
            return false;
        }

        _stuckReferencePosition = position;
        _stuckTime = 0f;
        return true;
    }

    public void ResetStuckTracking()
    {
        _hasStuckReference = false;
        _stuckReferencePosition = Vector3.Zero;
        _stuckTime = 0f;
    }
}
