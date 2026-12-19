using Aero.Gen.Attributes;

namespace GameServer.StaticDB.Records.customdata;

public record NPCEquipMonsterCommandDef : ICommandDef
{
    public uint Id { get; set; }

    [AeroSdb("dbcharacter::Monster", "id")]
    public uint MonsterId { get; set; } = 0;
}
