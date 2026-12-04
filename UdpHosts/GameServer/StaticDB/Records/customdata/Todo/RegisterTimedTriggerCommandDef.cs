namespace GameServer.StaticDB.Records.customdata;

public record RegisterTimedTriggerCommandDef : ICommandDef
{
    public uint Id { get; set; }
    public uint? Chain { get; set; }
    public uint? DelayMs { get; set; }
}
