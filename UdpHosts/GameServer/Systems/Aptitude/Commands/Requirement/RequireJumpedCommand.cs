using GameServer.Entities.Character;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Requirement;

public class RequireJumpedCommand : Command, ICommand
{
    private RequireJumpedCommandDef Params;

    public RequireJumpedCommand(RequireJumpedCommandDef par)
        : base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        bool jumped = context.Self is CharacterEntity character
            && character.LastJumpTime is { } lastJump
            && RequirementTime.AtOrAfter(lastJump, RequirementTime.Reference(context, Params.Inittime), Params.Timeoffset)
            && RequirementTime.AtOrAfter(context.CurrentTime, lastJump, 0);

        if (jumped != (Params.Negate != 0))
        {
            result.SetPass();
        }
        else
        {
            result.SetFail();
        }
    }

    public override void Reset(Context context)
    {
        return;
    }
}
