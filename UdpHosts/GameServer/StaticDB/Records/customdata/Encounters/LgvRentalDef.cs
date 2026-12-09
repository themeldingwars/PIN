namespace GameServer.StaticDB.Records.customdata.Encounters;

public record LgvRentalDef : IEncounterDef
{
    public SpawnPose Terminal { get; set; }
}
