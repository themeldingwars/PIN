using GameServer.Entities.Character;
using GameServer.StaticDB;
using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.NPC;

/// <summary>
///     Dresses the NPC running the chain as another monster. Its only 1962 users are the Merch pet's AppearAsEvil and
///     AppearAsGood effects, and there the original server changed nothing but the battleframe in the Equipment view
///     (replay77: chassis 76964 → 76965, the Flesh Reaper's, while the character type id stayed the Merch's 567), so
///     that is all this does.
/// </summary>
public class NPCEquipMonsterCommand : Command, ICommand
{
    private NPCEquipMonsterCommandDef Params;

    public NPCEquipMonsterCommand(NPCEquipMonsterCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        result.SetPass();

        if (context.Self is not CharacterEntity { IsNpc: true } npc)
        {
            return;
        }

        if (Params.MonsterId == 0 || SDBInterface.GetMonster(Params.MonsterId) is not { } monster)
        {
            Logger.Debug("{Command} {CommandId} has no monster to equip", nameof(NPCEquipMonsterCommand), Params.Id);
            return;
        }

        var equipment = npc.CurrentEquipment;
        if (equipment.Chassis.SdbId == monster.ChassisId)
        {
            return;
        }

        equipment.Chassis.SdbId = monster.ChassisId;
        npc.SetCurrentEquipment(equipment);
    }
}
