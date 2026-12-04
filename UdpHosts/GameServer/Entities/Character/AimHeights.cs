using System.Collections.Concurrent;
using GameServer.StaticDB;

namespace GameServer.Entities.Character;

public readonly record struct AimHeights(float Muzzle, float Torso)
{
    public static readonly AimHeights Biped = new(1.62f, 1.0f);

    private static readonly ConcurrentDictionary<(uint, float), AimHeights> _byVisualRecord = new();

    public static AimHeights ForVisualRecord(uint visualRecordId, float scale) => _byVisualRecord.GetOrAdd((visualRecordId, scale), Read);

    private static AimHeights Read((uint VisualRecordId, float Scale) key)
    {
        var mesh = SDBInterface.GetVisualRecordMesh(key.VisualRecordId);
        if (mesh == 0
            || SDBInterface.GetHardpoint(mesh, "FX_Head") is not { } head
            || SDBInterface.GetHardpoint(mesh, "FX_Torso") is not { } torso)
        {
            return Biped;
        }

        return new AimHeights(head.Z * key.Scale, torso.Z * key.Scale);
    }
}
