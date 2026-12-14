namespace GameServer.StaticDB.Records.customdata;

public record TargetByNPCCommandDef : ICommandDef
{
    public uint Id { get; set; }
    public byte Negate { get; set; }
}
