using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;

namespace Shared.Collision.Navigation;

/// <summary>
///     Converts Bepu collision shapes (looked up in a <see cref="Shapes"/> collection from the
///     static's <see cref="TypedIndex" />) into world-space triangles for navmesh baking.
///     Primitives (sphere/capsule/cylinder) are tessellated with a fixed radial segment count.
/// </summary>
public sealed class ShapeTriangulator
{
    private readonly Shapes _shapes;
    private readonly int _radialSegments;
    private readonly Dictionary<object, NavShape> _cache = [];

    public ShapeTriangulator(Shapes shapes, int radialSegments = 16)
    {
        _shapes = shapes;
        _radialSegments = Math.Max(3, radialSegments);
    }

    /// <summary>Triangulates a single static (pose + shape) into world-space triangles.</summary>
    /// <param name="staticDescription">The static's pose and shape to triangulate.</param>
    /// <param name="output">Receives the generated world-space triangles.</param>
    public void Triangulate(in StaticDescription staticDescription, List<NavTriangle> output)
    {
        var instances = new List<NavInstance>();
        Describe(staticDescription.Shape, staticDescription.Pose, false, instances);
        foreach (var instance in instances)
        {
            for (int i = 0; i < instance.Shape.Triangles.Length; i++)
            {
                if (instance.TryGetWorld(i, out var triangle))
                {
                    output.Add(triangle);
                }
            }
        }
    }

    public void Describe(TypedIndex shape, RigidPose pose, bool blocker, List<NavInstance> output)
    {
        if (!shape.Exists)
        {
            return;
        }

        switch (shape.Type)
        {
            case Mesh.Id:
            {
                var mesh = _shapes.GetShape<Mesh>(shape.Index);
                var key = (shape.Type, (object)MeshKey(mesh));
                output.Add(new NavInstance(Cached(key, () => LocalMesh(mesh)), mesh.Scale, pose, shape.Type, blocker));
                break;
            }

            case ConvexHull.Id:
                output.Add(new NavInstance(Cached((shape.Type, shape.Index), () => LocalConvexHull(_shapes.GetShape<ConvexHull>(shape.Index))), Vector3.One, pose, shape.Type, blocker));
                break;
            case Box.Id:
            {
                var box = _shapes.GetShape<Box>(shape.Index);
                output.Add(new NavInstance(Cached((shape.Type, (box.HalfWidth, box.HalfHeight, box.HalfLength)), () => LocalBox(box)), Vector3.One, pose, shape.Type, blocker));
                break;
            }

            case Triangle.Id:
            {
                var tri = _shapes.GetShape<Triangle>(shape.Index);
                output.Add(new NavInstance(new NavShape([new NavLocalTriangle(tri.A, tri.B, tri.C)], false, false), Vector3.One, pose, shape.Type, blocker));
                break;
            }

            case Sphere.Id:
            {
                var sphere = _shapes.GetShape<Sphere>(shape.Index);
                output.Add(new NavInstance(Cached((shape.Type, sphere.Radius), () => LocalSphere(sphere)), Vector3.One, pose, shape.Type, blocker));
                break;
            }

            case Cylinder.Id:
            {
                var cylinder = _shapes.GetShape<Cylinder>(shape.Index);
                output.Add(new NavInstance(Cached((shape.Type, (cylinder.Radius, cylinder.HalfLength)), () => LocalCylinder(cylinder)), Vector3.One, pose, shape.Type, blocker));
                break;
            }

            case Capsule.Id:
            {
                var capsule = _shapes.GetShape<Capsule>(shape.Index);
                output.Add(new NavInstance(Cached((shape.Type, (capsule.Radius, capsule.HalfLength)), () => LocalCapsule(capsule)), Vector3.One, pose, shape.Type, blocker));
                break;
            }

            case Compound.Id:
            {
                var compound = _shapes.GetShape<Compound>(shape.Index);
                for (int i = 0; i < compound.Children.Length; i++)
                {
                    ref var child = ref compound.Children[i];
                    RigidPose.MultiplyWithoutOverlap(child.AsPose(), pose, out var composed);
                    Describe(child.ShapeIndex, composed, blocker, output);
                }

                break;
            }

            case BigCompound.Id:
            {
                var compound = _shapes.GetShape<BigCompound>(shape.Index);
                for (int i = 0; i < compound.Children.Length; i++)
                {
                    ref var child = ref compound.Children[i];
                    RigidPose.MultiplyWithoutOverlap(child.AsPose(), pose, out var composed);
                    Describe(child.ShapeIndex, composed, blocker, output);
                }

                break;
            }
        }
    }

    private static unsafe nint MeshKey(Mesh mesh)
    {
        return (nint)mesh.Triangles.Memory;
    }

    private static Vector3 GetHullPoint(ConvexHull hull, HullVertexIndex index)
    {
        hull.GetPoint(index, out var point);
        return point;
    }

    private static Vector3 RadialDir(int i, int segments)
    {
        return new Vector3(MathF.Cos(Angle(i, segments)), 0, MathF.Sin(Angle(i, segments)));
    }

    private static float Angle(int i, int segments)
    {
        return (2f * MathF.PI * i) / segments;
    }

    private static NavShape LocalMesh(Mesh mesh)
    {
        var triangles = new NavLocalTriangle[mesh.Triangles.Length];
        for (int i = 0; i < triangles.Length; i++)
        {
            ref var source = ref mesh.Triangles[i];
            triangles[i] = new NavLocalTriangle(source.A, source.B, source.C);
        }

        return new NavShape(triangles, false, true);
    }

    private static NavShape LocalConvexHull(ConvexHull hull)
    {
        var triangles = new List<NavLocalTriangle>();
        int faceCount = hull.FaceToVertexIndicesStart.Length;
        for (int face = 0; face < faceCount; face++)
        {
            hull.GetVertexIndicesForFace(face, out var faceVerts);
            int count = faceVerts.Length;
            if (count < 3)
            {
                continue;
            }

            var first = GetHullPoint(hull, faceVerts[0]);
            for (int i = 1; i + 1 < count; i++)
            {
                triangles.Add(new NavLocalTriangle(first, GetHullPoint(hull, faceVerts[i]), GetHullPoint(hull, faceVerts[i + 1])));
            }
        }

        return new NavShape([.. triangles], true, false);
    }

    private static NavShape LocalBox(Box box)
    {
        var hw = box.HalfWidth;
        var hh = box.HalfHeight;
        var hl = box.HalfLength;
        var c = new[]
        {
            new Vector3(hw, hh, hl), new Vector3(hw, hh, -hl), new Vector3(hw, -hh, hl), new Vector3(hw, -hh, -hl),
            new Vector3(-hw, hh, hl), new Vector3(-hw, hh, -hl), new Vector3(-hw, -hh, hl), new Vector3(-hw, -hh, -hl),
        };
        var f = new[]
        {
            0, 2, 3, 0, 3, 1,   // +X
            4, 5, 7, 4, 7, 6,   // -X
            0, 4, 6, 0, 6, 2,   // +Z
            1, 3, 7, 1, 7, 5,   // -Z
            0, 1, 5, 0, 5, 4,   // +Y (top)
            2, 6, 7, 2, 7, 3,   // -Y (bottom)
        };
        var triangles = new NavLocalTriangle[f.Length / 3];
        for (int i = 0; i < f.Length; i += 3)
        {
            triangles[i / 3] = new NavLocalTriangle(c[f[i]], c[f[i + 1]], c[f[i + 2]]);
        }

        return new NavShape(triangles, true, false);
    }

    private NavShape Cached(object key, Func<NavShape> create)
    {
        if (!_cache.TryGetValue(key, out var shape))
        {
            shape = create();
            _cache[key] = shape;
        }

        return shape;
    }

    private NavShape LocalSphere(Sphere sphere)
    {
        int radial = _radialSegments;
        int rings = Math.Max(2, radial / 2);
        var ringY = new Vector3[rings + 1];
        var ringCos = new float[rings + 1];
        var ringSin = new float[rings + 1];
        for (int j = 0; j <= rings; j++)
        {
            var phi = (MathF.PI * j) / rings;
            ringY[j] = new Vector3(0, MathF.Cos(phi), 0) * sphere.Radius;
            ringCos[j] = MathF.Cos(phi) * sphere.Radius;
            ringSin[j] = MathF.Sin(phi) * sphere.Radius;
        }

        var triangles = new List<NavLocalTriangle>();
        for (int j = 0; j < rings; j++)
        {
            for (int i = 0; i < radial; i++)
            {
                var a0 = Angle(i, radial);
                var a1 = Angle(i + 1, radial);
                var t0 = new Vector3(MathF.Cos(a0), 0, MathF.Sin(a0));
                var t1 = new Vector3(MathF.Cos(a1), 0, MathF.Sin(a1));
                triangles.Add(new NavLocalTriangle(
                    ringY[j] + (t0 * ringSin[j]),
                    ringY[j] + (t1 * ringSin[j]),
                    ringY[j + 1] + (t1 * ringSin[j + 1])));
                triangles.Add(new NavLocalTriangle(
                    ringY[j] + (t0 * ringSin[j]),
                    ringY[j + 1] + (t1 * ringSin[j + 1]),
                    ringY[j + 1] + (t0 * ringSin[j + 1])));
            }
        }

        return new NavShape([.. triangles], true, false);
    }

    private NavShape LocalCylinder(Cylinder cylinder)
    {
        var r = cylinder.Radius;
        var hl = cylinder.HalfLength;
        var top = new Vector3(0, hl, 0);
        var bottom = new Vector3(0, -hl, 0);
        var triangles = new List<NavLocalTriangle>();
        for (int i = 0; i < _radialSegments; i++)
        {
            var d0 = RadialDir(i, _radialSegments);
            var d1 = RadialDir(i + 1, _radialSegments);

            // Wound outward like the box, the flip turns it the way Recast wants
            triangles.Add(new NavLocalTriangle(bottom + (d0 * r), top + (d1 * r), bottom + (d1 * r)));
            triangles.Add(new NavLocalTriangle(bottom + (d0 * r), top + (d0 * r), top + (d1 * r)));
            triangles.Add(new NavLocalTriangle(top, top + (d1 * r), top + (d0 * r)));
            triangles.Add(new NavLocalTriangle(bottom, bottom + (d0 * r), bottom + (d1 * r)));
        }

        return new NavShape([.. triangles], true, false);
    }

    private NavShape LocalCapsule(Capsule capsule)
    {
        var r = capsule.Radius;
        var hl = capsule.HalfLength;
        var topPole = new Vector3(0, hl + r, 0);
        var bottomPole = new Vector3(0, -hl - r, 0);
        var triangles = new List<NavLocalTriangle>();
        for (int i = 0; i < _radialSegments; i++)
        {
            var d0 = RadialDir(i, _radialSegments);
            var d1 = RadialDir(i + 1, _radialSegments);

            // Wound outward like the cylinder, the flip turns it the way Recast wants
            triangles.Add(new NavLocalTriangle((-hl * Vector3.UnitY) + (d0 * r), (hl * Vector3.UnitY) + (d1 * r), (-hl * Vector3.UnitY) + (d1 * r)));
            triangles.Add(new NavLocalTriangle((-hl * Vector3.UnitY) + (d0 * r), (hl * Vector3.UnitY) + (d0 * r), (hl * Vector3.UnitY) + (d1 * r)));

            // top hemisphere approximated as a cone fan from the top pole
            triangles.Add(new NavLocalTriangle(topPole, (hl * Vector3.UnitY) + (d1 * r), (hl * Vector3.UnitY) + (d0 * r)));

            // bottom hemisphere
            triangles.Add(new NavLocalTriangle(bottomPole, (-hl * Vector3.UnitY) + (d0 * r), (-hl * Vector3.UnitY) + (d1 * r)));
        }

        return new NavShape([.. triangles], true, false);
    }
}
