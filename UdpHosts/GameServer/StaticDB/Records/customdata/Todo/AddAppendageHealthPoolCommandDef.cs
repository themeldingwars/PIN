namespace GameServer.StaticDB.Records.customdata;

public record AddAppendageHealthPoolCommandDef : ICommandDef
{
    public uint Id { get; set; }
    public string Hardpoint { get; set; }
    public uint PoolId { get; set; }
    public byte? DamageResponse { get; set; }
    public bool HealthFromRegister { get; set; }
    public float? MaxHealthShare { get; set; }
    public uint? DepletedEffect { get; set; }
    public uint HitMaterial { get; set; }
}
