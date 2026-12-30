using System.Linq;
using System.Numerics;
using GameServer.Entities;
using GameServer.Entities.AreaVisualData;
using GameServer.Entities.Character;
using GameServer.Entities.Deployable;

namespace GameServer.Systems.Encounters.Encounters.CrashDownStages;

/// <summary>The carrier plants the explosives on the wreck's door, Slingshot leaves.</summary>
public sealed class PlantStage : CrashDownStage
{
    private const uint DoorType = 1810;         // _Interaction Point, "Plant Explosives Here"
    private const uint DoorSinCard = 331;       // OBJECTIVE_CARD on the door until planted in the 1.6 replay
    private const uint PfxPlantHere = 246241;
    private const uint TextPlant = 217325;      // Plant Explosives on the Dropship
    private const uint LineTryCharges = 20079;  // Aero: try them on the dropship door
    private const uint LineCharges = 20184;     // Aero: 4 minutes safety delay, creatures converging
    private const uint LineSlingshotLeaves = 20187; // Slingshot: too hot over here... Oilspill: you little snake!

    private DeployableEntity _door;
    private AreaVisualDataEntity _doorEffect;

    public PlantStage()
        : base("plant")
    {
    }

    public override void Enter()
    {
        var mission = CrashDown;
        mission.RemoveCache();
        _door = mission.SpawnDeployable("objects", DoorType, Content.Door?.Position, Content.Door?.Orientation);
        mission.WatchInteraction(_door);
        CrashDown.SetSinCard(_door, DoorSinCard);
        _doorEffect = mission.SpawnEffect(PfxPlantHere, new Vector3(-10.96681f, -80.619f, 89.71448f), 45005, 21234, 15610, 15145);
        mission.Say(LineTryCharges);
        mission.Arc.Set(v =>
        {
            v.obj_2_appendProp = TextPlant;
            v.obj_2_visibleProp = 1;
            v.obj_1_strikethruProp = 1;
        });

        mission.Later(3_000, () => mission.Arc.Set(v =>
        {
            v.obj_1_visibleProp = 0;
            v.obj_1_strikethruProp = 0;
        }));
        mission.Markers.Clear();
    }

    // Not in the replays: the carrier left or died before planting, the explosives go back to the cache
    public override void Tick()
    {
        var mission = CrashDown;
        if (mission.Characters.FirstOrDefault(c => c.EntityId == mission.ExplosivesCarrier) is { IsAlive: true })
        {
            return;
        }

        RemoveDoor();
        mission.SpawnCache();
        mission.ExplosivesCarrier = 0;
        mission.Arc.Set(v => v.obj_2_visibleProp = 0);
        mission.GoTo<PickUpStage>();
    }

    public override void OnInteraction(CharacterEntity player, BaseEntity target)
    {
        if (target == _door && player.EntityId == CrashDown.ExplosivesCarrier)
        {
            PlantCharge();
        }
    }

    public override bool Skip()
    {
        PlantCharge();
        return true;
    }

    // The charge is planted and goes off after DefendSeconds
    private void PlantCharge()
    {
        var mission = CrashDown;
        mission.RemoveCache();
        RemoveDoor();
        mission.ExplosivesCarrier = 0;
        mission.Charge ??= mission.SpawnDeployable("objects", CrashDown.ExplosiveType, Content.Charge?.Position, Content.Charge?.Orientation);
        mission.GoTo<DefendStage>();
        mission.Say(LineCharges);
        mission.Say(LineSlingshotLeaves);

        // The pick up line too, if it didn't fade out before the plant
        mission.Arc.Set(v =>
        {
            v.obj_1_visibleProp = 0;
            v.obj_1_strikethruProp = 0;
            v.obj_2_strikethruProp = 1;
        });
        mission.Markers.Set((CrashDown.MarkerOilspillShip, 0, mission.WreckPosition));
    }

    private void RemoveDoor()
    {
        Mission.Entities.Remove(_door);
        Mission.Entities.Remove(_doorEffect);
        _door = null;
        _doorEffect = null;
    }
}
