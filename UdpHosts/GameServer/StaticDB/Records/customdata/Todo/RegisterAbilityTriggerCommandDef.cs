namespace GameServer.StaticDB.Records.customdata;

public record RegisterAbilityTriggerCommandDef : ICommandDef
{
    public uint Id { get; set; }
    public uint? ImmediateChain { get; set; }
}