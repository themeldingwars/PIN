using System.Collections.Generic;
using System.Numerics;
using System.Text.Json.Serialization;

namespace Shared.Content.Zones.Encounters;

/// <summary>
///     The Crash Down story mission (zone 1003): Slingshot flies the players to Oilspill's wreck on Harvester Island,
///     they blow the door open, defend the wreck, bring parts for the repair, beat the Ultra Culex and leave. The flow
///     lives in the server's CrashDown encounter, this entry holds where everything stands and the tunable numbers.
/// </summary>
public sealed record ZoneCrashDown : ZoneEncounter
{
    /// <summary>Slingshot's flight in, evenly spaced in time, ending over the landing.</summary>
    public List<NamedPose> FlightIn { get; init; } = [];

    /// <summary>Where Slingshot's dropship sets the players down and waits.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Pose? Landing { get; init; }

    /// <summary>Slingshot's flight away from the landing, evenly spaced in time.</summary>
    public List<NamedPose> FlightOut { get; init; } = [];

    /// <summary>The wreck. Its type is the SDB deployable.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PlacedObject? Wreck { get; init; }

    /// <summary>The interaction point of the explosives cache.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Pose? Explosives { get; init; }

    /// <summary>The explosive lying on the cache.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Pose? ExplosivesProp { get; init; }

    /// <summary>The interaction point on the wreck's door.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Pose? Door { get; init; }

    /// <summary>The charge once it's planted on the door.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Pose? Charge { get; init; }

    /// <summary>Oilspill's dropship as a vehicle, where the wreck lay once the door is blown.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Pose? Ship { get; init; }

    /// <summary>Oilspill's repaired dropship taking off with the players.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Pose? Takeoff { get; init; }

    /// <summary>Where the repaired dropship flies to before the players leave the instance.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Pose? Exit { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Pose? Oilspill { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Pose? Rivers { get; init; }

    /// <summary>Where the Ultra Culex shows up.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Pose? Boss { get; init; }

    /// <summary>Where the creatures come from while the charge arms.</summary>
    public List<NamedPose> WaveGates { get; init; } = [];

    /// <summary>The parts, a group at a time, and the Chosen that come for each group.</summary>
    public List<CrashDownPartGroup> PartGroups { get; init; } = [];

    /// <summary>The Chosen that come with the Ultra Culex.</summary>
    public List<NamedPose> BossWave { get; init; } = [];

    public CrashDownSettings Settings { get; init; } = new();
}

/// <summary>Parts that lie out together, and the Chosen sent when they do.</summary>
public sealed record CrashDownPartGroup
{
    public List<NamedPose> Parts { get; init; } = [];

    /// <summary>One Chosen at each spot.</summary>
    public List<NamedPose> Chosen { get; init; } = [];
}

/// <summary>A pose with a name, for objects that come several of a kind.</summary>
public sealed record NamedPose
{
    public required string Name { get; init; }

    public required Vector3 Position { get; init; }

    public Quaternion Orientation { get; init; } = Quaternion.Identity;

    /// <summary>The SDB monster spawned here, 0 for the default of the list.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public uint Monster { get; init; }
}

/// <summary>The tunable numbers of Crash Down.</summary>
public sealed record CrashDownSettings
{
    /// <summary>From planting the charge to the blast.</summary>
    public uint DefendSeconds { get; init; } = 267;

    /// <summary>"Darkslip Arrival Time", the time for the parts and the Ultra Culex.</summary>
    public uint DarkslipSeconds { get; init; } = 600;

    /// <summary>"Dropship Leaves in", the time to get on board at the end.</summary>
    public uint LeaveSeconds { get; init; } = 120;

    /// <summary>Time between two waves while the charge arms.</summary>
    public uint WaveSeconds { get; init; } = 20;

    /// <summary>Creatures per wave for one player.</summary>
    public uint WaveSize { get; init; } = 2;

    /// <summary>Wave creatures alive at once for one player.</summary>
    public uint MaxAlive { get; init; } = 6;

    /// <summary>More wave creatures alive at once for each player after the first.</summary>
    public uint ExtraAlivePerPlayer { get; init; } = 3;

    /// <summary>More health for every enemy for each player after the first, 0.5 = +50 %.</summary>
    public float HealthPerExtraPlayer { get; init; } = 0.5f;
}
