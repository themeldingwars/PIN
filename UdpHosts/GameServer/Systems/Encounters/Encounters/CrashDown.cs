using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using AeroMessages.Common;
using AeroMessages.GSS;
using AeroMessages.GSS.AreaVisualData;
using AeroMessages.GSS.Character;
using EncounterViews;
using GameServer.Entities;
using GameServer.Entities.AreaVisualData;
using GameServer.Entities.Character;
using GameServer.Entities.Deployable;
using GameServer.Systems.Ai;
using GameServer.Systems.Encounters.Encounters.CrashDownStages;
using Shared.Content.Zones;
using Shared.Content.Zones.Encounters;
using ContextFlag = AeroMessages.GSS.AreaVisualData.View.ContextFlag;
using ForceShieldData = AeroMessages.GSS.AreaVisualData.View.ForceShieldData;
using TimerState = AeroMessages.GSS.Timer.TimerState;

namespace GameServer.Systems.Encounters.Encounters;

/// <summary>
///     Campaign chapter 1, Crash Down (zone 1003, Harvester Island), as the 1.6 server ran it: Slingshot flies the
///     squad in, they take explosives from a cache, blow the door of Oilspill's wreck, hold off the Melded while the
///     charge arms, bring Oilspill four harvester parts, beat the Ultra Culex and leave on the repaired dropship.
///     Positions, creatures and numbers are in the crash-down entry of zones/1003/encounters.json, the stages in
///     CrashDownStages. The timeline and the HUD follow the replay 2016-01-29_071644_Gnubee10_replay119 (build 1934),
///     what the replays don't show is marked as such.
/// </summary>
public class CrashDown : Mission
{
    public const uint ZoneId = 1003;

    internal const ushort OilspillShip = 87;            // Oilspill's Dropship as a vehicle
    internal const uint CacheType = 1811;               // _Interaction Point, "Pick Up Explosives"
    internal const uint ExplosiveType = 1586;           // _Explosive, on the cache and then on the door
    internal const uint PartType = 141;                 // Harvester Part, carryable
    internal const uint TextPartsCollected = 748406;    // Repair Parts Collected
    internal const long SoundStinger = -433400315;
    internal const ulong FlightStepMs = 10_400;         // replay samples of flight_out and the takeoff
    internal const float DeliverRadius = 5f;

    // Map markers, dbencounterdata::MapMarkerInfo. The replays don't keep personal markers: 519 and 74 carry the
    // names of what they mark, 449 for the rest is this server's choice.
    internal const ushort MarkerOilspillShip = 74;
    internal const ushort MarkerObjective = 449;

    // Vehicle pose state of the replays for Slingshot's dropship parked
    internal const short StateParked = 4096;

    // The zone's shield entity of the 1.6 replay, raw values relative to its position. Slots 2 to 7 stand all the
    // time, 2 to 4 on the landing pad around (84, -63) and 5 to 7 around (-115, -62). Slot 8 closes Oilspill's
    // dropship from the blast until the Ultra Culex is down.
    internal const uint DoorShieldSlot = 8;

    // The area at the wreck in the 1.6 replay has context flag 3 set from the start until the takeoff. What the flag
    // switches on the client is unknown.
    internal const ushort WreckFlag = 3;

    // The 1.6 replay's rotation. In the wreck's frame it's the hull turned 45° about its cross axis, the slant of the door
    // frame in the dropship's mesh (113463). The client builds a box of that size, thin along its Y, from the inverse
    // rotation like a vehicle's (FUN_00d64f40). Not from the replay: the position. At the replay's spot half the panel
    // hangs below the hull, so it's moved up the frame until its lower edge sits just under the ramp's hinge, and 1 m out
    // into the opening, eyeballed in the client.
    internal static readonly ForceShieldData DoorShield = Shield([54678, 52338, 47145], [3711, 34779, 51365, 26646], [17408, 14114, 18272]);

    private const short StateFlying = 8192;
    private const uint SpotType = 1827;                 // _Dropship Vulnerable Spot
    private const float AttackRange = 12f;

    private const uint LabelDefend = 210670;            // Defend the Dropship
    private const uint LabelTimeRemaining = 180519;
    private const uint LabelLeaves = 210671;            // Dropship Leaves in:

    private static readonly Vector3 ShieldsAt = new(80.1912f, -62.86788f, 92.65064f);

    private static readonly (uint Slot, ForceShieldData Shield)[] ZoneShields =
    [
        (2, Shield([0, 0, 0], [0, 0, 58286, 20555], [18045, 14336, 16891])),
        (3, Shield([17496, 18554, 13910], [0, 0, 36293, 32577], [17347, 14388, 17201])),
        (4, Shield([18519, 51583, 12927], [0, 0, 36293, 32577], [17145, 13870, 17106])),
        (5, Shield([55806, 15389, 46171], [0, 0, 56119, 22987], [18189, 14354, 17452])),
        (6, Shield([55862, 18587, 45628], [0, 0, 32757, 33577], [17795, 14130, 17484])),
        (7, Shield([55859, 51619, 45111], [0, 0, 33054, 32766], [17461, 14460, 17630])),
    ];

    private ulong _hudUntil;

    public CrashDown(IShard shard, ulong entityId, ZoneCrashDown content)
        : base(shard, entityId)
    {
        Content = content;
        Markers = new EncounterMarkers(this);
        HardMode = shard.InstanceOptions?.HardMode ?? false;
        Arc = new EncounterHud<CrashDownArcView>(shard, entityId);
        PhaseOneTimer = new EncounterHud<CrashDownPhaseOneTimerView>(shard, shard.GetNextGuid((byte)Controller.Encounter));
        PhaseTwoTimer = new EncounterHud<CrashDownPhaseTwoTimerView>(shard, shard.GetNextGuid((byte)Controller.Encounter));
        OutroTimer = new EncounterHud<CrashDownOutroTimerView>(shard, shard.GetNextGuid((byte)Controller.Encounter));
        PhaseOneTimer.Set(v => v.hudtimer_labelProp = LabelDefend);
        PhaseTwoTimer.Set(v => v.hudtimer_labelProp = LabelTimeRemaining);
        OutroTimer.Set(v => v.hudtimer_labelProp = LabelLeaves);

        AddStage(new FlightStage());
        AddStage(new LocateStage());
        AddStage(new PickUpStage());
        AddStage(new PlantStage());
        AddStage(new DefendStage());
        AddStage(new MeetStage());
        AddStage(new RepairStage());
        AddStage(new BossStage());
        AddStage(new EscapeStage());
        AddStage(new TakeoffStage());
    }

    public override string Name => "Crash Down";

    // The replays are all normal runs, so nothing differs in hard mode yet
    public bool HardMode { get; }

    public ZoneCrashDown Content { get; }

    public CrashDownSettings Settings => Content.Settings;

    public CrashDownMonsters Monsters => Content.Monsters;

    public int PartsNeeded => PartGroups.Sum(g => g.Parts.Count);

    /// <summary>The part sites of this run, in the order they lie out.</summary>
    public IReadOnlyList<CrashDownPartGroup> PartGroups { get; private set; } = [];

    public Random Random { get; } = new();

    public EncounterHud<CrashDownArcView> Arc { get; }

    public EncounterHud<CrashDownPhaseOneTimerView> PhaseOneTimer { get; }

    public EncounterHud<CrashDownPhaseTwoTimerView> PhaseTwoTimer { get; }

    public EncounterHud<CrashDownOutroTimerView> OutroTimer { get; }

    public EncounterMarkers Markers { get; }

    // The HUD timers show until then
    public ulong PhaseOneUntil { get; set; }

    public ulong PhaseTwoUntil { get; set; }

    public ulong OutroUntil { get; set; }

    public EncounterDropship Slingshot { get; set; }

    public EncounterDropship Ship { get; set; }

    /// <summary>Who walked into Oilspill's dropship at the end, they wait at the viewpoint.</summary>
    public HashSet<CharacterEntity> Aboard { get; } = [];

    public DeployableEntity Wreck { get; private set; }

    public DeployableEntity Cache { get; private set; }

    public DeployableEntity CacheProp { get; private set; }

    public DeployableEntity Charge { get; set; }

    public ulong ExplosivesCarrier { get; set; }

    public CharacterEntity Oilspill { get; set; }

    public CharacterEntity Rivers { get; set; }

    /// <summary>The parts and the Ultra Culex have to be done by then.</summary>
    public ulong DarkslipAt { get; set; }

    public AreaVisualDataEntity DropZone { get; set; }

    public AreaVisualDataEntity Shields { get; private set; }

    public AreaVisualDataEntity Flag { get; private set; }

    public Vector3 WreckPosition => Content.Wreck?.Position ?? Vector3.Zero;

    public Vector3 OilspillPosition => Oilspill?.Position ?? Content.Oilspill?.Position ?? Vector3.Zero;

    protected override IEnumerable<string> Messages => ["fail", "wave"];

    public static HudTimer CountDown(ulong endMs) => new() { State = TimerState.CountingDown, Micro = endMs * 1000 };

    public static HudEntityId? HealthBar(IEntity entity) => entity == null ? null : new HudEntityId { Backing = entity.AeroEntityId.Backing };

    public static void SetSinCard(DeployableEntity deployable, uint card)
    {
        if (deployable != null)
        {
            deployable.Deployable_ObserverView.SinCardTypeProp = card;
        }
    }

    // The 1.6 replay has a single player, moved to the viewpoint as the dropship took off. Moving each player of a squad
    // there as they get in, to wait for the others, isn't backed.
    public void TakeAboard(INetworkPlayer player)
    {
        if (Aboard.Add(player.CharacterEntity) && Content.Viewpoint is { } viewpoint)
        {
            EncounterDropship.Teleport(Shard, player, viewpoint.Position);
        }
    }

    // Not in the replays: the Darkslip arrived before the Ultra Culex was down. The mission ends without the reward
    // and everyone goes back to the open world.
    public void Fail()
    {
        Schedule.Clear();
        Markers.Clear();
        PhaseTwoTimer.Set(v => v.hudtimer_timerProp = null);
        Arc.Set(v =>
        {
            v.objective_timerProp = null;
            v.timer_visibleProp = 0;
            v.healthbar_1_visibleProp = 0;
        });

        // The HUD stays until everyone is sent back
        _hudUntil = Now + 5_000;
        Finish();
        Later(5_000, () =>
        {
            PhaseTwoUntil = 0;
            foreach (var player in Participants.ToList())
            {
                InstanceTransfer.TryReturnToOpenWorld(player);
            }
        });
        Shard.Logger.Information("Crash Down failed in instance {Instance}, the Darkslip arrived", Shard.InstanceId);
    }

    public void SpawnCache()
    {
        Cache = SpawnDeployable("objects", CacheType, Content.Explosives?.Position, Content.Explosives?.Orientation);
        CacheProp = SpawnDeployable("objects", ExplosiveType, Content.ExplosivesProp?.Position, Content.ExplosivesProp?.Orientation);
        WatchInteraction(Cache);
    }

    public void RemoveCache()
    {
        Entities.Remove(Cache);
        Entities.Remove(CacheProp);
        Cache = CacheProp = null;
    }

    public void SpawnWreck()
    {
        Wreck = SpawnDeployable("objects", Content.Wreck?.Type ?? 0, Content.Wreck?.Position, Content.Wreck?.Orientation);
        if (Wreck == null)
        {
            return;
        }

        Wreck.SetMaxHealth(Settings.WreckHealth);
        Wreck.SetCurrentHealth(Settings.WreckHealth);

        // The SDB gives the hull no collision, its vulnerable spots sit on it and mark out the ground it covers
        if (Content.VulnerableSpots.Count > 0)
        {
            var spots = Content.VulnerableSpots.Select(at => new Vector2(at.X, at.Y)).Append(new Vector2(Wreck.Position.X, Wreck.Position.Y)).ToList();
            Wreck.Footprint = (spots.Aggregate(Vector2.Min), spots.Aggregate(Vector2.Max));
        }
        foreach (var at in Content.VulnerableSpots)
        {
            if (SpawnDeployable("spots", SpotType, at) is { } spot)
            {
                spot.SetMaxHealth(Settings.VulnerableSpotHealth);
                spot.SetCurrentHealth(Settings.VulnerableSpotHealth);
            }
        }
    }

    public void RemoveWreck()
    {
        Entities.Remove(Wreck);
        Entities.Remove("spots");
        Wreck = null;
    }

    /// <summary>A vulnerable spot now and then, mostly the wreck.</summary>
    public DeployableEntity PickTarget()
    {
        var spots = Entities.Get<DeployableEntity>("spots").Where(CombatTarget.IsAlive).ToList();
        return spots.Count > 0 && Settings.VulnerableSpotOdds > 0 && Random.Next((int)Settings.VulnerableSpotOdds) == 0 ? spots[Random.Next(spots.Count)] : Wreck;
    }

    // Not a number from the replays: the 1.6 replay has the Culex walk where their 1.2 m capsule doesn't fit, and the
    // 2 m Ultra Culex gets stuck and thrown around with its own. 0.7 m is the Carcass's, which paths on the small navmesh.
    private const float MaxMoveRadius = 0.7f;

    /// <summary>The radius an enemy of Crash Down moves and paths with.</summary>
    public static float MoveRadius(uint monster) => MathF.Min(BodySize.ForMonster(monster).Radius, MaxMoveRadius);

    /// <summary>Every enemy goes through here: more health the bigger the squad, this server's scaling.</summary>
    public CharacterEntity SpawnEnemy(string group, uint monster, Vector3 position)
    {
        var npc = Entities.Add(group, Shard.EntityMan.SpawnCharacter(monster, position, level: Settings.EnemyLevel, maxMoveRadius: MaxMoveRadius));
        npc?.SetScalingLevel(Settings.EnemyScalingLevel);
        if (npc != null && Squad > 1)
        {
            npc.SetMaxHealth((int)(npc.MaxHealth.Value * (1f + (Settings.HealthPerExtraPlayer * (Squad - 1)))), true);
        }

        return npc;
    }

    public CharacterEntity SpawnCrew(uint monster, Pose pose)
    {
        var crew = pose == null ? null : Entities.Add("crew", Shard.EntityMan.SpawnCharacter(monster, pose.Position, level: Settings.EnemyLevel, orientation: pose.Orientation));
        crew?.SetScalingLevel(Settings.EnemyScalingLevel);

        // The 1.6 replay has Oilspill and Rivers on one spot each the whole time, Oilspill shooting from there
        if (crew?.NpcMovement is { } movement)
        {
            movement.HoldsPosition = true;
        }

        return crew;
    }

    public void SpawnHissers()
    {
        var radius = MoveRadius(Monsters.Hisser);
        foreach (var pack in Content.HisserPacks)
        {
            for (var i = 0; i < Settings.HissersPerPack; i++)
            {
                var angle = i * MathF.PI * 2f / Settings.HissersPerPack;
                // Not in the replays, they roam around their pack's spot, and go back to it after a fight
                if (SpawnEnemy("hissers", Monsters.Hisser, SpawnSpot(pack, 0f, 3f, angle, radius, pack)) is { } hisser)
                {
                    Shard.AI.Wander(hisser, pack);
                }
            }
        }
    }

    /// <summary>A Chosen that walks up to Oilspill.</summary>
    // In the 1.6 replay the Chosen go after the player wherever they are, to the parts and back to the wreck
    public void SpawnChosen(NamedPose spot)
    {
        var monster = spot.Monster != 0 ? spot.Monster : Monsters.Chosen;
        var radius = MoveRadius(monster);
        var hunted = PickPlayer();
        var npc = SpawnEnemy("chosen", monster, SpawnSpot(spot.Position, 0f, 2f, 0f, radius, hunted?.Position ?? OilspillPosition));
        if (npc != null && hunted != null)
        {
            Shard.AI.Attack(npc, hunted);
        }
    }

    public CharacterEntity PickPlayer()
    {
        var alive = Characters.Where(c => c is { IsAlive: true }).ToList();
        return alive.Count > 0 ? alive[Random.Next(alive.Count)] : null;
    }

    // A new player for those whose one died or left. Not in the replays: the waves that outlive the wreck go after the
    // players too.
    private void HuntPlayers(string group)
    {
        foreach (var npc in Entities.Get<CharacterEntity>(group).Where(npc => npc.IsAlive && CombatTarget.Find(Shard, npc.NpcMovement?.ObjectiveTargetId ?? 0) is not CharacterEntity { IsAlive: true }))
        {
            if (PickPlayer() is { } hunted)
            {
                Shard.AI.Attack(npc, hunted);
            }
        }
    }

    // The values are the replay's, rotations quantised as the 1.6 server sent them since they don't convert back from
    // a quaternion. When the replay's effects ended isn't recorded, they go with the step they belong to.
    public AreaVisualDataEntity SpawnEffect(uint pfx, Vector3 at, ushort x, ushort y, ushort z, ushort w)
    {
        var area = Entities.Add("effects", Shard.EntityMan.SpawnAreaVisualData(at, new ScopingComponent { Range = 300 }));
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

    // Slingshot leaves, the replay has him gone 25 to 35 s after the plant
    public void FlyOut()
    {
        if (Slingshot == null)
        {
            return;
        }

        if (Content.FlightOut.Count == 0)
        {
            RemoveSlingshot();
            return;
        }

        Slingshot.Fly([Slingshot.Vehicle.Position, .. Content.FlightOut.Select(p => p.Position)], Now, FlightStepMs * (ulong)Content.FlightOut.Count, true);
    }

    public void RemoveSlingshot()
    {
        Slingshot?.Unload(Characters, null);
        Slingshot?.Remove();
        Slingshot = null;
    }

    public void RemoveShip()
    {
        Ship?.Unload(Characters, null);
        Ship?.Remove();
        Ship = null;
    }

    public Vector3 SpawnSpot(Vector3 center, float min, float max, float angle, float radius, Vector3 goal)
    {
        return EncounterPlacement.SpawnSpot(Shard, Random, center, min, max, angle, radius, goal);
    }

    /// <summary>Within attack range of the target, the wreck unless another is given.</summary>
    public Vector3 ApproachPoint(Vector3 from, float radius, Vector3? target = null)
    {
        return EncounterPlacement.ApproachSpot(Shard, from, radius, target ?? Wreck?.Position ?? Content.Wreck?.Position ?? from, AttackRange);
    }

    /// <summary>A point beside the way from one spot to the other, null on a short way or when there is none.</summary>
    public Vector3? ViaPoint(Vector3 from, Vector3 to)
    {
        return EncounterPlacement.ViaPoint(Shard, Random, from, to);
    }

    protected override void OnStart()
    {
        var take = Settings.PartGroupsPerRun == 0 ? Content.PartGroups.Count : (int)Settings.PartGroupsPerRun;
        PartGroups = Content.PartGroups.OrderBy(_ => Random.Next()).Take(take).ToList();
        Shields = Entities.Add("world", Shard.EntityMan.SpawnAreaVisualData(ShieldsAt, new ScopingComponent { Range = 300 }));
        foreach (var (slot, shield) in ZoneShields)
        {
            Shields.SetForceShield(slot, shield);
        }

        if (Content.WreckFlag is { } flagAt)
        {
            Flag = Entities.Add("world", Shard.EntityMan.SpawnAreaVisualData(flagAt, new ScopingComponent { Range = 300 }));
            Flag.AddContextFlag(new ContextFlag { Id = WreckFlag, Value = 1 });
        }

        SpawnWreck();
        SpawnCache();
    }

    protected override void OnReset()
    {
        Markers.Clear();
        RemoveSlingshot();
        RemoveShip();
        Wreck = Cache = CacheProp = Charge = null;
        Oilspill = Rivers = null;
        DropZone = Shields = Flag = null;
        ExplosivesCarrier = 0;
        DarkslipAt = 0;
        PhaseOneTimer.Set(v => v.hudtimer_timerProp = null);
        PhaseTwoTimer.Set(v => v.hudtimer_timerProp = null);
        OutroTimer.Set(v => v.hudtimer_timerProp = null);
        PhaseOneUntil = PhaseTwoUntil = OutroUntil = _hudUntil = 0;
        Arc.Close();
        Arc.Set(v =>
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

    protected override void OnTick()
    {
        Slingshot?.DropRidersWhoLeft();
        if (Slingshot?.Tick(Now, StateFlying) == true)
        {
            Slingshot = null;
        }

        if (Running)
        {
            HuntPlayers("chosen");
            if (Wreck == null)
            {
                HuntPlayers("bugs");
            }
        }

        // The HUD goes to the participants while the mission runs
        List<INetworkPlayer> players = Running || Now < _hudUntil ? [.. Participants] : [];
        Arc.Sync(players);
        PhaseOneTimer.Sync(Now < PhaseOneUntil ? players : []);
        PhaseTwoTimer.Sync(Now < PhaseTwoUntil ? players : []);
        OutroTimer.Sync(Now < OutroUntil ? players : []);
        Markers.Sync(players);
    }

    protected override string Details() => HardMode ? "hard mode" : string.Empty;

    protected override string OnMessage(string message, IReadOnlyList<string> arguments)
    {
        switch (message)
        {
            case "fail":
                if (!Running)
                {
                    return "Crash Down isn't running.";
                }

                Fail();
                return "Crash Down fails, the Darkslip arrived.";
            case "wave":
                if (Stage is not DefendStage defend)
                {
                    return "Waves only come while the charge arms.";
                }

                defend.WaveNow();
                return "The next wave comes now.";
            default:
                return null;
        }
    }

    private static ForceShieldData Shield(ushort[] position, ushort[] orientation, ushort[] size) => new()
    {
        MaybeType = 1,
        Position = new HalfVector3 { X = new HalfFloat { Value = position[0] }, Y = new HalfFloat { Value = position[1] }, Z = new HalfFloat { Value = position[2] } },
        Orientation = new QuantisedQuaternion { X = new QuantisedFloat { Value = orientation[0] }, Y = new QuantisedFloat { Value = orientation[1] }, Z = new QuantisedFloat { Value = orientation[2] }, W = new QuantisedFloat { Value = orientation[3] } },
        Direction = new HalfVector3 { X = new HalfFloat { Value = size[0] }, Y = new HalfFloat { Value = size[1] }, Z = new HalfFloat { Value = size[2] } },
        Unk2 = 3,
        HostilityInfo = new HostilityInfoData { Flags = HostilityInfoData.HostilityFlags.Faction, FactionId = 1 },
    };
}
