using System;
using System.Collections.Generic;
using System.Linq;
using Serilog;
using Shared.Collision.Navigation;

namespace GameServer.Navigation;

/// <summary>
///     A navmesh and crowd per baked agent size. Agents only avoid the others on their own layer, a Brontodon and a
///     human still bump into each other through physics.
/// </summary>
public sealed class ShardNavigation
{
    private const float _fitTolerance = 1.1f;

    private readonly bool _flyers;
    private readonly bool _climbers;
    private readonly bool _bodyHeightCap;

    public ShardNavigation(uint zoneId, GameServerSettings settings, ILogger logger)
    {
        _flyers = settings.NavMeshFlyers;
        _climbers = settings.NavMeshClimbers;
        _bodyHeightCap = settings.NavMeshBodyHeightCap;
        Layers = NavMeshBuildParams.Enabled(_flyers, _climbers)
            .Select(agent =>
            {
                var mesh = new NavMeshService(logger);
                mesh.DropLinks = settings.NavMeshDropLinks;
                mesh.Load(zoneId, settings.CachePath, agent, settings.NavMeshStreaming && !settings.EnablePhysicsDebugRenderer, (long)(settings.NavMeshUnloadSeconds * 1000f / Physics.PhysicsEngine.TimeStepMs));
                return new NavigationLayer(agent, mesh, new CrowdNavigationService(mesh, agent, settings));
            })
            .ToArray();
    }

    public IReadOnlyList<NavigationLayer> Layers { get; }

    /// <summary>The mesh for human-sized agents, also used for anything that isn't about one NPC's body.</summary>
    public NavigationLayer Default => Layers[0];

    public NavigationLayer For(float bodyRadius, NavMeshAgentKind kind = NavMeshAgentKind.Walker)
    {
        var special = (kind == NavMeshAgentKind.Flyer && _flyers) || (kind == NavMeshAgentKind.Climber && _climbers);
        return (special ? Pick(bodyRadius, kind) : null) ?? Pick(bodyRadius, NavMeshAgentKind.Walker) ?? Default;
    }

    public NavigationLayer For(Entities.Character.CharacterEntity npc)
    {
        var kind = npc.HoverHeight > 0f ? NavMeshAgentKind.Flyer : npc.IsClimber ? NavMeshAgentKind.Climber : NavMeshAgentKind.Walker;
        return For(npc.BodySize.Radius, kind);
    }

    public float ClearanceFor(Entities.Character.CharacterEntity npc)
    {
        var layer = For(npc);
        return _bodyHeightCap && layer.Mesh.IsLoaded ? layer.Agent.AgentHeight - MathF.Max(0f, npc.HoverHeight) : float.MaxValue;
    }

    /// <summary>Steps every crowd once, after dropping the agents of NPCs that are gone.</summary>
    public void Update(float dt, IReadOnlySet<ulong> liveEntityIds)
    {
        foreach (var layer in Layers)
        {
            layer.Mesh.Update();
            layer.Crowd.EndObstacleSync();
            layer.Crowd.RemoveStaleAgents(liveEntityIds);
            layer.Crowd.Update(dt);
        }
    }

    private NavigationLayer Pick(float bodyRadius, NavMeshAgentKind kind)
    {
        NavigationLayer best = null;
        var bestFits = false;
        foreach (var layer in Layers)
        {
            if (!layer.Mesh.IsLoaded || layer.Agent.Kind != kind)
            {
                continue;
            }

            var fits = bodyRadius <= layer.Agent.AgentRadius * _fitTolerance;
            if (best == null
                || (fits && (!bestFits || layer.Agent.AgentRadius < best.Agent.AgentRadius))
                || (!fits && !bestFits && layer.Agent.AgentRadius > best.Agent.AgentRadius))
            {
                best = layer;
                bestFits = fits;
            }
        }

        return kind == NavMeshAgentKind.Walker || bestFits ? best : null;
    }
}
