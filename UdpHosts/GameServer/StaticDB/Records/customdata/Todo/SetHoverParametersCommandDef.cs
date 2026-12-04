namespace GameServer.StaticDB.Records.customdata;

public record SetHoverParametersCommandDef : ICommandDef
{
    public uint Id { get; set; }
    public uint? Value { get; set; }
}