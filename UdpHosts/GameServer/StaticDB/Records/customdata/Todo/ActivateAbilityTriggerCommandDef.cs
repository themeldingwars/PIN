using GameServer.Systems.Aptitude;

namespace GameServer.StaticDB.Records.customdata;

public record ActivateAbilityTriggerCommandDef : ICommandDef
{
    public uint Id { get; set; }
    public AbilityTriggerEvent? Event { get; set; }
}
