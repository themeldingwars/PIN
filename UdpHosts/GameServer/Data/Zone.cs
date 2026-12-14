using System.Collections.Generic;
using System.Numerics;
using GameServer.StaticDB;

namespace GameServer.Data;

public class Zone
{
    public Zone()
    {
        POIs = [];
    }

    public uint ID { get; set; }
    public string Name { get; set; }
    public ulong Timestamp { get; set; }
    public Dictionary<string, Vector3> POIs { get; protected set; }
    public uint DefaultOutpostId { get; set; }
    public ZoneType Type => TypeOf(ID);
    public bool IsOpenWorld => Type is ZoneType.OpenWorld or ZoneType.OpenWorldPvP;

    public static ZoneType TypeOf(uint zoneId)
    {
        return (ZoneType?)SDBInterface.GetZoneRecord(zoneId)?.ZoneType ?? ZoneType.Other;
    }
}