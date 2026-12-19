using System.Runtime.CompilerServices;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;

namespace GameServer.Physics;

#nullable enable
public struct NarrowPhaseCallbacks : INarrowPhaseCallbacks
{
    public NarrowPhaseCallbacks()
    {
    }

    public PhysicsEngine? Engine { get; set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool AllowContactGeneration(int workerIndex, CollidableReference a, CollidableReference b, ref float speculativeMargin)
    {
        // NPCs do not physically block one another; local avoidance is handled by the movement system (Crowd, Phase 2).
        if (Engine is { } engine &&
            a.Mobility != CollidableMobility.Static && b.Mobility != CollidableMobility.Static &&
            engine.IsNpcBody(a.BodyHandle) && engine.IsNpcBody(b.BodyHandle))
        {
            return false;
        }

        if (Engine is { } owner && owner.IsSameEntity(a, b))
        {
            return false;
        }

        return a.Mobility == CollidableMobility.Dynamic || b.Mobility == CollidableMobility.Dynamic;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool AllowContactGeneration(int workerIndex, CollidablePair pair, int childIndexA, int childIndexB)
    {
        return Engine is not { } engine || (!engine.IsQueryOnlyChild(pair.A, childIndexA) && !engine.IsQueryOnlyChild(pair.B, childIndexB));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ConfigureContactManifold<TManifold>(int workerIndex, CollidablePair pair, ref TManifold manifold, out PairMaterialProperties pairMaterial)
        where TManifold : unmanaged, IContactManifold<TManifold>
    {
        var friction = 1f;
        if (Engine is { } engine && manifold.Count > 0)
        {
            if (pair.B.Mobility == CollidableMobility.Static && engine.IsNpcBody(pair.A.BodyHandle))
            {
                friction = engine.NpcContactFriction(pair.A.BodyHandle, manifold.GetNormal(0).Z);
            }
            else if (pair.A.Mobility == CollidableMobility.Static && engine.IsNpcBody(pair.B.BodyHandle))
            {
                friction = engine.NpcContactFriction(pair.B.BodyHandle, manifold.GetNormal(0).Z);
            }
        }

        if (Engine is { } coastEngine && (coastEngine.IsCoastingVehicleBody(pair.A) || coastEngine.IsCoastingVehicleBody(pair.B)))
        {
            friction = 0f;
        }

        pairMaterial = new PairMaterialProperties { FrictionCoefficient = friction, MaximumRecoveryVelocity = 2, SpringSettings = new SpringSettings(30, 1) };
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool ConfigureContactManifold(int workerIndex, CollidablePair pair, int childIndexA, int childIndexB, ref ConvexContactManifold manifold)
    {
        return true;
    }

    public readonly void Dispose()
    {
    }

    public readonly void Initialize(Simulation simulation)
    {
    }
}