using System;
using System.Numerics;
using GameServer.Navigation;

namespace GameServer.Systems.Encounters;

/// <summary>
///     Where an encounter can put a creature: on the navmesh baked for its size, on the real ground, with room around
///     its body and a navmesh path to where it has to go.
/// </summary>
public static class EncounterPlacement
{
    /// <summary>A spot between min and max from the center, roughly at the angle, from which the goal can be reached.</summary>
    public static Vector3 SpawnSpot(IShard shard, Random rng, Vector3 center, float min, float max, float angle, float radius, Vector3 goal)
    {
        var mesh = shard.Navigation?.For(radius).Mesh;
        if (mesh is not { IsLoaded: true })
        {
            return center;
        }

        var goalOnMesh = mesh.FindNearestPoly(goal, 8f, out _, out var g) ? g : goal;
        Vector3? best = null;
        var bestBlocked = int.MaxValue;
        for (var attempt = 0; attempt < 16 && bestBlocked > 0; attempt++)
        {
            var a = angle + (float)((rng.NextDouble() - 0.5) * 0.6 * attempt);
            var d = min + (float)(rng.NextDouble() * (max - min + (attempt * 0.5f)));
            var wanted = center + new Vector3(MathF.Cos(a) * d, MathF.Sin(a) * d, 0f);
            if (!mesh.FindNearestPoly(wanted, 6f, out _, out var onMesh) || !Reachable(mesh, onMesh, goalOnMesh))
            {
                continue;
            }

            var spot = OnGround(shard, onMesh);
            var blocked = Blocked(shard, spot, radius);
            if (blocked < bestBlocked)
            {
                best = spot;
                bestBlocked = blocked;
            }
        }

        return best ?? OnGround(shard, center);
    }

    /// <summary>
    ///     A clear spot within range of the site, on the side the creature comes from. The navmesh doesn't know
    ///     entities, so a path straight to the site can lead through a hull standing there.
    /// </summary>
    public static Vector3 ApproachSpot(IShard shard, Vector3 from, float radius, Vector3 site, float range)
    {
        var mesh = shard.Navigation?.For(radius).Mesh;
        var side = MathF.Atan2(from.Y - site.Y, from.X - site.X);
        if (mesh is { IsLoaded: true })
        {
            foreach (var ring in new[] { 9f, 10.5f, 7.5f, 11.5f })
            {
                foreach (var turn in new[] { 0f, 0.35f, -0.35f, 0.7f, -0.7f, 1.1f, -1.1f })
                {
                    var wanted = site + new Vector3(MathF.Cos(side + turn) * ring, MathF.Sin(side + turn) * ring, 0f);
                    if (mesh.FindNearestPoly(wanted, 2.5f, out _, out var onMesh) && Vector3.Distance(onMesh, site) <= range - 0.5f)
                    {
                        var spot = OnGround(shard, onMesh);
                        if (Blocked(shard, spot, radius) == 0)
                        {
                            return spot;
                        }
                    }
                }
            }
        }

        return Walkable(shard, site);
    }

    /// <summary>The closest point on the default navmesh, for players put down somewhere.</summary>
    public static Vector3 Walkable(IShard shard, Vector3 position)
    {
        var mesh = shard.Navigation?.Default.Mesh;
        if (mesh is { IsLoaded: true } && mesh.FindNearestPoly(position, 12f, out _, out var closest))
        {
            return closest + new Vector3(0, 0, 0.2f);
        }

        return position;
    }

    private static bool Reachable(NavMeshService mesh, Vector3 from, Vector3 goal)
    {
        if (Vector3.Distance(from, goal) < 2f)
        {
            return true;
        }

        var path = mesh.FindPath(from, goal);
        return path is { Count: > 0 } && Vector2.Distance(new Vector2(path[^1].X, path[^1].Y), new Vector2(goal.X, goal.Y)) < 3f && MathF.Abs(path[^1].Z - goal.Z) < 3f;
    }

    // The navmesh is only roughly at ground height
    private static Vector3 OnGround(IShard shard, Vector3 point)
    {
        return shard.Physics.TryFindSurfaceSpawn(point + (Vector3.UnitZ * 1.5f), -Vector3.UnitZ, 3f, 0.5f, 0.5f, 0, out var grounded)
            ? grounded
            : point + (Vector3.UnitZ * 0.3f);
    }

    // How many rays around a body standing there hit something, 0 is room all around
    private static int Blocked(IShard shard, Vector3 ground, float radius)
    {
        var blocked = 0;
        var reach = radius + 0.4f;
        foreach (var height in new[] { 0.6f, 1.4f })
        {
            var from = ground + (Vector3.UnitZ * height);
            for (var k = 0; k < 8; k++)
            {
                var a = k * MathF.PI / 4f;
                if (shard.Physics.SegmentRayCast(from, from + (new Vector3(MathF.Cos(a), MathF.Sin(a), 0f) * reach), 0, ignoreNpcs: true).Hit)
                {
                    blocked++;
                }
            }
        }

        var up = ground + (Vector3.UnitZ * 0.3f);
        if (shard.Physics.SegmentRayCast(up, up + (Vector3.UnitZ * (2.2f + radius)), 0, ignoreNpcs: true).Hit)
        {
            blocked += 4;
        }

        return blocked;
    }
}
