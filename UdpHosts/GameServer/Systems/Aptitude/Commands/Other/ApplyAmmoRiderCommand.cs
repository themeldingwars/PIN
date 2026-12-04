using GameServer.Entities.Character;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Other;

public class ApplyAmmoRiderCommand : Command, ICommand
{
    private ApplyAmmoRiderCommandDef Params;

    public ApplyAmmoRiderCommand(ApplyAmmoRiderCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (Params.AmmoId != 0 && context.Self is CharacterEntity character && !context.CommandState.ContainsKey(Params.Id))
        {
            character.AddAmmoRider(Params.AmmoId);
            context.CommandState[Params.Id] = character;
        }

        result.SetPass();
    }

    public override void Reset(Context context)
    {
        if (context.CommandState.Remove(Params.Id, out var state) && state is CharacterEntity character)
        {
            character.RemoveAmmoRider(Params.AmmoId);
        }
    }
}
