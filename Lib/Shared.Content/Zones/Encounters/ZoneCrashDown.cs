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

    /// <summary>The wreck's vulnerable spots, there until the blast.</summary>
    public List<Vector3> VulnerableSpots { get; init; } = [];

    /// <summary>The area that holds the wreck's context flag until the takeoff.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Vector3? WreckFlag { get; init; }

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

    /// <summary>Where a player who got into the dropship stands and watches it take off.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Pose? Viewpoint { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Pose? Oilspill { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Pose? Rivers { get; init; }

    /// <summary>Where the Ultra Culex shows up.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Pose? Boss { get; init; }

    /// <summary>The packs of Swamp Hissers that come out during the flight in.</summary>
    public List<Vector3> HisserPacks { get; init; } = [];

    /// <summary>Where the creatures come from while the charge arms.</summary>
    public List<NamedPose> WaveGates { get; init; } = [];

    /// <summary>Where the map is pinged as a wave comes, the spot closest to its gate.</summary>
    public List<Vector3> WavePings { get; init; } = [];

    /// <summary>
    ///     The sites the parts lie out at, a group at a time, and the Chosen that come for each group. A run uses some of
    ///     them in random order.
    /// </summary>
    public List<CrashDownPartGroup> PartGroups { get; init; } = [];

    /// <summary>Where the delivered parts lie next to Oilspill, in delivery order.</summary>
    public List<Pose> DeliveredParts { get; init; } = [];

    public CrashDownMonsters Monsters { get; init; } = new();

    public CrashDownSettings Settings { get; init; } = new();
}

/// <summary>Parts that lie out together, and the Chosen sent when they do.</summary>
public sealed record CrashDownPartGroup
{
    public List<NamedPose> Parts { get; init; } = [];

    /// <summary>One Chosen at each spot.</summary>
    public List<NamedPose> Chosen { get; init; } = [];

    /// <summary>Where the map is pinged when the group lies out.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Vector3? Ping { get; init; }

    /// <summary>
    ///     The Chosen that come with the Ultra Culex when this group was the last. The replays have them at the last
    ///     group's site, only the 1.6 one at the east site is decoded, the others take the group's own spots.
    /// </summary>
    public List<NamedPose> BossWave { get; init; } = [];
}

/// <summary>The SDB monsters of Crash Down.</summary>
public sealed record CrashDownMonsters
{
    /// <summary>A wave creature is one of these at random, a monster that's in twice comes twice as often.</summary>
    public List<uint> Wave { get; init; } = [2384, 2384, 2384, 2384, 2385];

    public uint Hisser { get; init; } = 2255;

    /// <summary>The Chosen of a part group or the boss wave without a monster of its own.</summary>
    public uint Chosen { get; init; } = 1196;

    public uint Boss { get; init; } = 2840;

    public uint Oilspill { get; init; } = 1059;

    public uint Rivers { get; init; } = 1221;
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

    /// <summary>
    ///     How often the waves are topped up while the charge arms. In the solo 1.6 replay a creature replaced each kill
    ///     within 1 to 5 s.
    /// </summary>
    public uint WaveSeconds { get; init; } = 4;

    /// <summary>Creatures a top-up brings at most, for one player.</summary>
    public uint WaveSize { get; init; } = 1;

    /// <summary>Wave creatures alive at once for one player, never more than 4 in the solo 1.6 replay.</summary>
    public uint MaxAlive { get; init; } = 4;

    /// <summary>More wave creatures alive at once for each player after the first, the 5 player replays had 9 to 16.</summary>
    public uint ExtraAlivePerPlayer { get; init; } = 2;

    /// <summary>How long the waves keep coming from one gate, the solo 1.6 replay kept a direction for about 45 s.</summary>
    public uint GateSeconds { get; init; } = 45;

    /// <summary>More health for every enemy for each player after the first, 0.5 = +50 %.</summary>
    public float HealthPerExtraPlayer { get; init; } = 0.5f;

    /// <summary>The level of every NPC whatever the players' level, every NPC of the replays is level 10 with scaling level 1.</summary>
    public byte EnemyLevel { get; init; } = 10;

    public uint EnemyScalingLevel { get; init; } = 1;

    public uint HissersPerPack { get; init; } = 4;

    /// <summary>Part sites a run uses, every replay has 2 of the 3 in random order. 0 uses them all.</summary>
    public uint PartGroupsPerRun { get; init; } = 2;

    /// <summary>The replay's, the SDB's standard health doesn't scale to it.</summary>
    public int WreckHealth { get; init; } = 9350;

    public int VulnerableSpotHealth { get; init; } = 5687;

    /// <summary>One in this many of a wave creature's targets is a vulnerable spot, the others the wreck. About one in four in the replay.</summary>
    public uint VulnerableSpotOdds { get; init; } = 4;
}
