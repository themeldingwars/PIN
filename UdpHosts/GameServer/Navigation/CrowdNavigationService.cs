#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Crowd;
using GameServer.Entities.Character;
using Serilog;
using Shared.Collision.Navigation;

namespace GameServer.Navigation;

/// <summary>
///     One Detour crowd simulation per shard. The crowd is a *shared* simulation: it plans every agent
///     in one pass, so each agent's steering accounts for the others and nearby NPCs stop pathing through
///     one another. It replaces only the steering step of NPC movement — physics stays authoritative, the
///     crowd supplies the horizontal velocity the existing motor already consumes, and the crowd's own
///     position integration is overwritten from the real body pose every tick.
///     Driven from the shard tick thread only: the crowd owns a <see cref="DtNavMeshQuery" />, which is
///     not thread safe.
/// </summary>
public sealed class CrowdNavigationService
{
    // Neighbour sampling distance, as a multiple of the agent radius. Recast's demo uses ~12x; below that
    // the avoidance sees no neighbours, above it PlanVelocity dominates the tick cost.
    private const float _collisionQueryRangeFactor = 12f;

    // How far ahead the visibility-optimised corridor shortcut may reach, as a multiple of the radius.
    private const float _pathOptimizationRangeFactor = 30f;

    // Velocity-sampling quality. 3 is the best tier and affordable.
    private const int _obstacleAvoidanceType = 3;

    // How far a goal is snapped onto the mesh. A goal off the mesh has no poly to route to.
    private const float _goalSnapRadius = 5f;
    private const float _goalSnapHeight = 30f;

    // Below this distance the crowd's own integration is already tracking the body, so re-syncing would only
    // fight the snap the crowd just performed.
    private const float _poseResyncTolerance = 0.05f;

    // The crowd sizes its neighbour grid from the largest agent. Large creatures are several meters wide, anything bigger
    // than this steers as if it had this radius.
    private const float _maxAgentRadius = 8f;

    private const float _plannedSpeedLimit = 1.5f;
    private const float _minPushSpeed = 0.3f;
    private const float _reachableSnapRadius = 15f;
    private const int _dropFilterType = 0;
    private const int _noDropFilterType = 1;
    private const float _yieldRadius = 0.05f;
    private const float _jamOverlapShare = 0.9f;
    private const float _slotShareRadius = 1f;
    private const float _slotSpacing = 2.4f;
    private const float _slotAngle = 2.3999631f;
    private const int _spareSlots = 8;
    private const float _slotMoveGain = 0.5f;
    private const float _parkedSlack = 3f;
    private const float _collisionQueryReach = 8f;
    private const float _obstacleMeshGap = 2f;
    private const float _minObstacleRadius = 0.3f;
    private const int _pathQueueSize = 128;
    private const int _pathIterationsPerUpdate = 2000;
    private const int _pathIterationsPerRequest = 1000;
    private const float _goalSlideDistance = 8f;
    private const float _goalSlideTolerance = 0.5f;

    // Crowd steps between Debug-level cadence logs
    private const int _logCadenceTicks = 100;

    private readonly NavMeshService _navMesh;
    private readonly NavMeshBuildParams _agent;
    private readonly GameServerSettings _settings;
    private readonly ILogger _logger;
    private readonly DtQueryDefaultFilter _queryFilter = new();
    private readonly DtQueryDefaultFilter _noDropFilter = new(0xffff, NavMeshBuildParams.DropLinkFlag, [.. Enumerable.Repeat(1f, 64)]);
    private readonly Dictionary<ulong, DtCrowdAgent> _agents = [];
    private readonly List<ulong> _staleScratch = [];
    private readonly HashSet<ulong> _refusedNotice = [];
    private readonly Dictionary<ulong, DtCrowdAgent> _obstacles = [];
    private readonly HashSet<ulong> _obstaclesSeen = [];
    private readonly Dictionary<int, (Vector3 Goal, int Index, DtCrowdAgent Agent)> _slots = [];
    private readonly HashSet<int> _slotsTaken = [];
    private readonly Dictionary<int, float> _yielding = [];
    private readonly long[] _slotVisited = new long[16];

    private Vector3[] _preUpdatePos = [];
    private Vector3[] _planned = [];

    private DtCrowd? _crowd;
    private DtNavMeshQuery? _slideQuery;
    private int _updateCount;
    private double _cadenceMs;

    public CrowdNavigationService(NavMeshService navMesh, NavMeshBuildParams agent, GameServerSettings settings)
    {
        _navMesh = navMesh;
        _agent = agent;
        _settings = settings;
        _logger = Log.Logger.ForContext<CrowdNavigationService>();
        _queryFilter.SetExcludeFlags(settings.NavMeshDropLinks ? 0 : NavMeshBuildParams.DropLinkFlag);
    }

    /// <summary>True when the crowd is switched on and the zone has a navmesh to run it on.</summary>
    public bool IsEnabled => _settings.CrowdNavigation && _navMesh.IsLoaded;

    public int AgentCount => _agents.Count;

    public int ObstacleCount => _obstacles.Count;

    /// <summary>
    ///     Returns the NPC's crowd agent, creating it on first use.
    /// </summary>
    /// <param name="entityId">The NPC's entity id, the agent's identity in this service.</param>
    /// <param name="position">The NPC's current world position (the agent's start).</param>
    /// <param name="body">The NPC's size, agents keep their radius from each other. The radius is clamped to the navmesh's agent radius and 8.</param>
    /// <param name="maxSpeed">The NPC's current target speed.</param>
    /// <param name="maxAcceleration">The NPC's maximum acceleration.</param>
    /// <returns>The agent, or null when the crowd is unavailable and the caller should steer itself.</returns>
    public DtCrowdAgent? AcquireAgent(ulong entityId, Vector3 position, BodySize body, float maxSpeed, float maxAcceleration, bool dropLinks = true)
    {
        if (!IsEnabled)
        {
            return null;
        }

        if (_agents.TryGetValue(entityId, out var existing))
        {
            return existing;
        }

        if (!TryEnsureCrowd())
        {
            return null;
        }

        // Only take on NPCs that are actually standing on the mesh, we can't steer it otherwise.
        if (!_navMesh.FindNearestPoly(position, _settings.CrowdMaxMeshGap, out _, out var onMesh))
        {
            if (_refusedNotice.Add(entityId))
            {
                _logger.Information(
                    "NPC {EntityId} at {Position} is {Gap:F1}u from the walkable navmesh (limit {Limit:F1}), so it keeps the path strategy instead of the crowd",
                    entityId,
                    position,
                    _navMesh.NearestMeshDistance(position),
                    _settings.CrowdMaxMeshGap);
            }

            return null;
        }

        var option = BuildParams(Math.Clamp(body.Radius, _agent.AgentRadius, _maxAgentRadius), Math.Max(body.Height, _agent.AgentHeight), maxSpeed, maxAcceleration);
        option.queryFilterType = dropLinks ? _dropFilterType : _noDropFilterType;
        var agent = _crowd!.AddAgent(NavMeshService.ToRc(onMesh), option);
        if (agent == null)
        {
            return null;
        }

        _agents[entityId] = agent;
        return agent;
    }

    /// <summary>Drops an NPC's crowd agent. Safe to call for an id that has none.</summary>
    /// <param name="entityId">The NPC whose agent is removed.</param>
    public void RemoveAgent(ulong entityId)
    {
        _refusedNotice.Remove(entityId);
        if (_crowd == null || !_agents.Remove(entityId, out var agent))
        {
            return;
        }

        _slots.Remove(agent.idx);
        _yielding.Remove(agent.idx);
        _crowd.RemoveAgent(agent);
    }

    /// <summary>
    ///     Drops every agent whose NPC is no longer in the shard.
    /// </summary>
    /// <param name="liveEntityIds">The entity ids seen by the caller this tick.</param>
    public void RemoveStaleAgents(IReadOnlySet<ulong> liveEntityIds)
    {
        // NPCs the crowd refused never get an agent, so they're only ever dropped here
        _refusedNotice.RemoveWhere(entityId => !liveEntityIds.Contains(entityId));

        if (_agents.Count == 0)
        {
            return;
        }

        _staleScratch.Clear();
        foreach (var (entityId, _) in _agents)
        {
            if (!liveEntityIds.Contains(entityId))
            {
                _staleScratch.Add(entityId);
            }
        }

        foreach (var entityId in _staleScratch)
        {
            RemoveAgent(entityId);
        }
    }

    /// <summary>
    ///     Points an agent at a world-space goal.
    /// </summary>
    /// <param name="agent">The agent to re-target.</param>
    /// <param name="goal">The world-space goal.</param>
    /// <returns>True when a goal was submitted; false when the goal is not on the mesh at all.</returns>
    public bool RequestGoal(DtCrowdAgent agent, Vector3 goal, out Vector3 assigned)
    {
        assigned = goal;
        if (_crowd == null)
        {
            return false;
        }

        _navMesh.RequireRoute(NavMeshService.FromRc(agent.npos), goal);
        if (!_navMesh.FindNearestPoly(goal, _goalSnapRadius, _goalSnapHeight, out var polyRef, out var onMesh))
        {
            _slots.Remove(agent.idx);
            _crowd.ResetMoveTarget(agent);
            return false;
        }

        int ownArea = _navMesh.AreaOf(agent.corridor.GetFirstPoly());
        bool dropLinks = agent.option.queryFilterType == _dropFilterType;
        if (!_navMesh.CanReach(ownArea, _navMesh.AreaOf(polyRef), dropLinks) && _navMesh.FindNearestReachable(goal, _reachableSnapRadius, ownArea, dropLinks, out var reachRef, out var reachPoint))
        {
            polyRef = reachRef;
            onMesh = reachPoint;
        }

        var slot = PickSlot(agent, goal);
        _slots[agent.idx] = (goal, slot, agent);
        var target = SlotPoint(agent, NavMeshService.ToRc(onMesh), slot, ref polyRef);
        assigned = NavMeshService.FromRc(target);
        if (TrySlideGoal(agent, target))
        {
            return true;
        }

        return _crowd.RequestMoveTarget(agent, polyRef, target);
    }

    public void SyncObstacle(ulong entityId, Vector3 position, Vector3 velocity, float radius, float height)
    {
        if (!IsEnabled || !TryEnsureCrowd() || !_obstaclesSeen.Add(entityId))
        {
            return;
        }

        if (!_navMesh.FindNearestPoly(position, MathF.Max(radius, _obstacleMeshGap), out _, out var onMesh))
        {
            _obstaclesSeen.Remove(entityId);
            return;
        }

        if (!_obstacles.TryGetValue(entityId, out var agent))
        {
            radius = Math.Clamp(radius, _minObstacleRadius, _maxAgentRadius);
            agent = _crowd!.AddAgent(NavMeshService.ToRc(onMesh), new DtCrowdAgentParams
            {
                radius = radius,
                height = MathF.Max(height, 0.5f),
                maxAcceleration = 0f,
                maxSpeed = 0f,
                collisionQueryRange = radius,
                pathOptimizationRange = 0f,
                separationWeight = 0f,
                updateFlags = 0,
                obstacleAvoidanceType = _obstacleAvoidanceType,
                queryFilterType = 0,
            });
            if (agent == null)
            {
                _obstaclesSeen.Remove(entityId);
                return;
            }

            _obstacles[entityId] = agent;
        }

        agent.npos = NavMeshService.ToRc(onMesh);
        agent.vel = new RcVec3f(velocity.X, 0f, velocity.Y);
    }

    public void EndObstacleSync()
    {
        if (_obstacles.Count > 0)
        {
            _staleScratch.Clear();
            foreach (var (entityId, _) in _obstacles)
            {
                if (!_obstaclesSeen.Contains(entityId))
                {
                    _staleScratch.Add(entityId);
                }
            }

            foreach (var entityId in _staleScratch)
            {
                _crowd!.RemoveAgent(_obstacles[entityId]);
                _obstacles.Remove(entityId);
            }
        }

        _obstaclesSeen.Clear();
    }

    public bool HasRoute(DtCrowdAgent agent)
    {
        return agent.state != DtCrowdAgentState.DT_CROWDAGENT_STATE_INVALID
            && agent.targetState is not (DtMoveRequestState.DT_CROWDAGENT_TARGET_NONE or DtMoveRequestState.DT_CROWDAGENT_TARGET_FAILED);
    }

    /// <summary>Clears an agent's goal so it stands still but stays registered as an obstacle for the others.</summary>
    /// <param name="agent">The agent to clear.</param>
    public bool IsYielding(DtCrowdAgent agent)
    {
        return _yielding.ContainsKey(agent.idx);
    }

    public bool TryYield(DtCrowdAgent agent)
    {
        if (_yielding.ContainsKey(agent.idx))
        {
            return true;
        }

        for (int i = 0; i < agent.nneis; i++)
        {
            var other = agent.neis[i].agent;
            if (_yielding.ContainsKey(other.idx) || other.targetState != DtMoveRequestState.DT_CROWDAGENT_TARGET_VALID)
            {
                continue;
            }

            var reach = (agent.option.radius + other.option.radius) * _jamOverlapShare;
            if (FlatDistanceSquared(agent.npos, other.npos) < reach * reach)
            {
                _yielding[agent.idx] = agent.option.radius;
                agent.option.radius = _yieldRadius;
                agent.option.maxSpeed = 0f;
                return true;
            }
        }

        return false;
    }

    public bool CanEndYield(DtCrowdAgent agent)
    {
        if (_crowd == null || !_yielding.TryGetValue(agent.idx, out var radius))
        {
            return true;
        }

        foreach (var other in _crowd.GetActiveAgents())
        {
            if (other.idx == agent.idx || _yielding.ContainsKey(other.idx) || other.targetState != DtMoveRequestState.DT_CROWDAGENT_TARGET_VALID)
            {
                continue;
            }

            var reach = radius + other.option.radius;
            if (FlatDistanceSquared(agent.npos, other.npos) < reach * reach)
            {
                return false;
            }
        }

        return true;
    }

    public void EndYield(DtCrowdAgent agent)
    {
        if (_yielding.Remove(agent.idx, out var radius))
        {
            agent.option.radius = radius;
        }
    }

    public void ResetGoal(DtCrowdAgent agent, bool keepSlot = false)
    {
        EndYield(agent);
        if (!keepSlot)
        {
            _slots.Remove(agent.idx);
        }

        _crowd?.ResetMoveTarget(agent);
    }

    public float GoalFootprint(DtCrowdAgent agent)
    {
        if (!_slots.TryGetValue(agent.idx, out var own))
        {
            return 0f;
        }

        int outermost = own.Index;
        foreach (var slot in _slots.Values)
        {
            if (SharesGoal(slot.Goal, own.Goal))
            {
                outermost = Math.Max(outermost, slot.Index);
            }
        }

        return (agent.option.radius * _slotSpacing * MathF.Sqrt(outermost)) + (agent.option.radius * 2f);
    }

    public bool TryMoveToNearestSlot(DtCrowdAgent agent, Vector3 position, out Vector3 assigned)
    {
        assigned = default;
        if (_crowd == null || !_slots.TryGetValue(agent.idx, out var own)
            || !_navMesh.FindNearestPoly(own.Goal, _goalSnapRadius, _goalSnapHeight, out var goalRef, out var onMesh))
        {
            return false;
        }

        CollectTakenSlots(agent, own.Goal);
        var centre = NavMeshService.ToRc(onMesh);
        var at = new Vector2(position.X, position.Y);
        long ownRef = goalRef;
        var ownPoint = SlotPoint(agent, centre, own.Index, ref ownRef);
        float best = Vector2.Distance(at, new Vector2(ownPoint.X, ownPoint.Z)) - _slotMoveGain;
        int bestSlot = -1;
        long bestRef = 0;
        var bestPoint = default(RcVec3f);
        for (int slot = 0; slot < _slotsTaken.Count + 1 + _spareSlots; slot++)
        {
            if (slot == own.Index || _slotsTaken.Contains(slot))
            {
                continue;
            }

            long slotRef = goalRef;
            var point = SlotPoint(agent, centre, slot, ref slotRef);
            float distance = Vector2.Distance(at, new Vector2(point.X, point.Z));
            if (distance < best)
            {
                best = distance;
                bestSlot = slot;
                bestRef = slotRef;
                bestPoint = point;
            }
        }

        if (bestSlot < 0)
        {
            return false;
        }

        _slots[agent.idx] = (own.Goal, bestSlot, agent);
        assigned = NavMeshService.FromRc(bestPoint);
        return TrySlideGoal(agent, bestPoint) || _crowd.RequestMoveTarget(agent, bestRef, bestPoint);
    }

    /// <summary>
    ///     Moves an agent to a new place outright, for an NPC that was teleported. <see cref="SyncPose" /> is not
    ///     enough for that: the crowd advances <c>npos</c> along the agent's path corridor every update, and a
    ///     corridor still rooted in the old polygon keeps dragging the agent (and the steering it hands out) back
    ///     towards where the NPC was. Here the corridor is re-rooted at the new polygon, the goal dropped, and the
    ///     agent's velocities and neighbourhood cleared.
    /// </summary>
    /// <param name="agent">The agent to move.</param>
    /// <param name="position">The NPC's new world position.</param>
    /// <returns>False when the position is not on the mesh (the agent is left as it was).</returns>
    public bool Teleport(DtCrowdAgent agent, Vector3 position)
    {
        if (_crowd == null || !_navMesh.FindNearestPoly(position, _settings.CrowdMaxMeshGap, out var polyRef, out var onMesh))
        {
            return false;
        }

        _crowd.ResetMoveTarget(agent);
        var pos = NavMeshService.ToRc(onMesh);
        agent.corridor.Reset(polyRef, pos);
        agent.boundary.Reset();
        agent.npos = pos;
        agent.vel = RcVec3f.Zero;
        agent.dvel = RcVec3f.Zero;
        agent.nvel = RcVec3f.Zero;
        agent.nneis = 0;
        agent.partial = false;
        agent.topologyOptTime = 0f;
        agent.state = DtCrowdAgentState.DT_CROWDAGENT_STATE_WALKING;
        return true;
    }

    /// <summary>
    ///     Keeps the agent near the real body without detaching it from the mesh.
    ///
    ///     <c>npos</c> is not a mirror of the body: it is a position attached to a navmesh polygon. The crowd
    ///     snaps agents onto the mesh when it places them and re-snaps them whenever they drift off, and an
    ///     agent it cannot put back on the mesh is marked invalid and stops pathing at all. Writing the raw
    ///     body pose over it every tick undoes that snap — a character pivot sits above the walkable surface,
    ///     so every agent detaches on the first tick and never recovers. So: only re-sync when the body has
    ///     actually diverged, snap onto the mesh first, and leave the agent where it is when the body is off
    ///     the mesh entirely rather than pushing it off too.
    /// </summary>
    /// <param name="agent">The agent to re-sync.</param>
    /// <param name="position">The NPC's world position as physics last synced it.</param>
    public void SyncPose(DtCrowdAgent agent, Vector3 position)
    {
        // The body pivot always sits above the mesh surface the agent is snapped to, so height only counts once it
        // is a whole agent off, e.g. after a fall to the level below
        var current = NavMeshService.FromRc(agent.npos);
        var dx = current.X - position.X;
        var dy = current.Y - position.Y;
        if ((dx * dx) + (dy * dy) <= _poseResyncTolerance * _poseResyncTolerance && MathF.Abs(current.Z - position.Z) <= agent.option.height)
        {
            // Close enough that the crowd's own integration is already tracking the body; rewriting it here
            // would only fight the snap the crowd just did.
            return;
        }

        if (!_navMesh.FindNearestPoly(position, _settings.CrowdMaxMeshGap, out _, out var onMesh))
        {
            // The body has left the mesh (walked off a ledge, knocked into the void). Keep the agent on its
            // last valid position so it can path back instead of going invalid and steering from nowhere.
            return;
        }

        agent.npos = NavMeshService.ToRc(onMesh);
    }

    /// <summary>
    ///     Advances the whole crowd one step. Must be called exactly once per movement tick, after every agent's
    ///     goal has been set and its pose synced, and before any agent's velocity is read.
    /// </summary>
    /// <param name="dt">The timestep, in seconds.</param>
    public void Update(float dt)
    {
        if (_crowd == null || _agents.Count == 0)
        {
            return;
        }

        var agents = _crowd.GetActiveAgents();
        EnsureScratch(agents);

        // Snapshot where the crowd is about to integrate from.
        foreach (var agent in agents)
        {
            _preUpdatePos[agent.idx] = NavMeshService.FromRc(agent.npos);
        }

        var start = Stopwatch.GetTimestamp();
        _crowd.Update(dt, null!);

        foreach (var agent in agents)
        {
            var before = _preUpdatePos[agent.idx];
            var after = NavMeshService.FromRc(agent.npos);
            var planned = new Vector3((after.X - before.X) / dt, (after.Y - before.Y) / dt, 0f);
            var limit = agent.option.maxSpeed * _plannedSpeedLimit;
            var speed = planned.Length();
            _planned[agent.idx] = speed > limit && speed > 0f ? planned * (limit / speed) : planned;
        }

        LogCadence(agents, start, dt);
    }

    /// <summary>
    ///     Reads the velocity the crowd planned for an agent, in world Z-up horizontal form.
    /// </summary>
    /// <param name="agent">The agent to read.</param>
    /// <param name="velocity">Receives the planned horizontal velocity.</param>
    /// <returns>
    ///     False when the crowd has no usable route (no target, or a target it failed to path to), in which case
    ///     the caller should steer directly instead of standing still.
    /// </returns>
    public bool TryReadVelocity(DtCrowdAgent agent, out Vector3 velocity)
    {
        velocity = Vector3.Zero;
        if (agent.state == DtCrowdAgentState.DT_CROWDAGENT_STATE_INVALID)
        {
            return false;
        }

        if (agent.targetState is DtMoveRequestState.DT_CROWDAGENT_TARGET_NONE or DtMoveRequestState.DT_CROWDAGENT_TARGET_FAILED)
        {
            return false;
        }

        if (agent.idx >= _planned.Length)
        {
            return false;
        }

        velocity = _planned[agent.idx];
        return true;
    }

    public bool TryReadPush(DtCrowdAgent agent, out Vector3 velocity)
    {
        velocity = Vector3.Zero;
        if (agent.state == DtCrowdAgentState.DT_CROWDAGENT_STATE_INVALID || agent.idx >= _planned.Length)
        {
            return false;
        }

        velocity = _planned[agent.idx];
        return velocity.LengthSquared() > _minPushSpeed * _minPushSpeed;
    }

    /// <summary>
    ///     Refreshes the speed an agent plans with, so a gait change (walk / sprint / crouch) takes effect on the
    ///     next crowd step rather than on the next re-path.
    /// </summary>
    /// <param name="agent">The agent to update.</param>
    /// <param name="maxSpeed">The NPC's current target speed.</param>
    /// <param name="maxAcceleration">The NPC's maximum acceleration.</param>
    public void SetSpeed(DtCrowdAgent agent, float maxSpeed, float maxAcceleration)
    {
        agent.option.maxSpeed = _yielding.ContainsKey(agent.idx) ? 0f : maxSpeed;
        agent.option.maxAcceleration = maxAcceleration;
    }

    private static float FlatDistanceSquared(RcVec3f a, RcVec3f b)
    {
        var dx = a.X - b.X;
        var dz = a.Z - b.Z;
        return (dx * dx) + (dz * dz);
    }

    private static bool SharesGoal(Vector3 a, Vector3 b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return (dx * dx) + (dy * dy) <= _slotShareRadius * _slotShareRadius;
    }

    private RcVec3f SlotPoint(DtCrowdAgent agent, RcVec3f centre, int slot, ref long polyRef)
    {
        if (slot <= 0)
        {
            return centre;
        }

        var distance = agent.option.radius * _slotSpacing * MathF.Sqrt(slot);
        var angle = slot * _slotAngle;
        var wanted = new RcVec3f(centre.X + (MathF.Cos(angle) * distance), centre.Y, centre.Z + (MathF.Sin(angle) * distance));
        if (_slideQuery!.MoveAlongSurface(polyRef, centre, wanted, _queryFilter, out var reached, _slotVisited, out var visited, _slotVisited.Length).Failed() || visited == 0)
        {
            return centre;
        }

        polyRef = _slotVisited[visited - 1];
        if (_slideQuery.GetPolyHeight(polyRef, reached, out var height).Succeeded())
        {
            reached.Y = height;
        }

        return reached;
    }

    private void CollectTakenSlots(DtCrowdAgent agent, Vector3 goal)
    {
        _slotsTaken.Clear();
        foreach (var (index, slot) in _slots)
        {
            if (index == agent.idx || !SharesGoal(slot.Goal, goal))
            {
                continue;
            }

            var reach = (slot.Agent.option.radius * _slotSpacing * MathF.Sqrt(slot.Index)) + _parkedSlack;
            var dx = slot.Agent.npos.X - goal.X;
            var dy = slot.Agent.npos.Z - goal.Y;
            if (slot.Agent.targetState != DtMoveRequestState.DT_CROWDAGENT_TARGET_NONE || (dx * dx) + (dy * dy) <= reach * reach)
            {
                _slotsTaken.Add(slot.Index);
            }
        }
    }

    private int PickSlot(DtCrowdAgent agent, Vector3 goal)
    {
        CollectTakenSlots(agent, goal);

        if (_slotsTaken.Count == 0)
        {
            return 0;
        }

        if (_slots.TryGetValue(agent.idx, out var own) && !_slotsTaken.Contains(own.Index))
        {
            return own.Index;
        }

        var free = 0;
        while (_slotsTaken.Contains(free))
        {
            free++;
        }

        return free;
    }

    private bool TrySlideGoal(DtCrowdAgent agent, RcVec3f target)
    {
        if (agent.targetState != DtMoveRequestState.DT_CROWDAGENT_TARGET_VALID || agent.partial || _slideQuery == null)
        {
            return false;
        }

        if (RcVec3f.DistanceSquared(agent.targetPos, target) > _goalSlideDistance * _goalSlideDistance)
        {
            return false;
        }

        if (!agent.corridor.MoveTargetPosition(target, _slideQuery, agent.option.queryFilterType == _noDropFilterType ? _noDropFilter : _queryFilter))
        {
            return false;
        }

        var reached = agent.corridor.GetTarget();
        if (((reached.X - target.X) * (reached.X - target.X)) + ((reached.Z - target.Z) * (reached.Z - target.Z)) > _goalSlideTolerance * _goalSlideTolerance)
        {
            return false;
        }

        agent.targetPos = reached;
        agent.targetRef = agent.corridor.GetLastPoly();
        return true;
    }

    private bool TryEnsureCrowd()
    {
        if (_crowd != null)
        {
            return true;
        }

        var mesh = _navMesh.NavMesh;
        if (mesh == null)
        {
            return false;
        }

        // The filter factory is indexed by queryFilterType; every agent uses type 0, and PIN has no custom
        // filtering, so the crowd pathfinds with the same stock filter NavMeshService uses.
        _slideQuery = new DtNavMeshQuery(mesh);
        _crowd = new DtCrowd(
            new DtCrowdConfig(_maxAgentRadius)
            {
                pathQueueSize = _pathQueueSize,
                maxFindPathIterations = _pathIterationsPerUpdate,
                maxTargetFindPathIterations = _pathIterationsPerRequest,
            },
            mesh,
            type => type == _noDropFilterType ? _noDropFilter : _queryFilter);

        _logger.Information(
            "Crowd navigation enabled: agentRadius={Radius} agentHeight={Height} separationWeight={Separation}",
            _agent.AgentRadius,
            _agent.AgentHeight,
            _settings.CrowdSeparationWeight);
        return true;
    }

    private DtCrowdAgentParams BuildParams(float radius, float height, float maxSpeed, float maxAcceleration)
    {
        // Obstacle avoidance and separation are independent: avoidance is "do not run into each other",
        // separation is "push apart even when not on a collision course".
        var config = new DtCrowdAgentConfig
        {
            anticipateTurns = true,
            optimizeVis = true,
            optimizeTopo = true,
            obstacleAvoidance = true,
            obstacleAvoidanceType = _obstacleAvoidanceType,
            separation = _settings.CrowdSeparationWeight > 0f,
            separationWeight = _settings.CrowdSeparationWeight,
        };

        return new DtCrowdAgentParams
        {
            radius = radius,
            height = height,
            maxAcceleration = maxAcceleration,
            maxSpeed = maxSpeed,
            collisionQueryRange = MathF.Min(radius * _collisionQueryRangeFactor, (radius * 2f) + _collisionQueryReach),
            pathOptimizationRange = radius * _pathOptimizationRangeFactor,
            separationWeight = _settings.CrowdSeparationWeight,
            updateFlags = config.GetUpdateFlags(),
            obstacleAvoidanceType = _obstacleAvoidanceType,
            queryFilterType = 0,
        };
    }

    private void EnsureScratch(IList<DtCrowdAgent> agents)
    {
        int maxIndex = 0;
        foreach (var agent in agents)
        {
            maxIndex = Math.Max(maxIndex, agent.idx);
        }

        if (maxIndex >= _preUpdatePos.Length)
        {
            var size = maxIndex + 64;
            Array.Resize(ref _preUpdatePos, size);
            Array.Resize(ref _planned, size);
        }
    }

    /// <summary>
    ///     Periodic Debug-level snapshot of what the crowd is doing. Only runs when
    ///     <see cref="GameServerSettings.CrowdDebugLogging" /> is on; the counters exist purely to feed it.
    /// </summary>
    private void LogCadence(IList<DtCrowdAgent> agents, long startTimestamp, float dt)
    {
        if (!_settings.CrowdDebugLogging)
        {
            return;
        }

        _updateCount++;

        long elapsedMs = (Stopwatch.GetTimestamp() - startTimestamp) * 1000 / Stopwatch.Frequency;
        _cadenceMs += elapsedMs;

        if (_updateCount % _logCadenceTicks != 0)
        {
            return;
        }

        int moving = 0;
        int offMesh = 0;
        int noPath = 0;
        float fastest = 0f;
        foreach (var agent in agents)
        {
            if (agent.state == DtCrowdAgentState.DT_CROWDAGENT_STATE_INVALID)
            {
                offMesh++;
            }

            if (agent.targetState is DtMoveRequestState.DT_CROWDAGENT_TARGET_NONE
                or DtMoveRequestState.DT_CROWDAGENT_TARGET_FAILED)
            {
                noPath++;
            }

            var speed = MathF.Sqrt((agent.vel.X * agent.vel.X) + (agent.vel.Z * agent.vel.Z));
            if (speed > 0.01f)
            {
                moving++;
            }

            fastest = Math.Max(fastest, speed);
        }

        _logger.Debug(
            "Crowd step: agents={Agents} moving={Moving} offMesh={OffMesh} noPath={NoPath} fastest={Fastest:F1}u/s dt={Dt:F1}ms mean={Mean:F2}ms",
            agents.Count,
            moving,
            offMesh,
            noPath,
            fastest,
            dt,
            _cadenceMs / (float)_logCadenceTicks);

        _cadenceMs = 0;
    }
}
