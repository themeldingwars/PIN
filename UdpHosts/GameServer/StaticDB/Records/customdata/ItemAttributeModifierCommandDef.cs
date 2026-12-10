namespace GameServer.StaticDB.Records.customdata;

public record ItemAttributeModifierCommandDef : ICommandDef
{
    public uint Id { get; set; }
    public ushort? AttributeId { get; set; }
    public float? Value { get; set; }
}
