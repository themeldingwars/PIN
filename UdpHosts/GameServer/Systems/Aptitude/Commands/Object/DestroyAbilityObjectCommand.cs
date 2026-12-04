using System.Linq;
using GameServer.Entities;
using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.Object;

public class DestroyAbilityObjectCommand : Command, ICommand
{
    private DestroyAbilityObjectCommandDef Params;

    public DestroyAbilityObjectCommand(DestroyAbilityObjectCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        // occurs often after TargetClear -> TargetSelf
        foreach (var target in context.Targets.ToList())
        {
            if (target is Entities.Character.CharacterEntity { IsPlayerControlled: true })
            {
                Logger.Warning("{Command} {CommandId} skipped player {Target}", nameof(DestroyAbilityObjectCommand), Params.Id, target);
                continue;
            }

            context.Shard.EntityMan.Remove((IEntity)target);
        }

        result.SetPass();
        return;
    }
}