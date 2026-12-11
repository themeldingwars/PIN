using System.Numerics;
using GameServer.Entities;

namespace GameServer.StaticDB.Records.customdata.Encounters;

public interface IEncounterDef
{
}

public record SpawnPose
{
    public Vector3 Position { get; set; }
    public Quaternion Orientation { get; set; }

    public static SpawnPose Of(BaseEntity entity) => new() { Position = entity.Position, Orientation = entity.Orientation };
}
