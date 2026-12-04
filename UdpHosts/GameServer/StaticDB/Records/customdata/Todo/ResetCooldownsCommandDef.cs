using GameServer.Systems.Aptitude.Cooldowns;

namespace GameServer.StaticDB.Records.customdata;

public record ResetCooldownsCommandDef : ICommandDef
{
    public uint Id { get; set; }
    public CooldownScope? Scope { get; set; }
    public uint TargetId { get; set; }
}
