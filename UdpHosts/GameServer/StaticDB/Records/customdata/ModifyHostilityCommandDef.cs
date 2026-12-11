namespace GameServer.StaticDB.Records.customdata;

public record ModifyHostilityCommandDef : ICommandDef
{
    public uint Id { get; set; }
    public bool? TargetSelf { get; set; }
    public uint? DurationMs { get; set; }
}
