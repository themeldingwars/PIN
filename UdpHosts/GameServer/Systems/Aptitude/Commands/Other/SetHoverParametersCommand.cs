using GameServer.Entities.Character;
using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.Other;

public class SetHoverParametersCommand : Command, ICommand
{
    private SetHoverParametersCommandDef Params;

    public SetHoverParametersCommand(SetHoverParametersCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        var target = context.Self;

        if (target is CharacterEntity character)
        {
            character.SetHoverProfileId(Params?.Value ?? 0);
        }

        result.SetPass();
        return;
    }

    public override void Reset(Context context)
    {
    }
}