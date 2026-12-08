using System.Numerics;
using BepuPhysics.Collidables;

namespace GameServer.Physics;

public struct SegmentRaycastHit
{
    public bool Hit;
    public float T;
    public Vector3 HitPosition;
    public Vector3 Normal;
    public ulong HitEntityId;
    public int ChildIndex;
    public int SurfaceChildIndex;
    public CollidableReference Collidable;
    public bool HasTestedBodyPose;
    public BepuPhysics.RigidPose TestedBodyPose;
    public Vector3 RayOrigin;
    public Vector3 RayDirection;
}
