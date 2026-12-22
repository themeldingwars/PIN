namespace GameServer.StaticDB.Records.customdata;

public record NPCSpawnCommandDef : ICommandDef
{
    public uint Id { get; set; }

    // "<ability id>. <ability name>": what runs this spawn (names pets in /pets, the server has no localized text).
    public string Comment { get; set; } = string.Empty;

    // [AeroSdb("dbcharacter::Monster", "id")]
    public uint MonsterId { get; set; } = 0;
    public bool SetOwner { get; set; } = false;

    // Monster level (indexes dbcharacter::MonsterScaling). 0 = use the character default level.
    public byte Level { get; set; } = 0;

    // Server-only NPC: never scoped to any client. Used by the turret gunner spawns, which the original server
    // references through Turret::ObserverView.GunnerId but never sends a Character view for.
    public bool Hidden { get; set; } = false;
}