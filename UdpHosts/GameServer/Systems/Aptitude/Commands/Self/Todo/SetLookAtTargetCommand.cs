using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.Self;

public class SetLookAtTargetCommand : Command, ICommand
{
    private SetLookAtTargetCommandDef Params;

    public SetLookAtTargetCommand(SetLookAtTargetCommandDef par)
: base(par)
    {
        Params = par;
    }

    // Based on ff1189 it acts on context.Self: the character looks at the current target (the Harpy pet's effect 13292
    // targets its initiator, the owner, and the replays show the Harpy's LookAtTarget set to its owner). No target clears it.
    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.Self is not CharacterEntity character)
        {
            result.SetPass();
            return;
        }

        context.Targets.TryPeek(out var target);
        character.SetLookAtTarget(target as IEntity);
        result.SetPass();
    }

    public override void Reset(Context context)
    {
        return;
    }
}
