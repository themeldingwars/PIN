#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuUtilities;
using GameServer.Entities.Character;
using GameServer.Physics.PoseLoader;
using Shared.Collision.Tagfile;
using static GameServer.Physics.PoseLoader.PoseData;

namespace GameServer.Physics;

public enum MeshFace : byte
{
    None,
    Front,
    Back,
}

public struct CompoundCacheEntry
{
    public TypedIndex ShapeIndex;
}

public struct ActivePoseShapeData
{
    public TypedIndex ShapeId;
    public ShapeFlags ShapeFlags = new();
    public int Material;
    public string Name = string.Empty;
    public float DamageMod = 1.0f;
    public string HitTagType = "Default";
    public MeshFace Face;

    public ActivePoseShapeData()
    {
    }
}

/// <summary>
///    Creating physics shapes from posefiles
/// </summary>
public partial class PhysicsEngine
{
    /// <summary>
    ///     AssetId + Scale to Shape (TypedIndex) cache
    ///     This ensures we don't store duplicates of the same shapes, well, except for the actual primitives used... :thinking:
    /// </summary>
    private readonly Dictionary<AssetCompoundKey, CompoundCacheEntry> _compoundCache = [];
    private readonly Dictionary<BodySize, TypedIndex> _bodySizeShapes = [];

    private readonly Dictionary<TypedIndex, Dictionary<int, ActivePoseShapeData>> _poseCompoundData = [];

    private readonly Dictionary<uint, List<(StaticDescription[] Statics, uint Material)>> _ragdollBodies = [];

    public (CompoundCacheEntry, Dictionary<int, ActivePoseShapeData>) CreateActivePose(PoseData poseDef, Vector3 offset, float scale = 1f, uint ragdollId = 0)
    {
        var result = new Dictionary<int, ActivePoseShapeData>();
        var builder = new CompoundBuilder(BufferPool, Simulation.Shapes, poseDef.Shapes.Capacity);
        QuaternionEx.GetQuaternionBetweenNormalizedVectors(Vector3.UnitY, Vector3.UnitZ, out Quaternion rotateYToZ);
        int childIndex = 0; // We need this for lookups so we manually track it...
        foreach (var (name, shapeDef) in poseDef.Shapes)
        {
            if (name == "CatchAll" || name == "NPCWarning")
            {
                // TODO: CatchAll and NPCWarning should have some separate collision check but don't know how it should work yet
                continue;
            }

            if (shapeDef.Flags.RagdollQueryOnly && shapeDef is HKXShapeDef && string.IsNullOrEmpty(shapeDef.HitTagType))
            {
                continue;
            }

            if (shapeDef.Flags.RagdollQueryOnly && !string.IsNullOrEmpty(shapeDef.HitTagType))
            {
                foreach (var (statics, material) in RagdollBodies(ragdollId))
                {
                    if (material != shapeDef.Material)
                    {
                        continue;
                    }

                    foreach (var body in statics)
                    {
                        var bodyPose = body.Pose;
                        bodyPose.Position *= scale;
                        foreach (var (convex, face) in ConvexChildren(body.Shape, poseDef.Name, name, scale))
                        {
                            builder.AddForKinematic(convex, bodyPose, 1);
                            result.Add(childIndex++, new ActivePoseShapeData()
                            {
                                DamageMod = shapeDef.DamageMod,
                                HitTagType = shapeDef.HitTagType,
                                Material = shapeDef.Material,
                                Name = shapeDef.Name,
                                ShapeFlags = shapeDef.Flags,
                                ShapeId = convex,
                                Face = face,
                            });
                        }
                    }
                }

                continue;
            }

            TypedIndex shapeId;
            var pose = RigidPose.Identity;
            pose.Position = shapeDef.Origin;

            if (shapeDef is HKXShapeDef hkx)
            {
                _logger.Debug("Pose {PoseFileName} - {ShapeName} is HKX shape {Filename}", poseDef.Name, name, hkx.Filename);

                var assetId = hkx.Filename;
                var statics = LoadRigidBody(assetId);
                if (statics.Length == 0)
                {
                    _logger.Debug("No shapes from tagfile, returning a placeholder", shapeDef);
                    shapeId = Simulation.Shapes.Add(new Sphere(1));
                    builder.AddForKinematic(shapeId, pose, 1);
                    result.Add(childIndex++, new ActivePoseShapeData()
                    {
                        DamageMod = shapeDef.DamageMod,
                        HitTagType = shapeDef.HitTagType,
                        Material = shapeDef.Material,
                        Name = shapeDef.Name,
                        ShapeFlags = shapeDef.Flags,
                        ShapeId = shapeId,
                    });
                }

                for (int i = 0; i < statics.Length; i++)
                {
                    var stat = statics[i];
                    var statPose = stat.Pose;
                    statPose.Position = (statPose.Position + shapeDef.Origin) * scale; // NOTE: Not sure if hkx shapes in .pose files can reference a rotation?
                    foreach (var (statShapeId, face) in ConvexChildren(stat.Shape, poseDef.Name, name, scale))
                    {
                        builder.AddForKinematic(statShapeId, statPose, 1);
                        result.Add(childIndex++, new ActivePoseShapeData()
                        {
                            DamageMod = shapeDef.DamageMod,
                            HitTagType = shapeDef.HitTagType,
                            Material = shapeDef.Material,
                            Name = shapeDef.Name,
                            ShapeFlags = shapeDef.Flags,
                            ShapeId = statShapeId,
                            Face = face,
                        });
                    }
                }
            }
            else
            {
                switch (shapeDef)
                {
                    case CapsuleShapeDef capsule:
                        var capsuleRadius = capsule.Radius * scale;
                        var capsuleHeight = capsule.Height * scale;
                        shapeId = Simulation.Shapes.Add(new Capsule(capsuleRadius, capsuleHeight));
                        pose.Position = shapeDef.Origin * scale;
                        pose.Orientation = shapeDef.Rotation * rotateYToZ;
                        break;
                    case CylinderShapeDef cylinder:
                        var cylinderRadius = cylinder.Radius * scale;
                        var cylinderHeight = cylinder.Height * scale;
                        shapeId = Simulation.Shapes.Add(new Cylinder(cylinderRadius, cylinderHeight));
                        pose.Position = shapeDef.Origin * scale;
                        pose.Orientation = shapeDef.Rotation * rotateYToZ;
                        break;
                    case SphereShapeDef sphere:
                        shapeId = Simulation.Shapes.Add(new Sphere(sphere.Radius * scale));
                        pose.Position = shapeDef.Origin * scale;
                        break;
                    case TriangleShapeDef triangle:
                        if (BepuData.IsDegenerate(triangle.Vertex0, triangle.Vertex1, triangle.Vertex2))
                        {
                            _logger.Warning("Skipping degenerate triangle shape {Name}", name);
                            continue;
                        }

                        pose.Position = shapeDef.Origin * scale;
                        var v0 = triangle.Vertex0 * scale;
                        var v1 = triangle.Vertex1 * scale;
                        var v2 = triangle.Vertex2 * scale;
                        foreach (var (faceShape, face) in new[] { (new Triangle(v0, v2, v1), MeshFace.Front), (new Triangle(v0, v1, v2), MeshFace.Back) })
                        {
                            var faceId = Simulation.Shapes.Add(faceShape);
                            builder.AddForKinematic(faceId, pose, 1);
                            result.Add(childIndex++, new ActivePoseShapeData()
                            {
                                DamageMod = shapeDef.DamageMod,
                                HitTagType = shapeDef.HitTagType,
                                Material = shapeDef.Material,
                                Name = shapeDef.Name,
                                ShapeFlags = shapeDef.Flags,
                                ShapeId = faceId,
                                Face = face,
                            });
                        }

                        continue;
                    case BoxShapeDef box:
                        shapeId = Simulation.Shapes.Add(new Box(box.Extents.X * scale, box.Extents.Y * scale, box.Extents.Z * scale));
                        pose.Position = shapeDef.Origin * scale;
                        pose.Orientation = shapeDef.Rotation;
                        break;
                    default:
                        _logger.Debug("Unhandled shape", shapeDef);
                        shapeId = Simulation.Shapes.Add(new Sphere(1));
                        break;
                }

                builder.AddForKinematic(shapeId, pose, 1);

                // FIXME: The HKX route will add multiple children so the child index no longer aligns with the shape defs
                result.Add(childIndex++, new ActivePoseShapeData()
                {
                    DamageMod = shapeDef.DamageMod,
                    HitTagType = shapeDef.HitTagType,
                    Material = shapeDef.Material,
                    Name = shapeDef.Name,
                    ShapeFlags = shapeDef.Flags,
                    ShapeId = shapeId,
                });
            }
        }

        builder.BuildKinematicCompound(out var children);
        var compound = new Compound(children);
        for (int i = 0; i < childIndex; ++i)
        {
            ref var child = ref compound.Children[i];
            child.LocalPosition += offset;
        }

        var entry = new CompoundCacheEntry
        {
            ShapeIndex = Simulation.Shapes.Add(compound),
        };

        return (entry, result);
    }

    /// <summary>
    ///     An upright capsule of <paramref name="size" /> standing on the origin, for a dynamic character whose pose type
    ///     names no collision (or whose pose file is missing), like most pets. The generic fallback sphere is centred
    ///     on the origin instead, which holds the character's feet 0.9 m above the ground: it floats for clients and
    ///     its ground probe never reaches the floor, so it moves with air control only.
    /// </summary>
    /// <param name="size">The character's body size.</param>
    /// <returns>The shape.</returns>
    public TypedIndex GetBodySizeShape(BodySize size)
    {
        if (_bodySizeShapes.TryGetValue(size, out var cached))
        {
            return cached;
        }

        var radius = System.MathF.Max(0.1f, size.Radius);
        var length = System.MathF.Max(0f, size.Height - (2f * radius));
        var capsule = Simulation.Shapes.Add(new Capsule(radius, length));
        QuaternionEx.GetQuaternionBetweenNormalizedVectors(Vector3.UnitY, Vector3.UnitZ, out Quaternion rotateYToZ);

        var builder = new CompoundBuilder(BufferPool, Simulation.Shapes, 1);
        builder.AddForKinematic(capsule, new RigidPose(Vector3.Zero, rotateYToZ), 1);
        builder.BuildKinematicCompound(out var children, out _);
        builder.Dispose();

        // Bottom of the capsule at the origin, i.e. at the character's feet.
        children[0].LocalPosition = new Vector3(0f, 0f, radius + (length / 2f));
        var shape = Simulation.Shapes.Add(new Compound(children));
        _bodySizeShapes[size] = shape;
        return shape;
    }

    public TypedIndex GetAssetShape(uint assetId, Vector3 offset, float scale = 1f)
    {
        var key = new AssetCompoundKey(assetId, offset, scale);
        return GetAssetShape(key);
    }

    public TypedIndex GetAssetShape(AssetCompoundKey key)
    {
        if (_compoundCache.TryGetValue(key, out var cacheEntry))
        {
            return cacheEntry.ShapeIndex;
        }

        var assetName = key.AssetId.ToString("D8");
        var ok = PoseLoader.TryLoad(assetName, out var poseDef);
        if ((!ok || poseDef == null) && key.AssetId != 0 && LoadRigidBody(assetName).Length > 0)
        {
            poseDef = RigidBodyPose(assetName);
            ok = true;
        }

        if (ok && poseDef != null)
        {
            var (entry, result) = CreateActivePose(poseDef, key.Offset, key.Scale, key.RagdollId);
            _compoundCache[key] = entry;
            _poseCompoundData[entry.ShapeIndex] = result;
            return entry.ShapeIndex;
        }

        _logger.Debug("Returning fallback shape for assetId {assetId}", key.AssetId);
        return _fallbackShape;
    }

    public AssetCompoundKey GetCharacterPoseAsset(CharacterEntity character)
    {
        var mov = character.MovementStateContainer;
        var movestate = character.MovementStateContainer.Movestate;
        var info = character.Collision;

        var collisionId = info.PoseTypeRecord.StandingCollisionid;
        var offset = Vector3.Zero;
        var scale = character.Collision.Scale;

        if (info.AttachmentPoseId != 0)
        {
            collisionId = info.AttachmentPoseId;
            offset = info.AttachmentPoseOffset;
        }
        else if (info.PoseTypeRecord.PoseId == 0)
        {
            // PoseTypeRecord 0 provides no collision ids so let's look at the visual record instead
            if (info.HitboxCollisionId != 0)
            {
                collisionId = info.HitboxCollisionId;
            }
            else if (info.RagdollCollisionId != 0)
            {
                collisionId = info.RagdollCollisionId;
            }
            else
            {
                _logger.Warning("No suitable collisionId found during GetCharacterShape");
            }
        }
        else if (movestate == Movestate.Glider || movestate == Movestate.GliderThrusters || movestate == Movestate.GliderStalling)
        {
            collisionId = info.PoseTypeRecord.ProneCollisionid;
        }
        else if (movestate == Movestate.Falling)
        {
            collisionId = info.PoseTypeRecord.FallingCollisionid;
        }
        else if (movestate == Movestate.Knockdown || movestate == Movestate.KnockdownFalling)
        {
            collisionId = info.PoseTypeRecord.ProneCollisionid;
        }
        else if (mov.Crouch)
        {
            collisionId = info.PoseTypeRecord.CrouchedCollisionid;
        }
        else if (mov.Sprint)
        {
            collisionId = info.PoseTypeRecord.SprintingCollisionid;
        }
        else if (movestate == Movestate.Running)
        {
            collisionId = info.PoseTypeRecord.RunningCollisionid;
        }

        return new AssetCompoundKey(collisionId, offset, scale, info.RagdollCollisionId);
    }

    public TypedIndex GetCharacterShape(CharacterEntity character)
    {
        var info = character.Collision;
        if (info == null)
        {
            _logger.Debug("GetCharacterShape but no CollisionComponent");
            return _fallbackShape;
        }

        AssetCompoundKey key = GetCharacterPoseAsset(character);
        return GetAssetShape(key);
    }

    private static PoseData RigidBodyPose(string assetName)
    {
        return new PoseData
        {
            Name = assetName,
            Shapes = new Dictionary<string, ShapeDef>
            {
                ["Body"] = new HKXShapeDef
                {
                    Name = "Body",
                    DamageMod = 1f,
                    HitTagType = string.Empty,
                    Flags = new ShapeFlags(),
                    Material = 0,
                    Origin = Vector3.Zero,
                    Rotation = Quaternion.Identity,
                    Filename = assetName,
                },
            },
        };
    }

    private List<(TypedIndex Shape, MeshFace Face)> ConvexChildren(TypedIndex shape, string poseName, string shapeName, float scale)
    {
        if (shape.Type != Mesh.Id)
        {
            if (shape.Type == Compound.Id || shape.Type == BigCompound.Id)
            {
                _logger.Warning("Pose {PoseFileName} - {ShapeName} has a compound child shape, which a pose compound cannot hold; skipping it", poseName, shapeName);
                return [];
            }

            return [(shape, MeshFace.None)];
        }

        ref var mesh = ref Simulation.Shapes.GetShape<Mesh>(shape.Index);
        var triangles = new List<(TypedIndex Shape, MeshFace Face)>(mesh.Triangles.Length * 2);
        for (int i = 0; i < mesh.Triangles.Length; i++)
        {
            ref var source = ref mesh.Triangles[i];
            var a = source.A * mesh.Scale * scale;
            var b = source.B * mesh.Scale * scale;
            var c = source.C * mesh.Scale * scale;
            if (BepuData.IsDegenerate(a, b, c))
            {
                continue;
            }

            triangles.Add((Simulation.Shapes.Add(new Triangle(a, b, c)), MeshFace.Front));
            triangles.Add((Simulation.Shapes.Add(new Triangle(a, c, b)), MeshFace.Back));
        }

        _logger.Debug("Pose {PoseFileName} - {ShapeName} mesh child split into {Count} triangles", poseName, shapeName, triangles.Count);
        return triangles;
    }

    private List<(StaticDescription[] Statics, uint Material)> RagdollBodies(uint ragdollId)
    {
        if (ragdollId == 0)
        {
            return [];
        }

        if (!_ragdollBodies.TryGetValue(ragdollId, out var bodies))
        {
            bodies = _rigidBodyLoader.LoadRagdollBodies(ragdollId.ToString("D8"));
            _ragdollBodies[ragdollId] = bodies;
            _logger.Debug("Ragdoll {RagdollId} has {Count} bodies, materials {Materials}", ragdollId, bodies.Count, string.Join(",", bodies.Select(b => b.Material)));
        }

        return bodies;
    }
}