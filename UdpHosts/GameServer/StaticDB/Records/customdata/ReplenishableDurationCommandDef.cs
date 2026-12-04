namespace GameServer.StaticDB.Records.customdata;

public record ReplenishableDurationCommandDef : ICommandDef
{
    public uint Id { get; set; }
    public uint? DurationMs { get; set; }
    public byte DurationRegop { get; set; }
}