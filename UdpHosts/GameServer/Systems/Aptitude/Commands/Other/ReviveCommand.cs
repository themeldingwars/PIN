using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.StaticDB.Records.customdata;
using GameServer.Systems.CharacterLifecycle;

namespace GameServer.Systems.Aptitude.Commands.Other;

public class ReviveCommand : Command, ICommand
{
    private ReviveCommandDef Params;

    public ReviveCommand(ReviveCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        foreach (var target in context.Targets)
        {
            if (target is CharacterEntity { IsPlayerControlled: true } character
                && character.Shard.CharacterLifecycle.GetState(character) == CharacterLifecycleState.Bleedout)
            {
                character.Shard.CharacterLifecycle.TryRevive(character, context.Initiator as IEntity);
            }
        }

        result.SetPass();
        return;
    }
}