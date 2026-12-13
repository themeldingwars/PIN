using System.Collections.Generic;

namespace GameServer.StaticDB.Records.customdata;

public record TinyObjectCreateCommandDef : ICommandDef
{
    public uint Id { get; set; }
    public uint Type { get; set; }
    public Dictionary<uint, uint> TypeByCreator { get; set; }
    public bool MaxFromRegister { get; set; }
}