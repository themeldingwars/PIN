using GameServer.Entities.Character;
using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.Target;

/// <summary>
///     Targets the NPCs the character owns: the ones spawned for it by NPCSpawn with set_owner, such as its pets. Pet
///     items run it first to dismiss the pet that is already out (they apply effect 2761 to these targets).
/// </summary>
public class TargetCharacterNPCsCommand : Command, ICommand
{
    private TargetCharacterNPCsCommandDef Params;

    public TargetCharacterNPCsCommand(TargetCharacterNPCsCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.Self is not CharacterEntity character)
        {
            result.SetFail();
            return;
        }

        context.FormerTargets = new AptitudeTargets(context.Targets);

        foreach (var entity in context.Shard.Entities.Values)
        {
            if (entity is CharacterEntity { IsNpc: true, IsAlive: true } npc && ReferenceEquals(npc.Owner, character))
            {
                context.Targets.Push(npc);
            }
        }

        result.SetPass();
        return;
    }

    public override void Reset(Context context)
    {
        return;
    }
}
