using GameServer.Systems.Aptitude.Cooldowns;

namespace GameServer.StaticDB.Records.customdata;

public record ReduceCooldownsCommandDef : ICommandDef
{
    public uint Id { get; set; }
    public CooldownScope? Scope { get; set; }
    public uint TargetId { get; set; }
    public uint AmountMs { get; set; } = 1000;
    public byte AmountRegop { get; set; } = 2;
}
