using System.Linq;
using GameServer.Entities;
using GameServer.Entities.Character;

namespace GameServer.Systems.Encounters.Encounters.CrashDownStages;

/// <summary>Someone takes the explosives from the cache, an interaction point of 2.5 s.</summary>
public sealed class PickUpStage : CrashDownStage
{
    private const uint TextPickUp = 346590;     // Pick up Explosive from Cache
    private const uint CacheSinCard = 352;      // OBJECTIVE_CARD on the cache until taken in the 1.6 replay

    public PickUpStage()
        : base("pickup")
    {
    }

    public override void Enter()
    {
        var mission = CrashDown;
        mission.Arc.Set(v =>
        {
            v.activity_visibleProp = 0;
            v.obj_1_appendProp = TextPickUp;
            v.obj_1_visibleProp = 1;
            v.obj_1_strikethruProp = 0;
        });
        mission.Markers.Clear();
        CrashDown.SetSinCard(mission.CacheProp, CacheSinCard);
    }

    public override void OnInteraction(CharacterEntity player, BaseEntity target)
    {
        if (target == CrashDown.Cache)
        {
            Take(player);
        }
    }

    public override bool Skip()
    {
        Take(Mission.Characters.FirstOrDefault(c => c.IsAlive));
        return true;
    }

    private void Take(CharacterEntity player)
    {
        CrashDown.ExplosivesCarrier = player?.EntityId ?? 0;
        Mission.GoTo<PlantStage>();
    }
}
