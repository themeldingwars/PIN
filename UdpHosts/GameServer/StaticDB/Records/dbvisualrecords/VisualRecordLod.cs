namespace GameServer.StaticDB.Records.dbvisualrecords;
public record class VisualRecordLod
{
    public uint MeshAssetId { get; set; }
    public uint VisualRecordLodId { get; set; }
    public uint VisualRecordId { get; set; }
    public byte NoCull { get; set; }
    public byte Order { get; set; }
}
