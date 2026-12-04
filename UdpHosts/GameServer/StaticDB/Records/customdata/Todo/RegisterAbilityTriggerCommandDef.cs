using GameServer.Systems.Aptitude;
using GameServer.Systems.Combat;

namespace GameServer.StaticDB.Records.customdata;

public record RegisterAbilityTriggerCommandDef : ICommandDef
{
    public uint Id { get; set; }
    public AbilityTriggerEvent? Event { get; set; }
    public uint? Chain { get; set; }
    public uint? Ability { get; set; }
    public byte? DamageType { get; set; }
    public DamageOrigin? DamageOrigin { get; set; }
    public bool? Critical { get; set; }
    public bool? Headshot { get; set; }
    public bool? Ultimate { get; set; }
}
