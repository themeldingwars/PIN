using System;
using System.Collections.Generic;
using System.Numerics;
using GameServer.Navigation;

namespace GameServer.Systems.Encounters;

/// <summary>
///     Where an encounter can put a creature: on the navmesh baked for its size, on the real ground, with room around
///     its body and a navmesh path to where it has to go.
/// </summary>
public static class EncounterPlacement
{
    // Not from the replays, which have creatures jump down cliffs our navmesh doesn't know: a via point up to 10 m off
    // the way, on ways over 15 m
    private const float _viaMinLength = 15f;
    private const float _viaMaxAside = 10f;

    /// <summary>A spot between min and max from the center, roughly at the angle, from which the goal can be reached.</summary>
    public static Vector3 SpawnSpot(IShard shard, Random rng, Vector3 center, float min, float max, float angle, float radius, Vector3 goal)
    {
        var mesh = shard.Navigation?.For(radius).Mesh;
        if (mesh is not { IsLoaded: true })
        {
            return center;
        }

        var area = TravelArea(mesh, center, goal);
        Vector3? best = null;
        var bestBlocked = int.MaxValue;
        for (var attempt = 0; attempt < 16 && bestBlocked > 0; attempt++)
        {
            var a = angle + (float)((rng.NextDouble() - 0.5) * 0.6 * attempt);
            var d = min + (float)(rng.NextDouble() * (max - min + (attempt * 0.5f)));
            var wanted = center + new Vector3(MathF.Cos(a) * d, MathF.Sin(a) * d, 0f);
            if (!mesh.FindNearestPoly(wanted, 6f, area, out _, out var onMesh))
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

        // A center on a ledge without a way down gives way to the closest point the creature can walk from
        if (best == null && mesh.FindNearestPoly(center, 30f, area, out _, out var closest))
        {
            best = OnGround(shard, closest);
        }

        return best ?? OnGround(shard, center);
    }

    /// <summary>
    ///     A clear spot within range of the site, on the side the creature comes from and with a path from there. The
    ///     navmesh doesn't know entities, so a path straight to the site can lead through a hull standing there.
    /// </summary>
    public static Vector3 ApproachSpot(IShard shard, Vector3 from, float radius, Vector3 site, float range)
    {
        var mesh = shard.Navigation?.For(radius).Mesh;
        var side = MathF.Atan2(from.Y - site.Y, from.X - site.X);
        if (mesh is { IsLoaded: true })
        {
            // Without a path the creature walks straight at the spot and into whatever is in the way
            var area = TravelArea(mesh, from, site);
            foreach (var ring in new[] { 9f, 10.5f, 7.5f, 11.5f })
            {
                foreach (var turn in new[] { 0f, 0.35f, -0.35f, 0.7f, -0.7f, 1.1f, -1.1f })
                {
                    var wanted = site + new Vector3(MathF.Cos(side + turn) * ring, MathF.Sin(side + turn) * ring, 0f);
                    if (mesh.FindNearestPoly(wanted, 2.5f, area, out _, out var onMesh) && Vector3.Distance(onMesh, site) <= range - 0.5f)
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

    /// <summary>
    ///     A point on the navmesh beside the way between the two, so creatures sent from one spot don't all walk the same
    ///     line. Null for a short way or none.
    /// </summary>
    public static Vector3? ViaPoint(IShard shard, Random rng, Vector3 from, Vector3 to)
    {
        var mesh = shard.Navigation?.Default.Mesh;
        if (mesh is not { IsLoaded: true } || mesh.FindPath(from, to) is not { Count: > 1 } path)
        {
            return null;
        }

        var length = PathLength(path);
        if (length < _viaMinLength)
        {
            return null;
        }

        // A point between a third and two thirds of the way, pushed sideways as far as the mesh goes straight from there
        var at = length * (0.33f + ((float)rng.NextDouble() * 0.34f));
        for (var i = 1; i < path.Count; i++)
        {
            var leg = Vector3.Distance(path[i - 1], path[i]);
            if (at > leg && i < path.Count - 1)
            {
                at -= leg;
                continue;
            }

            var onPath = Vector3.Lerp(path[i - 1], path[i], leg > 0f ? Math.Clamp(at / leg, 0f, 1f) : 0f);
            var direction = new Vector2(path[i].X - path[i - 1].X, path[i].Y - path[i - 1].Y);
            if (direction.LengthSquared() < 0.01f)
            {
                return null;
            }

            var across = Vector2.Normalize(new Vector2(-direction.Y, direction.X)) * (((float)rng.NextDouble() * 2f) - 1f) * _viaMaxAside;
            var wanted = onPath + new Vector3(across, 0f);
            if (mesh.Raycast(onPath, wanted, out var hit, out _))
            {
                // Short of the wall, a body doesn't fit right against it
                wanted = Vector3.Lerp(onPath, hit, 0.7f);
            }

            return mesh.FindNearestPoly(wanted, 6f, mesh.AreaAt(onPath, 3f), out _, out var via) ? via : null;
        }

        return null;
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

    // The part of the mesh a creature going from one point to the other walks in. Of the two points' parts the bigger
    // one: a goal on an island (Oilspill's spot) can't be reached from anywhere, and a creature put on a small ledge
    // next to it never gets down.
    private static int TravelArea(NavMeshService mesh, Vector3 from, Vector3 to)
    {
        var fromArea = mesh.AreaAt(from, 8f);
        var toArea = mesh.AreaAt(to, 8f);
        return mesh.AreaSize(fromArea) >= mesh.AreaSize(toArea) ? fromArea : toArea;
    }

    private static float PathLength(List<Vector3> path)
    {
        var length = 0f;
        for (var i = 1; i < path.Count; i++)
        {
            length += Vector3.Distance(path[i - 1], path[i]);
        }

        return length;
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
