using System.Numerics;
using BepuPhysics;
using Matrix3x3 = BepuUtilities.Matrix3x3;

namespace Shared.Collision.Navigation;

public struct NavLocalTriangle
{
    public Vector3 A;
    public Vector3 B;
    public Vector3 C;

    public NavLocalTriangle(Vector3 a, Vector3 b, Vector3 c)
    {
        A = a;
        B = b;
        C = c;
    }
}

public readonly struct NavInstance
{
    public readonly NavShape Shape;
    public readonly Vector3 Scale;
    public readonly RigidPose Pose;
    public readonly int ShapeType;
    public readonly bool Blocker;
    private readonly Matrix3x3 _basis;

    public NavInstance(NavShape shape, Vector3 scale, RigidPose pose, int shapeType, bool blocker)
    {
        Shape = shape;
        Scale = scale;
        Pose = pose;
        ShapeType = shapeType;
        Blocker = blocker;
        Matrix3x3.CreateFromQuaternion(pose.Orientation, out _basis);
    }

    public bool TryGetWorld(int index, out NavTriangle world)
    {
        ref readonly var local = ref Shape.Triangles[index];
        var a = local.A;
        var b = local.B;
        var c = local.C;
        if (Shape.Scaled)
        {
            a = Scale * a;
            b = Scale * b;
            c = Scale * c;
        }

        a = Transform(a);
        b = Transform(b);
        c = Transform(c);
        if (Vector3.Cross(b - a, c - a).LengthSquared() < 1e-8f)
        {
            world = default;
            return false;
        }

        if (Shape.Flip)
        {
            (b, c) = (c, b);
        }

        if (Blocker && Vector3.Cross(b - a, c - a).Z < 0f)
        {
            (b, c) = (c, b);
        }

        world = new NavTriangle(a, b, c);
        return true;
    }

    private Vector3 Transform(Vector3 local)
    {
        Matrix3x3.Transform(local, _basis, out var world);
        return Pose.Position + world;
    }
}

public sealed class NavShape(NavLocalTriangle[] triangles, bool flip, bool scaled)
{
    public NavLocalTriangle[] Triangles { get; } = triangles;

    public bool Flip { get; } = flip;

    public bool Scaled { get; } = scaled;
}
