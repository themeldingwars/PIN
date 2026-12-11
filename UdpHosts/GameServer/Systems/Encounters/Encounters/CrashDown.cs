using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using AeroMessages.Common;
using AeroMessages.GSS;
using AeroMessages.GSS.AreaVisualData;
using ForceShieldData = AeroMessages.GSS.AreaVisualData.View.ForceShieldData;
using ContextFlag = AeroMessages.GSS.AreaVisualData.View.ContextFlag;
using AeroMessages.GSS.Character.Controller;
using AeroMessages.GSS.Character;
using AeroMessages.GSS.Character.Event;
using AeroMessages.GSS.Generic;
using EncounterViews;
using GameServer.Entities;
using GameServer.Entities.AreaVisualData;
using GameServer.Entities.Carryable;
using GameServer.Entities.Character;
using GameServer.Entities.Deployable;
using GameServer.Entities.Vehicle;
using GameServer.Enums;
using GameServer.Extensions;
using GameServer.Protocol;
using GameServer.Systems.Ai;
using GameServer.Systems.Dialog;
using Shared.Content.Zones;
using Shared.Content.Zones.Encounters;
using TimerState = AeroMessages.GSS.Timer.TimerState;

namespace GameServer.Systems.Encounters.Encounters;

/// <summary>
///     Campaign chapter 1, Crash Down (zone 1003, Harvester Island), as the 1.6 server ran it: Slingshot flies the
///     squad in, they take explosives from a cache, blow the door of Oilspill's wreck, hold off the Melded while the
///     charge arms, bring Oilspill four harvester parts, beat the Ultra Culex and leave on the repaired dropship.
///     Positions are in the crash-down entry of zones/1003/encounters.json, the timeline and the HUD follow the
///     replay 2016-01-29_071644_Gnubee10_replay119 (build 1934). What the replays don't show is marked as such.
/// </summary>
public class CrashDown : BaseEncounter, IInteractionHandler
{
    public const uint ZoneId = 1003;

    private const ushort SlingshotShip = 91;        // Accord Armored Dropship
    private const ushort OilspillShip = 87;         // Oilspill's Dropship as a vehicle
    private const uint CacheType = 1811;            // _Interaction Point, "Pick Up Explosives"
    private const uint DoorType = 1810;             // _Interaction Point, "Plant Explosives Here"
    private const uint ExplosiveType = 1586;        // _Explosive, on the cache and then on the door
    private const uint PartType = 141;              // Harvester Part, carryable
    private const uint DeliveredPartType = 1593;    // _Harvester Part, lying next to Oilspill once delivered

    // Where the four delivered parts lay in the drop zone in the 1.6 replay, in delivery order
    private static readonly (Vector3 At, Quaternion Turn)[] DeliveredSpots =
    [
        (new(-14.41452f, -80.0948f, 88.26568f), new(-0.010060887f, -0.006775627f, -0.67789894f, 0.73505503f)),
        (new(-14.69568f, -79.48737f, 88.27111f), new(-0.010911249f, -0.021647267f, -0.23155434f, 0.9725199f)),
        (new(-14.93826f, -80.44097f, 88.31941f), new(-0.028969087f, -0.009765346f, -0.8477775f, 0.52947026f)),
        (new(-13.93459f, -80.77287f, 88.25207f), new(0.05086997f, 0.02037336f, 0.9320105f, 0.35826483f)),
    ];
    private const uint OilspillMonster = 1059;
    private const uint RiversMonster = 1221;
    private const uint BossMonster = 2840;          // Melding Ultra Culex
    private const uint ChosenMonster = 1196;        // Chosen Fiend

    // Melding Carcass and Melding Culex, about four to one in the replay
    private static readonly uint[] WaveMonsters = [2384, 2384, 2384, 2384, 2385];

    // Every NPC of the replays is level 10 with scaling level 1, whatever the players' level
    private const byte EnemyLevel = 10;
    private const uint EnemyScalingLevel = 1;

    // Particle effects of the replay: the door to blow open, and the spot to bring the parts to
    private const uint PfxPlantHere = 246241;
    private const uint PfxDropZone = 246507;

    private const ushort MissionId = 495;           // clientmissions::Mission, the campaign chapter

    private const uint ArcName = 211629;            // Accord Mission: Crash Down
    private const uint TextWaitLand = 735719;       // Wait to Land
    private const uint TextLocate = 218244;         // Locate the Distress Signal
    private const uint TextDistress = 926250;       // Distress Signal
    private const uint TextPickUp = 346590;         // Pick up Explosive from Cache
    private const uint TextPlant = 217325;          // Plant Explosives on the Dropship
    private const uint TextDefend = 748403;         // Defend Oilspill's Dropship
    private const uint TextMeet = 212547;           // Meet Oilspill
    private const uint TextPartsCollected = 748406; // Repair Parts Collected
    private const uint TextDarkslip = 748405;       // Darkslip Arrival Time
    private const uint TextFetchPart = 748407;      // Pick up Part from Harvester
    private const uint TextTakePart = 748408;       // Take Part to Oilspill's Location
    private const uint TextBoss = 748410;           // Defeat the Melded Ultra Culex
    private const uint TextEscape = 748412;         // Escape into Oilspill's Dropship
    private const uint LabelDefend = 210670;        // Defend the Dropship
    private const uint LabelTimeRemaining = 180519;
    private const uint LabelLeaves = 210671;        // Dropship Leaves in:
    private const uint NotifyCheckpoint = 218663;   // Respawn: Checkpoint

    private const uint LineFlight = 20168;          // Slingshot: Melding transit complete...
    private const uint LineApproach = 20174;        // Slingshot: putting her down on the roof, 5 seconds until touchdown
    private const uint LineTouchdown = 20176;       // Slingshot: Touchdown, go, go, go!
    private const uint LineSignal = 20178;          // Aero: the signal comes from the crashed dropship
    private const uint LineJammed = 20180;          // Rivers: get us out! Oilspill: the door's jammed. Aero: mining crates
    private const uint LineTryCharges = 20079;      // Aero: try them on the dropship door
    private const uint LineCharges = 20184;         // Aero: 4 minutes safety delay, creatures converging
    private const uint LineSlingshotLeaves = 20187; // Slingshot: too hot over here... Oilspill: you little snake!
    private const uint LinePraise = 20219;          // Rivers: you tore those bugs up!
    private const uint LineWave = 20223;            // Aero: another wave moving in
    private const uint LineAlmost = 20196;          // Aero: almost there...
    private const uint LineFreed = 20197;           // Rivers: about time! ... Aero: Darkslip inbound, 10 minutes
    private const uint LineFirstPart = 20216;       // Oilspill: exactly what I needed
    private const uint LineAnotherPart = 20213;     // Oilspill: keep it up, I need another one
    private const uint LineStripped = 20797;        // Oilspill: we've stripped that harvester
    private const uint LineLastPart = 20217;        // Oilspill: we just need one last part
    private const uint LineRepaired = 38378;        // Oilspill: let's get this ship running. Aero: what the hell is that?
    private const uint LineBoard = 20234;           // Oilspill: that should do it! Get on board!
    private const uint LinePunchIt = 20236;         // Aero: punch it, Oilspill!

    // Map markers, dbencounterdata::MapMarkerInfo. The replays don't keep personal markers: 519 and 74 carry the
    // names of what they mark, 449 for the rest is this server's choice.
    private const ushort MarkerOilspillShip = 74;
    private const ushort MarkerObjective = 449;
    private const uint PartSinCard = 334;           // OBJECTIVE_CARD titled Harvester Part, on every part until picked up in the 1.6 replay

    // The other OBJECTIVE_CARDs of the 1.6 replay: the cache until taken, the door until planted, the wreck while
    // defended and the boss while alive. The boss' card sets text 258159 into field 5 and toggles field 8.
    private const uint CacheSinCard = 352;
    private const uint DoorSinCard = 331;
    private const uint WreckSinCard = 320;
    private const uint BossSinCard = 602;
    private const uint BossCardText = 258159;

    // The 1.6 replay pings the map at one of three spots as a wave comes from that side, and once where each group
    // of parts lies
    private static readonly Vector3[] WavePings =
    [
        new(-36.85f, -123.33f, 93.39f),
        new(-15.23f, -54.67f, 83.34f),
        new(2.06f, -121.69f, 91.33f),
    ];

    // PlaySoundId of the replays, played with the dialog line of the same step and the second one a moment later.
    // Negative ids are raw audio events.
    private const long SoundStinger = -433400315;
    private const long SoundFlight = -3937286761;
    private const long SoundFreed = -1889593841;
    private const long SoundRepaired = -1100731831;
    private const long SoundRepairedSecond = -4248210615;
    private const long SoundBoss = -393129745;
    private const long SoundBossSecond = -87809504;
    private const long SoundBossDown = -1530705938;
    private const long SoundBossDownSecond = -1909897180;
    private const long SoundTakeoff = -3980828514;
    private const long SoundTakeoffSecond = -941938502;
    private const long SoundTakeoffThird = 10814;

    private static readonly Vector3[] PartPings =
    [
        new(-63.19f, -139.20f, 96.57f),
        new(32.81f, -139.98f, 96.34f),
    ];

    // The flight in took 73 s in the 1962 replay. The voice timings are from a 1.7 video.
    private const ulong FlightInMs = 73_000;
    private const ulong ApproachLeadMs = 23_000;
    private const ulong FlightStepMs = 10_400;      // replay samples of flight_out and the takeoff

    // Vehicle pose states of the replays: Slingshot's dropship parked and flying, Oilspill's wreck the whole time
    private const short StateParked = 4096;
    private const short StateFlying = 8192;
    private const short StateWrecked = 28672;

    // Two packs of four Swamp Hissers came out between the landing spot and the wreck during the flight in (1962 replay)
    private const uint HisserMonster = 2255;
    private const ulong HissersAtMs = 44_700;
    private const int HissersPerPack = 4;
    private static readonly Vector3[] HisserPacks = [new(44.5f, -67.5f, 93.1f), new(47.2f, -96.5f, 88.3f)];

    private const float SiteRadius = 15f;
    private const float DeliverRadius = 5f;
    private const float AttackRange = 12f;

    // The wreck and its nine "_Dropship Vulnerable Spot"s of the 1.6 replay, there until the blast. Their health is the
    // replay's, the SDB's standard health doesn't scale to either.
    private const uint SpotType = 1827;
    private const int WreckHealth = 9350;
    private const int SpotHealth = 5687;

    private static readonly Vector3[] SpotPositions =
    [
        new(-7.26171f, -91.71568f, 87.57849f),
        new(-1.44686f, -86.01841f, 84.52125f),
        new(1.38871f, -85.56211f, 84.64959f),
        new(-7.89197f, -82.96503f, 89.56649f),
        new(-2.00214f, -79.23151f, 83.61657f),
        new(-5.58528f, -73.33878f, 84.45896f),
        new(-7.21848f, -77.94891f, 88.50954f),
        new(-9.30829f, -77.79749f, 89.48341f),
        new(-6.75258f, -85.86763f, 88.75343f),
    ];

    // About one in four of the waves' first targets in the replay is a vulnerable spot, the rest the wreck
    private const int SpotTargetOdds = 4;

    private readonly ZoneCrashDown _content;
    private readonly Random _rng = new();
    private readonly EncounterHud<CrashDownArcView> _arc;
    private readonly EncounterHud<CrashDownPhaseOneTimerView> _phaseOneTimer;
    private readonly EncounterHud<CrashDownPhaseTwoTimerView> _phaseTwoTimer;
    private readonly EncounterHud<CrashDownOutroTimerView> _outroTimer;
    private readonly EncounterSchedule _steps = new();
    private readonly EncounterMarkers _markers;
    private readonly List<CharacterEntity> _bugs = [];
    private readonly List<CharacterEntity> _chosen = [];
    private readonly List<CharacterEntity> _hissers = [];
    private readonly List<DeployableEntity> _spots = [];
    private readonly List<(CarryableEntity Part, NamedPose Spot)> _parts = [];
    private readonly List<DeployableEntity> _delivered = [];

    private Phase _phase = Phase.Waiting;
    private ulong _now;
    private ulong _phaseStart;

    // The HUD timers show until then
    private ulong _phaseOneUntil;
    private ulong _phaseTwoUntil;
    private ulong _outroUntil;

    private EncounterDropship _slingshot;
    private ulong _flightStart;

    private DeployableEntity _wreck;
    private DeployableEntity _cache;
    private DeployableEntity _cacheProp;
    private DeployableEntity _door;
    private DeployableEntity _charge;
    private ulong _explosivesCarrier;
    private ulong _nextWave;
    private int _wave;
    private bool _praised;
    private bool _almostSaid;

    private EncounterDropship _ship;
    private CharacterEntity _oilspill;
    private CharacterEntity _rivers;
    private ulong _detonatedAt;
    private bool _met;

    private int _group;
    private int _deliveredCount;
    private bool _carrying;
    private ulong _darkslipAt;

    private CharacterEntity _boss;
    private ulong _leaveAt;

    private AreaVisualDataEntity _doorEffect;
    private AreaVisualDataEntity _dropZone;
    private AreaVisualDataEntity _shield;
    private AreaVisualDataEntity _flag;

    public CrashDown(IShard shard, ulong entityId, ZoneCrashDown content)
        : base(shard, entityId, [])
    {
        _content = content;
        _markers = new EncounterMarkers(this);
        HardMode = shard.InstanceOptions?.HardMode ?? false;
        _arc = new EncounterHud<CrashDownArcView>(shard, entityId);
        _phaseOneTimer = new EncounterHud<CrashDownPhaseOneTimerView>(shard, shard.GetNextGuid((byte)Controller.Encounter));
        _phaseTwoTimer = new EncounterHud<CrashDownPhaseTwoTimerView>(shard, shard.GetNextGuid((byte)Controller.Encounter));
        _outroTimer = new EncounterHud<CrashDownOutroTimerView>(shard, shard.GetNextGuid((byte)Controller.Encounter));
        _phaseOneTimer.Set(v => v.hudtimer_labelProp = LabelDefend);
        _phaseTwoTimer.Set(v => v.hudtimer_labelProp = LabelTimeRemaining);
        _outroTimer.Set(v => v.hudtimer_labelProp = LabelLeaves);
    }

    private enum Phase
    {
        Waiting,
        Flight,
        Locate,
        PickUp,
        Plant,
        Defend,
        Meet,
        Repair,
        Boss,
        Escape,
        Takeoff,
        Done,
    }

    private CrashDownSettings Settings => _content.Settings;

    private int PartsNeeded => _content.PartGroups.Sum(g => g.Parts.Count);

    private IEnumerable<INetworkPlayer> Players => Shard.Clients.Values.Where(p => p.CharacterEntity != null && p.CanReceiveGSS);

    private IEnumerable<CharacterEntity> Characters => Players.Select(p => p.CharacterEntity);

    private int Squad => Math.Max(1, Players.Count());

    // The replays are all normal runs, so nothing differs in hard mode yet
    public bool HardMode { get; }

    public override void OnUpdate(ulong currentTime)
    {
        _now = currentTime;
        _steps.Run(_now);
        _bugs.RemoveAll(npc => !npc.IsAlive || !Shard.Entities.ContainsKey(npc.EntityId));
        _chosen.RemoveAll(npc => !npc.IsAlive || !Shard.Entities.ContainsKey(npc.EntityId));
        _hissers.RemoveAll(npc => !npc.IsAlive || !Shard.Entities.ContainsKey(npc.EntityId));

        _slingshot?.DropRidersWhoLeft();
        if (_slingshot?.Tick(_now, StateFlying) == true)
        {
            _slingshot = null;
        }

        // Everyone left, the next squad starts from the flight in
        if (_phase != Phase.Waiting && !Players.Any())
        {
            Restart();
        }

        switch (_phase)
        {
            case Phase.Waiting:
                if (Players.Any(p => p.CharacterEntity.Alive))
                {
                    Begin();
                }

                break;
            case Phase.Flight:
                if (_slingshot == null || _now - _flightStart >= FlightInMs)
                {
                    Land();
                }
                else
                {
                    BoardLateArrivals();
                }

                break;
            case Phase.Locate:
                if (Players.Any(p => Vector3.Distance(p.CharacterEntity.Position, _content.Wreck?.Position ?? Vector3.Zero) <= SiteRadius))
                {
                    Say(LineJammed);
                    StartPickUp();
                }

                break;
            case Phase.Plant:
                KeepExplosives();
                break;
            case Phase.Defend:
                Defend();
                break;
            case Phase.Meet:
                Meet();
                break;
            case Phase.Repair:
                Repair();
                break;
            case Phase.Boss:
                if (_now >= _darkslipAt)
                {
                    Fail();
                }
                else if (_boss != null && (!_boss.IsAlive || !Shard.Entities.ContainsKey(_boss.EntityId)))
                {
                    _boss.Character_ObserverView.SinCardTypeProp = 0;
                    StartEscape();
                }

                break;
            case Phase.Escape:
                // The dead don't hold the ship, they don't board it at take-off either
                var players = Players.Where(p => p.CharacterEntity.Alive).ToList();
                if (_now >= _leaveAt || (players.Count > 0 && _ship != null && players.All(p => _ship.Vehicle.IsEntitySeated(p.CharacterEntity))))
                {
                    TakeOff();
                }

                break;
        }

        SyncHud();
    }

    /// <summary>
    /// Starts the mission over for the players in the instance.
    /// </summary>
    public string Restart()
    {
        Cleanup();
        _phase = Phase.Waiting;
        return "Crash Down starts over.";
    }

    public string Describe() => $"Crash Down{(HardMode ? " (hard)" : string.Empty)}: {_phase}, parts {_deliveredCount}/{PartsNeeded}, wave {_wave}, wreck {(_wreck?.MaxHealth > 0 ? 100f * _wreck.CurrentHealth / _wreck.MaxHealth : 0f):0} %, squad of {Squad}";

    /// <summary>
    /// Skips ahead to a step of the mission, to test it without playing everything before.
    /// </summary>
    public string JumpTo(string step)
    {
        string[] steps = ["defend", "meet", "repair", "boss", "escape"];
        var index = Array.IndexOf(steps, step);
        if (index < 0)
        {
            return $"Steps: {string.Join(", ", steps)}";
        }

        // The skipped stages' delayed steps (flight lines, hissers, Chosen of a part group) are dropped as it goes
        Restart();
        Begin();
        Land();
        StartPickUp();
        Plant();
        if (index >= 1)
        {
            Detonate();
        }

        if (index >= 2)
        {
            _met = true;
            StartRepair();
        }

        if (index >= 3)
        {
            foreach (var (part, _) in _parts.ToList())
            {
                Shard.EntityMan.Remove(part);
            }

            _parts.Clear();
            _deliveredCount = PartsNeeded;
            StartBoss();
        }

        if (index >= 4)
        {
            StartEscape();
        }

        return $"Crash Down jumped to {step}.";
    }

    /// <summary>
    /// The cache gives the player the explosives, the door takes them. Both are interaction points of 2.5 s.
    /// </summary>
    public void OnInteraction(BaseEntity actingEntity, BaseEntity target)
    {
        if (actingEntity is not CharacterEntity { IsPlayerControlled: true } player)
        {
            return;
        }

        if (_phase == Phase.PickUp && target == _cache)
        {
            TakeExplosives(player);
        }
        else if (_phase == Phase.Plant && target == _door && player.EntityId == _explosivesCarrier)
        {
            Plant();
        }
    }

    private void Begin()
    {
        SetPhase(Phase.Flight);
        _shield = SpawnShields();
        _flag = SpawnFlag();
        SpawnWreck();
        _cache = SpawnDeployable(CacheType, _content.Explosives);
        _cacheProp = SpawnDeployable(ExplosiveType, _content.ExplosivesProp);
        WatchInteraction(_cache);

        _arc.Set(v =>
        {
            v.arc_nameProp = ArcName;
            v.activity_stringProp = TextWaitLand;
            v.activity_visibleProp = 1;
        });

        Board();
        Later(HissersAtMs, SpawnHissers);
        Say(LineFlight, 2_000);
        Sound(SoundStinger, 2_000);
        Sound(SoundFlight, 2_500);
        Say(LineApproach, FlightInMs - ApproachLeadMs);
        Say(LineTouchdown, FlightInMs - 500);
        Shard.Logger.Information("Crash Down starts in instance {Instance}", Shard.InstanceId);
    }

    // Everyone in the passenger seats of Slingshot's dropship at the start of its flight in
    private void Board()
    {
        var landing = _content.Landing?.Position ?? Vector3.Zero;
        List<Vector3> path = [.. _content.FlightIn.Select(p => p.Position), landing];
        _flightStart = _now;
        _slingshot = EncounterDropship.Spawn(Shard, SlingshotShip, path[0], _content.Landing?.Orientation ?? Quaternion.Identity, StateParked);
        if (_slingshot == null)
        {
            return;
        }

        _slingshot.Fly(path, _now, FlightInMs, false);
        BoardLateArrivals();
    }

    // Players still streaming the zone when the flight started get in once they're in the world
    private void BoardLateArrivals()
    {
        foreach (var player in Players.Where(p => p.CharacterEntity.Alive && !_slingshot.Carries(p.CharacterEntity)).ToList())
        {
            if (_slingshot.FreeSeats == 0)
            {
                break;
            }

            _slingshot.Board(player);
        }
    }

    private void Land()
    {
        if (_slingshot != null && _content.Landing != null)
        {
            // Parked, nobody gets back in, it flies off on its own later
            _slingshot.Vehicle.Encounter = new EncounterComponent { EncounterId = EntityId, Instance = this };
            _slingshot.Park(_content.Landing.Position, _content.Landing.Orientation, StateParked);
        }

        _slingshot?.Unload(Characters, EncounterPlacement.Walkable(Shard, _content.Landing?.Position ?? Vector3.Zero));
        SetPhase(Phase.Locate);
        _arc.Set(v => v.activity_stringProp = TextLocate);
        // A 1.7 video shows a yellow waypoint titled Distress Signal, marker 519 of that name has no waypoint
        _markers.Set((MarkerObjective, TextDistress, _content.Wreck?.Position ?? Vector3.Zero));
        Say(LineSignal, 3_000);
    }

    private void StartPickUp()
    {
        SetPhase(Phase.PickUp);
        _arc.Set(v =>
        {
            v.activity_visibleProp = 0;
            v.obj_1_appendProp = TextPickUp;
            v.obj_1_visibleProp = 1;
            v.obj_1_strikethruProp = 0;
        });
        _markers.Clear();
        SetSinCard(_cacheProp, CacheSinCard);
    }

    private void TakeExplosives(CharacterEntity player)
    {
        _explosivesCarrier = player.EntityId;
        Remove(ref _cache);
        Remove(ref _cacheProp);
        _door = SpawnDeployable(DoorType, _content.Door);
        WatchInteraction(_door);
        SetSinCard(_door, DoorSinCard);
        _doorEffect = SpawnEffect(PfxPlantHere, new Vector3(-10.96681f, -80.619f, 89.71448f), 45005, 21234, 15610, 15145);
        SetPhase(Phase.Plant);
        Say(LineTryCharges);
        _arc.Set(v =>
        {
            v.obj_2_appendProp = TextPlant;
            v.obj_2_visibleProp = 1;
            v.obj_1_strikethruProp = 1;
        });

        Later(3_000, () => _arc.Set(v =>
        {
            v.obj_1_visibleProp = 0;
            v.obj_1_strikethruProp = 0;
        }));
        _markers.Clear();
    }

    // Not in the replays: the carrier left or died before planting, the explosives go back to the cache
    private void KeepExplosives()
    {
        var carrier = Players.Select(p => p.CharacterEntity).FirstOrDefault(c => c.EntityId == _explosivesCarrier);
        if (carrier is { IsAlive: true })
        {
            return;
        }

        Remove(ref _door);
        Remove(ref _doorEffect);
        _cache = SpawnDeployable(CacheType, _content.Explosives);
        _cacheProp = SpawnDeployable(ExplosiveType, _content.ExplosivesProp);
        WatchInteraction(_cache);
        _explosivesCarrier = 0;
        _arc.Set(v => v.obj_2_visibleProp = 0);
        StartPickUp();
    }

    // The charge is planted and goes off after DefendSeconds, Slingshot leaves
    private void Plant()
    {
        Remove(ref _cache);
        Remove(ref _cacheProp);
        Remove(ref _door);
        Remove(ref _doorEffect);
        _explosivesCarrier = 0;
        _charge ??= SpawnDeployable(ExplosiveType, _content.Charge);
        StartDefence(8_000, 12_000);
        Say(LineCharges);
        Say(LineSlingshotLeaves);
        // The pick up line too, if it didn't fade out before the plant
        _arc.Set(v =>
        {
            v.obj_1_visibleProp = 0;
            v.obj_1_strikethruProp = 0;
            v.obj_2_strikethruProp = 1;
        });
        _markers.Set((MarkerOilspillShip, 0, _content.Wreck?.Position ?? Vector3.Zero));
    }

    // The countdown to the blast, from the plant or again after the wreck was lost. The HUD shows the wreck's health
    // and the countdown after the given delays.
    private void StartDefence(ulong healthBarMs, ulong countdownMs)
    {
        SetPhase(Phase.Defend);
        _wave = 0;
        _praised = false;
        _almostSaid = false;
        _nextWave = _now + 20_000;

        var detonation = _now + (Settings.DefendSeconds * 1000UL);
        Later(healthBarMs, () => _arc.Set(v =>
        {
            v.healthbar_1Prop = HealthBar(_wreck);
            v.healthbar_1_visibleProp = 1;
        }));
        Later(countdownMs, () =>
        {
            _arc.Set(v =>
            {
                v.obj_2_visibleProp = 0;
                v.obj_2_strikethruProp = 0;
                v.activity_stringProp = TextDefend;
                v.activity_visibleProp = 1;
                v.objective_timerProp = CountDown(detonation);
                v.timer_visibleProp = 1;
            });
            _phaseOneTimer.Set(v => v.hudtimer_timerProp = CountDown(detonation));
            _phaseOneUntil = ulong.MaxValue;
            SetSinCard(_wreck, WreckSinCard);
        });

        // He was gone 25 to 35 s after planting in the replay
        if (_slingshot is { Leaving: false })
        {
            Later(20_000, FlyOut);
        }
    }

    private void Defend()
    {
        var defendMs = Settings.DefendSeconds * 1000UL;
        Waves();
        if (DamageWreck())
        {
            return;
        }

        if (!_almostSaid && _now - _phaseStart + 10_000 >= defendMs)
        {
            _almostSaid = true;
            Say(LineAlmost);
        }

        if (_now - _phaseStart >= defendMs)
        {
            Detonate();
        }
    }

    // The creatures come a few at a time from the wave gates and go for the wreck
    private void Waves()
    {
        if (!_praised && _wave > 1 && _bugs.Count == 0)
        {
            // This server's trigger, the replay has the line once while the charge arms
            _praised = true;
            Say(LinePraise);
        }

        if (_now < _nextWave || _content.WaveGates.Count == 0 || Settings.WaveSeconds == 0)
        {
            return;
        }

        _nextWave = _now + (Settings.WaveSeconds * 1000UL);
        var maxAlive = (int)(Settings.MaxAlive + (Settings.ExtraAlivePerPlayer * (Squad - 1)));
        var count = Math.Min((int)Settings.WaveSize * Squad, Math.Max(0, maxAlive - _bugs.Count));

        // With the most creatures alive no wave comes, and none is pinged or counted
        if (count == 0)
        {
            return;
        }

        if (_wave > 0 && _bugs.Count == 0)
        {
            Say(LineWave);
        }

        _wave++;
        var gate = _content.WaveGates[_rng.Next(_content.WaveGates.Count)];
        Ping(WavePings.MinBy(p => Vector3.DistanceSquared(p, gate.Position)));
        for (var i = 0; i < count; i++)
        {
            var monster = gate.Monster != 0 ? gate.Monster : WaveMonsters[_rng.Next(WaveMonsters.Length)];
            var radius = BodySize.ForMonster(monster).Radius;
            var goal = ApproachPoint(gate.Position, radius);
            var npc = SpawnEnemy(monster, SpawnSpot(gate.Position, 0f, 4f, (float)(_rng.NextDouble() * Math.PI * 2), radius, goal), EnemyLevel);
            if (npc == null)
            {
                continue;
            }

            _bugs.Add(npc);
            Shard.AI.MoveTo(npc, goal);
            Shard.AI.Attack(npc, PickTarget(), goal);
        }
    }

    // The creatures' own hits wear the wreck down. Not in the replays: at nothing the defence starts over from a
    // patched up hull.
    private bool DamageWreck()
    {
        _spots.RemoveAll(spot => !CombatTarget.IsAlive(spot));
        foreach (var npc in _bugs.Where(npc => CombatTarget.Find(Shard, npc.NpcMovement?.ObjectiveTargetId ?? 0) == null))
        {
            Shard.AI.Attack(npc, PickTarget());
        }

        // Without a wreck in the content there is nothing to lose
        if (_wreck == null || CombatTarget.IsAlive(_wreck))
        {
            return false;
        }

        foreach (var npc in _bugs.ToList())
        {
            Shard.EntityMan.Remove(npc);
        }

        _bugs.Clear();
        _steps.Clear();
        Remove(ref _wreck);
        RemoveSpots();
        SpawnWreck();
        StartDefence(0, 0);
        return true;
    }

    // The charge goes off: the wreck becomes Oilspill's dropship as a vehicle, Oilspill and Rivers are out
    private void Detonate()
    {
        _steps.Clear();
        SetPhase(Phase.Meet);
        _detonatedAt = _now;
        _met = false;
        foreach (var npc in _bugs.ToList())
        {
            Shard.EntityMan.Remove(npc);
        }

        _bugs.Clear();
        Remove(ref _charge);
        Remove(ref _wreck);
        RemoveSpots();
        if (_slingshot is { Leaving: false })
        {
            FlyOut();
        }

        _ship = EncounterDropship.Spawn(Shard, OilspillShip, _content.Ship?.Position ?? Vector3.Zero, _content.Ship?.Orientation ?? Quaternion.Identity, StateWrecked);
        if (_ship != null)
        {
            // Not boardable before the escape, a vehicle without the interaction event isn't interactable
            _ship.Vehicle.Encounter = new EncounterComponent { EncounterId = EntityId, Instance = this };
        }

        _shield?.SetForceShield(DoorShieldSlot, DoorShield);

        _oilspill = SpawnCrew(OilspillMonster, _content.Oilspill);
        _rivers = SpawnCrew(RiversMonster, _content.Rivers);
        Say(LineFreed);
        Sound(SoundStinger);
        Sound(SoundFreed, 400);

        _phaseOneTimer.Set(v => v.hudtimer_timerProp = null);
        _phaseOneUntil = Math.Min(_phaseOneUntil, _now + 2_000);
        _arc.Set(v =>
        {
            v.objective_timerProp = null;
            v.activity_visibleProp = 0;
            v.obj_1_appendProp = TextMeet;
            v.obj_1_visibleProp = 1;
            v.obj_2_visibleProp = 0;
            v.obj_2_strikethruProp = 0;
            v.healthbar_1_visibleProp = 0;
            v.timer_visibleProp = 0;
        });
        _markers.Set((MarkerObjective, TextMeet, _oilspill?.Position ?? _content.Oilspill?.Position ?? Vector3.Zero));
    }

    // Met once someone is next to Oilspill. The parts come once his lines got to them, 46 s after the blast in the
    // replay.
    private void Meet()
    {
        var at = _oilspill?.Position ?? _content.Oilspill?.Position ?? Vector3.Zero;
        if (!_met && Players.Any(p => Vector3.Distance(p.CharacterEntity.Position, at) <= DeliverRadius))
        {
            _met = true;
            _arc.Set(v => v.obj_1_strikethruProp = 1);
            // The repair can start before these are due, it sets the objectives itself then
            Later(5_000, () => _arc.Set(v =>
            {
                v.obj_2_counterProp = 0;
                v.obj_2_goalProp = (short)PartsNeeded;
                v.obj_2_appendProp = TextPartsCollected;
                v.obj_2_visibleProp = 1;
            }));
            Later(8_000, () => _arc.Set(v =>
            {
                v.obj_1_visibleProp = 0;
                v.obj_1_strikethruProp = 0;
            }));
        }

        if (_met && _now - _detonatedAt >= 46_000)
        {
            StartRepair();
        }
    }

    private void StartRepair()
    {
        SetPhase(Phase.Repair);
        _darkslipAt = _now + (Settings.DarkslipSeconds * 1000UL);
        _group = -1;
        _deliveredCount = 0;
        _carrying = false;
        Notify(NotifyCheckpoint);
        _dropZone ??= SpawnEffect(PfxDropZone, new Vector3(-14.15f, -80.17297f, 88.09f), 1346, 34542, 51617, 26710);
        _phaseTwoTimer.Set(v => v.hudtimer_timerProp = CountDown(_darkslipAt));
        _phaseTwoUntil = ulong.MaxValue;
        var darkslipAt = _darkslipAt;
        _arc.Set(v =>
        {
            v.obj_2_counterProp = 0;
            v.obj_2_goalProp = (short)PartsNeeded;
            v.obj_2_appendProp = TextPartsCollected;
            v.obj_2_visibleProp = 1;
            v.activity_stringProp = TextDarkslip;
            v.activity_visibleProp = 1;
            v.obj_1_appendProp = TextFetchPart;
            v.obj_1_visibleProp = 1;
            v.obj_1_strikethruProp = 0;
            v.objective_timerProp = CountDown(darkslipAt);
            v.timer_visibleProp = 1;
        });
        NextPartGroup();
    }

    private void NextPartGroup()
    {
        _group++;
        if (_group >= _content.PartGroups.Count)
        {
            return;
        }

        var group = _content.PartGroups[_group];
        foreach (var spot in group.Parts)
        {
            SpawnPart(spot);
        }

        if (_group < PartPings.Length)
        {
            Ping(PartPings[_group]);
        }

        Later(8_000, () =>
        {
            foreach (var spot in group.Chosen)
            {
                SpawnChosen(spot.Monster != 0 ? spot.Monster : ChosenMonster, spot.Position);
            }
        });
        UpdatePartMarkers();
    }

    private void SpawnPart(NamedPose spot)
    {
        if (Shard.EntityMan.SpawnCarryable(PartType, spot.Position) is { } part)
        {
            _parts.Add((part, spot));
        }
    }

    private void Repair()
    {
        if (_now >= _darkslipAt)
        {
            Fail();
            return;
        }

        // A part that vanished other than by delivery comes back at its spot
        foreach (var lost in _parts.Where(p => !Shard.Entities.ContainsKey(p.Part.EntityId)).ToList())
        {
            _parts.Remove(lost);
            SpawnPart(lost.Spot);
        }

        var carrying = Players.Any(p => Shard.Carryables.CarriedBy(p.CharacterEntity)?.Type == PartType);
        if (carrying != _carrying)
        {
            _carrying = carrying;
            if (carrying)
            {
                _arc.Set(v =>
                {
                    v.obj_3_counterProp = 0;
                    v.obj_3_goalProp = -1;
                    v.obj_3_appendProp = TextTakePart;
                    v.obj_3_visibleProp = 1;
                    v.obj_1_strikethruProp = 1;
                });
                Later(3_000, () => _arc.Set(v =>
                {
                    v.obj_1_visibleProp = 0;
                    v.obj_1_strikethruProp = 0;
                }), acrossStages: true);
            }
        }

        // Each tick, a second carrier or a dropped part changes the cards without changing whether anyone carries
        UpdatePartMarkers();
        Deliveries();
    }

    private void Deliveries()
    {
        var at = _oilspill?.Position ?? _content.Oilspill?.Position ?? Vector3.Zero;
        foreach (var player in Players.ToList())
        {
            var character = player.CharacterEntity;
            var carried = Shard.Carryables.CarriedBy(character);
            if (carried?.Type != PartType || Vector3.Distance(character.Position, at) > DeliverRadius)
            {
                continue;
            }

            Shard.Carryables.Drop(character);
            _parts.RemoveAll(p => p.Part == carried);
            Shard.EntityMan.Remove(carried);
            var spot = DeliveredSpots[_deliveredCount % DeliveredSpots.Length];
            if (SpawnDeployable(DeliveredPartType, spot.At, spot.Turn) is { } lying)
            {
                _delivered.Add(lying);
            }

            _deliveredCount++;
            var groupDone = _parts.Count == 0;
            var count = (short)_deliveredCount;
            if (_deliveredCount >= PartsNeeded)
            {
                Say(LineRepaired);
                Sound(SoundRepaired);
                Sound(SoundRepairedSecond, 400);
            }
            else if (_deliveredCount == PartsNeeded - 1)
            {
                Say(LineLastPart);
            }
            else if (groupDone)
            {
                Say(LineAnotherPart);
                Say(LineStripped);
            }
            else
            {
                Say(LineFirstPart);
            }

            _arc.Set(v =>
            {
                v.obj_1_visibleProp = (ushort)(count >= PartsNeeded ? 0 : 1);
                v.obj_2_counterProp = count;
                v.obj_3_strikethruProp = 1;
            });
            Later(3_000, () => _arc.Set(v =>
            {
                v.obj_3_visibleProp = 0;
                v.obj_3_strikethruProp = 0;
            }), acrossStages: true);

            if (_deliveredCount >= PartsNeeded)
            {
                StartBoss();
                return;
            }

            if (groupDone)
            {
                NextPartGroup();
            }

            _carrying = Players.Any(p => Shard.Carryables.CarriedBy(p.CharacterEntity)?.Type == PartType);
            UpdatePartMarkers();
        }
    }

    // The ship runs again and the Ultra Culex comes out of the swamp, with a last Chosen squad
    private void StartBoss()
    {
        SetPhase(Phase.Boss);
        _markers.Clear();
        Remove(ref _dropZone);
        Later(2_000, () => _arc.Set(v => v.obj_2_strikethruProp = 1));
        Later(5_000, () => _arc.Set(v =>
        {
            v.obj_2_visibleProp = 0;
            v.obj_2_strikethruProp = 0;
        }));
        Later(11_000, () =>
        {
            foreach (var spot in _content.BossWave)
            {
                SpawnChosen(spot.Monster != 0 ? spot.Monster : ChosenMonster, spot.Position);
            }
        });
        Later(15_000, SpawnBoss);
    }

    private void SpawnBoss()
    {
        var at = _content.Boss?.Position ?? _ship?.Vehicle.Position ?? Vector3.Zero;
        var target = _ship?.Vehicle.Position ?? at;
        _boss = SpawnEnemy(BossMonster, at, EnemyLevel);
        if (_boss == null)
        {
            // Nothing to fight, the escape starts right away
            StartEscape();
            return;
        }

        Shard.AI.MoveTo(_boss, ApproachPoint(at, BodySize.ForMonster(BossMonster).Radius, target));
        Sound(SoundBoss);
        Sound(SoundBossSecond, 300);
        var boss = _boss;
        Later(2_000, () =>
        {
            _arc.Set(v =>
            {
                v.obj_1_appendProp = TextBoss;
                v.obj_1_visibleProp = 1;
                v.healthbar_1Prop = HealthBar(boss);
                v.healthbar_1_visibleProp = 1;
            });
            if (boss.IsAlive)
            {
                boss.Character_ObserverView.SinCardFields_5Prop = new SinCardFieldData { Type = SinCardFieldData.SincardFieldDataType.LocalizationId, LocalizationId = BossCardText };
                boss.Character_ObserverView.SinCardFields_8Prop = new SinCardFieldData { Type = SinCardFieldData.SincardFieldDataType.BoolToggle };
                boss.Character_ObserverView.SinCardTypeProp = BossSinCard;
            }
        });
    }

    private void StartEscape()
    {
        _steps.Clear();
        SetPhase(Phase.Escape);
        _leaveAt = _now + (Settings.LeaveSeconds * 1000UL);
        Say(LineBoard);
        Sound(SoundBossDown);
        Sound(SoundBossDownSecond, 400);
        _ship?.Vehicle.Encounter?.StartHandling(EncounterComponent.Event.Interaction);
        _shield?.ClearForceShield(DoorShieldSlot);
        _outroTimer.Set(v => v.hudtimer_timerProp = CountDown(_leaveAt));
        _outroUntil = ulong.MaxValue;
        _phaseTwoTimer.Set(v => v.hudtimer_timerProp = null);
        _phaseTwoUntil = Math.Min(_phaseTwoUntil, _now + 2_000);
        _arc.Set(v =>
        {
            v.activity_visibleProp = 0;
            v.healthbar_1_visibleProp = 0;
            v.objective_timerProp = null;
            v.timer_visibleProp = 0;
            v.obj_1_strikethruProp = 1;
        });
        var leaveAt = _leaveAt;
        Later(1_200, () => _arc.Set(v =>
        {
            v.activity_stringProp = TextEscape;
            v.activity_visibleProp = 1;
            v.objective_timerProp = CountDown(leaveAt);
            v.timer_visibleProp = 1;
        }));
        Later(3_000, () => _arc.Set(v =>
        {
            v.obj_1_visibleProp = 0;
            v.obj_1_strikethruProp = 0;
        }));
        _markers.Set((MarkerOilspillShip, 0, _ship?.Vehicle.Position ?? _content.Ship?.Position ?? Vector3.Zero));
    }

    // Everyone on board, or the time is up: a fresh dropship takes off with the squad and the mission is over. When
    // the time runs out, those who didn't board come along too, the replay doesn't show that case.
    private void TakeOff()
    {
        _steps.Clear();
        SetPhase(Phase.Takeoff);
        Say(LinePunchIt);
        _flag?.SetContextFlag(0, new ContextFlag { Id = WreckFlag, Value = 0 });
        Sound(SoundTakeoff);
        Sound(SoundTakeoffSecond, 600);
        Sound(SoundTakeoffThird, 5_200);
        _markers.Clear();
        _outroTimer.Set(v => v.hudtimer_timerProp = null);

        var players = Players.ToList();
        RemoveShip(ref _ship);
        Remove(ref _oilspill);
        Remove(ref _rivers);
        RemoveShip(ref _slingshot);

        var takeoff = _content.Takeoff?.Position ?? Vector3.Zero;
        _slingshot = EncounterDropship.Spawn(Shard, OilspillShip, takeoff, _content.Takeoff?.Orientation ?? Quaternion.Identity, StateParked);
        if (_slingshot != null)
        {
            // The dead stay down, they go back to the open world with everyone else
            foreach (var player in players.Where(p => p.CharacterEntity.Alive))
            {
                if (_slingshot.FreeSeats == 0)
                {
                    break;
                }

                _slingshot.Board(player);
            }

            _slingshot.Fly([takeoff, _content.Exit?.Position ?? takeoff + new Vector3(0, 0, 60f)], _now, FlightStepMs, false);
        }

        Later(FlightStepMs + 500, () =>
        {
            _outroUntil = 0;
            _phase = Phase.Done;
            SendObjectives();
            _slingshot?.Unload(Characters, null);
            foreach (var player in Players.ToList())
            {
                InstanceTransfer.TryReturnToOpenWorld(player);
            }
        });
    }

    // Not in the replays: the Darkslip arrived before the Ultra Culex was down. The mission ends without the reward
    // and everyone goes back to the open world.
    private void Fail()
    {
        _steps.Clear();
        _markers.Clear();
        SetPhase(Phase.Takeoff);
        _phaseTwoTimer.Set(v => v.hudtimer_timerProp = null);
        _arc.Set(v =>
        {
            v.objective_timerProp = null;
            v.timer_visibleProp = 0;
            v.healthbar_1_visibleProp = 0;
        });
        Later(5_000, () =>
        {
            _phaseTwoUntil = 0;
            _phase = Phase.Done;
            foreach (var player in Players.ToList())
            {
                InstanceTransfer.TryReturnToOpenWorld(player);
            }
        });
        Shard.Logger.Information("Crash Down failed in instance {Instance}, the Darkslip arrived", Shard.InstanceId);
    }

    // Campaign mission 495: "Travel to Harvester Island and Rescue Oilspill" done, "Return to New Eden" next
    private void SendObjectives()
    {
        var done = new MissionObjectiveUpdated { MissionId = MissionId, ObjectiveIdx = 1, TextObjectiveTitle = "Travel to Harvester Island and Rescue Oilspill", TextObjectiveProgress = "Travel to Harvester Island and Rescue Oilspill", Status = 2, ProgressPct = -1 };
        var next = new MissionObjectiveUpdated { MissionId = MissionId, ObjectiveIdx = 2, TextObjectiveTitle = "Return to New Eden", TextObjectiveProgress = "Return to New Eden", Status = 1, ProgressPct = -1 };
        foreach (var player in Players)
        {
            player.NetChannels[ChannelType.ReliableGss].SendMessage(done, Shard.InstanceId);
            player.NetChannels[ChannelType.ReliableGss].SendMessage(next, Shard.InstanceId);
        }

        Shard.Logger.Information("Crash Down done in instance {Instance}", Shard.InstanceId);
    }

    private void Cleanup()
    {
        _steps.Clear();
        _markers.Clear();
        RemoveShip(ref _slingshot);
        RemoveShip(ref _ship);
        foreach (var entity in _bugs.Concat(_chosen).Concat(_hissers).Cast<IEntity>()
                     .Concat(_parts.Select(p => p.Part))
                     .Concat(_delivered)
                     .Concat(new IEntity[] { _boss, _oilspill, _rivers, _wreck, _cache, _cacheProp, _door, _charge, _doorEffect, _dropZone, _shield, _flag })
                     .Where(e => e != null && Shard.Entities.ContainsKey(e.EntityId))
                     .ToList())
        {
            Shard.EntityMan.Remove(entity);
        }

        _bugs.Clear();
        _chosen.Clear();
        _hissers.Clear();
        RemoveSpots();
        _parts.Clear();
        _delivered.Clear();
        _boss = _oilspill = _rivers = null;
        _wreck = _cache = _cacheProp = _door = _charge = null;
        _ship = _slingshot = null;
        _doorEffect = _dropZone = _shield = _flag = null;
        _explosivesCarrier = 0;
        _deliveredCount = 0;
        _wave = 0;
        _phaseOneTimer.Set(v => v.hudtimer_timerProp = null);
        _phaseTwoTimer.Set(v => v.hudtimer_timerProp = null);
        _outroTimer.Set(v => v.hudtimer_timerProp = null);
        _phaseOneUntil = _phaseTwoUntil = _outroUntil = 0;
        _arc.Close();
        _arc.Set(v =>
        {
            v.activity_visibleProp = 0;
            v.obj_1_visibleProp = 0;
            v.obj_2_visibleProp = 0;
            v.obj_3_visibleProp = 0;
            v.obj_1_strikethruProp = 0;
            v.obj_2_strikethruProp = 0;
            v.obj_3_strikethruProp = 0;
            v.healthbar_1_visibleProp = 0;
            v.objective_timerProp = null;
            v.timer_visibleProp = 0;
        });
    }

    private void SetPhase(Phase phase)
    {
        Shard.Logger.Information("Crash Down in instance {Instance}: {From} -> {To}", Shard.InstanceId, _phase, phase);
        _phase = phase;
        _phaseStart = _now;
        _steps.NextStage();
    }

    // The HUD goes to everyone in the instance while the mission runs
    private void SyncHud()
    {
        List<INetworkPlayer> players = _phase is Phase.Waiting or Phase.Done ? [] : Players.ToList();
        _arc.Sync(players);
        _phaseOneTimer.Sync(_now < _phaseOneUntil ? players : []);
        _phaseTwoTimer.Sync(_now < _phaseTwoUntil ? players : []);
        _outroTimer.Sync(_now < _outroUntil ? players : []);
        _markers.Sync(players);
    }

    private void UpdatePartMarkers()
    {
        foreach (var (part, _) in _parts)
        {
            var card = part.Carrier == null ? PartSinCard : 0u;
            if (part.CarryableObject_ObserverView.SinCardTypeProp != card)
            {
                part.CarryableObject_ObserverView.SinCardTypeProp = card;
            }
        }

        if (_carrying)
        {
            _markers.Set((MarkerOilspillShip, 0, _oilspill?.Position ?? _content.Oilspill?.Position ?? Vector3.Zero));
        }
        else
        {
            _markers.Clear();
        }
    }

    private void Later(ulong delayMs, Action action, bool acrossStages = false) => _steps.Later(delayMs, action, acrossStages);

    private void Say(uint dialogId, ulong delayMs = 0)
    {
        if (delayMs == 0)
        {
            DialogLines.PlayAll(Shard, Players, dialogId);
            return;
        }

        Later(delayMs, () => DialogLines.PlayAll(Shard, Players, dialogId));
    }

    private void Notify(uint textId)
    {
        var message = new DisplayUiNotification { LocalizedTextId = textId, Duration = 0, Arguments = [], Banner = 0 };
        foreach (var player in Players)
        {
            player.NetChannels[ChannelType.ReliableGss].SendMessage(message, Shard.InstanceId);
        }
    }

    private void Sound(long soundId, ulong delayMs = 0)
    {
        if (delayMs > 0)
        {
            Later(delayMs, () => Sound(soundId));
            return;
        }

        var message = new PlaySoundId { SoundId = soundId, SourceEntity = 0 };
        foreach (var player in Players)
        {
            player.NetChannels[ChannelType.ReliableGss].SendMessage(message, Shard.InstanceId);
        }
    }

    private void Ping(Vector3 at)
    {
        var message = new PingMap { Position = at, Type = PingMap.PingMapType.Normal };
        foreach (var player in Players)
        {
            player.NetChannels[ChannelType.ReliableGss].SendMessage(message, Shard.InstanceId);
        }
    }

    private static HudTimer CountDown(ulong endMs) => new() { State = TimerState.CountingDown, Micro = endMs * 1000 };

    private static HudEntityId? HealthBar(IEntity entity) => entity == null ? null : new HudEntityId { Backing = entity.AeroEntityId.Backing };

    // The values are the replay's, rotations quantised as the 1.6 server sent them. When the replay's effects ended
    // isn't recorded, they go with the step they belong to.
    private AreaVisualDataEntity SpawnEffect(uint pfx, Vector3 at, ushort x, ushort y, ushort z, ushort w)
    {
        var area = Shard.EntityMan.SpawnAreaVisualData(at, new ScopingComponent { Range = 300 });
        area.AddParticleEffect(new ParticleEffect
        {
            PfxEntityId = new EntityId { Backing = area.EntityId },
            PfxAssetId = pfx,
            Position = at,
            HaveUnk4 = 0,
            Rotation = new QuantisedQuaternion { X = new QuantisedFloat { Value = x }, Y = new QuantisedFloat { Value = y }, Z = new QuantisedFloat { Value = z }, W = new QuantisedFloat { Value = w } },
            Unk9 = 1,
            StartTime = 1,
            Scale = 1f,
            HaveScopeBubbleInfo = 0,
        });
        return area;
    }

    // The zone's shield entity of the 1.6 replay, raw values relative to its position. Slots 2 to 7 stand all the
    // time, 2 to 4 on the landing pad around (84, -63) and 5 to 7 around (-115, -62). Slot 8 closes Oilspill's
    // dropship from the blast until the Ultra Culex is down.
    private const uint DoorShieldSlot = 8;
    private static readonly ForceShieldData DoorShield = Shield([54699, 52364, 50208], [3711, 34779, 51365, 26646], [17408, 14114, 18272]);

    private static readonly (uint Slot, ForceShieldData Shield)[] ZoneShields =
    [
        (2, Shield([0, 0, 0], [0, 0, 58286, 20555], [18045, 14336, 16891])),
        (3, Shield([17496, 18554, 13910], [0, 0, 36293, 32577], [17347, 14388, 17201])),
        (4, Shield([18519, 51583, 12927], [0, 0, 36293, 32577], [17145, 13870, 17106])),
        (5, Shield([55806, 15389, 46171], [0, 0, 56119, 22987], [18189, 14354, 17452])),
        (6, Shield([55862, 18587, 45628], [0, 0, 32757, 33577], [17795, 14130, 17484])),
        (7, Shield([55859, 51619, 45111], [0, 0, 33054, 32766], [17461, 14460, 17630])),
    ];

    private static ForceShieldData Shield(ushort[] position, ushort[] orientation, ushort[] size) => new()
    {
        MaybeType = 1,
        Position = new HalfVector3 { X = new HalfFloat { Value = position[0] }, Y = new HalfFloat { Value = position[1] }, Z = new HalfFloat { Value = position[2] } },
        Orientation = new QuantisedQuaternion { X = new QuantisedFloat { Value = orientation[0] }, Y = new QuantisedFloat { Value = orientation[1] }, Z = new QuantisedFloat { Value = orientation[2] }, W = new QuantisedFloat { Value = orientation[3] } },
        Direction = new HalfVector3 { X = new HalfFloat { Value = size[0] }, Y = new HalfFloat { Value = size[1] }, Z = new HalfFloat { Value = size[2] } },
        Unk2 = 3,
        HostilityInfo = new HostilityInfoData { Flags = HostilityInfoData.HostilityFlags.Faction, FactionId = 1 },
    };

    // An area at the wreck in the 1.6 replay, context flag 3 set from the start until the takeoff. What the flag
    // switches on the client is unknown.
    private const ushort WreckFlag = 3;

    private void SpawnWreck()
    {
        _wreck = SpawnDeployable(_content.Wreck?.Type ?? 0, _content.Wreck?.Position, _content.Wreck?.Orientation);
        if (_wreck == null)
        {
            return;
        }

        _wreck.SetMaxHealth(WreckHealth);
        _wreck.SetCurrentHealth(WreckHealth);
        foreach (var at in SpotPositions)
        {
            if (SpawnDeployable(SpotType, at, Quaternion.Identity) is { } spot)
            {
                spot.SetMaxHealth(SpotHealth);
                spot.SetCurrentHealth(SpotHealth);
                _spots.Add(spot);
            }
        }
    }

    private void RemoveSpots()
    {
        foreach (var spot in _spots.Where(s => Shard.Entities.ContainsKey(s.EntityId)))
        {
            Shard.EntityMan.Remove(spot);
        }

        _spots.Clear();
    }

    private DeployableEntity PickTarget()
    {
        return _spots.Count > 0 && _rng.Next(SpotTargetOdds) == 0 ? _spots[_rng.Next(_spots.Count)] : _wreck;
    }

    private AreaVisualDataEntity SpawnFlag()
    {
        var area = Shard.EntityMan.SpawnAreaVisualData(new Vector3(-7.787785f, -83.07137f, 83.78970f), new ScopingComponent { Range = 300 });
        area.AddContextFlag(new ContextFlag { Id = WreckFlag, Value = 1 });
        return area;
    }

    private AreaVisualDataEntity SpawnShields()
    {
        var area = Shard.EntityMan.SpawnAreaVisualData(new Vector3(80.1912f, -62.86788f, 92.65064f), new ScopingComponent { Range = 300 });
        foreach (var (slot, shield) in ZoneShields)
        {
            area.SetForceShield(slot, shield);
        }

        return area;
    }

    private void WatchInteraction(DeployableEntity point)
    {
        if (point != null)
        {
            point.Encounter = new EncounterComponent { EncounterId = EntityId, Instance = this, Events = EncounterComponent.Event.Interaction };
        }
    }

    private static void SetSinCard(DeployableEntity deployable, uint card)
    {
        if (deployable != null)
        {
            deployable.Deployable_ObserverView.SinCardTypeProp = card;
        }
    }

    private DeployableEntity SpawnDeployable(uint type, Pose pose) => SpawnDeployable(type, pose?.Position, pose?.Orientation);

    private DeployableEntity SpawnDeployable(uint type, Vector3? position, Quaternion? orientation)
    {
        if (type == 0 || position == null)
        {
            return null;
        }

        try
        {
            return Shard.EntityMan.SpawnDeployable(type, position.Value, orientation ?? Quaternion.Identity);
        }
        catch (Exception ex)
        {
            Shard.Logger.Warning(ex, "Crash Down: could not spawn deployable {Type}", type);
            return null;
        }
    }

    private CharacterEntity SpawnCrew(uint monster, Pose pose)
    {
        var crew = pose == null ? null : Shard.EntityMan.SpawnCharacter(monster, pose.Position, level: EnemyLevel, orientation: pose.Orientation);
        crew?.SetScalingLevel(EnemyScalingLevel);
        return crew;
    }

    // Every enemy goes through here: more health the bigger the squad, this server's scaling
    private CharacterEntity SpawnEnemy(uint monster, Vector3 position, byte level)
    {
        var npc = Shard.EntityMan.SpawnCharacter(monster, position, level: level);
        npc?.SetScalingLevel(EnemyScalingLevel);
        if (npc != null && Squad > 1)
        {
            npc.SetMaxHealth((int)(npc.MaxHealth.Value * (1f + (Settings.HealthPerExtraPlayer * (Squad - 1)))), true);
        }

        return npc;
    }

    private void SpawnHissers()
    {
        var radius = BodySize.ForMonster(HisserMonster).Radius;
        foreach (var pack in HisserPacks)
        {
            for (var i = 0; i < HissersPerPack; i++)
            {
                var angle = i * MathF.PI / 2f;
                var npc = SpawnEnemy(HisserMonster, SpawnSpot(pack, 0f, 3f, angle, radius, pack), EnemyLevel);
                if (npc != null)
                {
                    _hissers.Add(npc);
                }
            }
        }
    }

    private void SpawnChosen(uint monster, Vector3 at)
    {
        var radius = BodySize.ForMonster(monster).Radius;
        var target = _oilspill?.Position ?? _content.Oilspill?.Position ?? at;
        var goal = ApproachPoint(at, radius, target);
        var npc = SpawnEnemy(monster, SpawnSpot(at, 0f, 2f, 0f, radius, goal), EnemyLevel);
        if (npc != null)
        {
            _chosen.Add(npc);
            Shard.AI.MoveTo(npc, goal);
        }
    }

    // Slingshot leaves, the replay has him gone 25 to 35 s after the plant
    private void FlyOut()
    {
        if (_slingshot == null)
        {
            return;
        }

        if (_content.FlightOut.Count == 0)
        {
            RemoveShip(ref _slingshot);
            return;
        }

        _slingshot.Fly([_slingshot.Vehicle.Position, .. _content.FlightOut.Select(p => p.Position)], _now, FlightStepMs * (ulong)_content.FlightOut.Count, true);
    }

    private void RemoveShip(ref EncounterDropship ship)
    {
        ship?.Unload(Characters, null);
        ship?.Remove();
        ship = null;
    }

    private Vector3 SpawnSpot(Vector3 center, float min, float max, float angle, float radius, Vector3 goal)
    {
        return EncounterPlacement.SpawnSpot(Shard, _rng, center, min, max, angle, radius, goal);
    }

    // Within attack range of the target, the wreck unless another is given
    private Vector3 ApproachPoint(Vector3 from, float radius, Vector3? target = null)
    {
        return EncounterPlacement.ApproachSpot(Shard, from, radius, target ?? _wreck?.Position ?? _content.Wreck?.Position ?? from, AttackRange);
    }

    private void Remove<T>(ref T entity)
        where T : class, IEntity
    {
        if (entity != null && Shard.Entities.ContainsKey(entity.EntityId))
        {
            Shard.EntityMan.Remove(entity);
        }

        entity = null;
    }

}
