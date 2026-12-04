namespace GameServer.StaticDB.Records.dbvisualrecords;
using FauFau.Util.CommmonDataTypes;

public record class Hardpoints
{
    public HalfMatrix4x3 Transform { get; set; }
    public string Name { get; set; }
    public uint MeshAssetId { get; set; }
}
