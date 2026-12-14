using GameServer.Entities.Character;
using GameServer.Entities.Deployable;
using GameServer.StaticDB.Records.aptfs;
using static AeroMessages.GSS.Character.CharacterStateData;

namespace GameServer.Systems.Aptitude.Commands.Requirement;

public class RequireCStateCommand : Command, ICommand
{
    private RequireCStateCommandDef Params;

    public RequireCStateCommand(RequireCStateCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        var source = Params.FromInitiator == 1 ? context.Initiator : context.Self;

        CharacterStatus? cstate = source switch
        {
            CharacterEntity character => character.CharacterState.State,
            DeployableEntity deployable => deployable.IsDead ? CharacterStatus.Dead : CharacterStatus.Living,
            null => null,
            _ => CharacterStatus.Living,
        };

        bool cmdResult = cstate switch
        {
            CharacterStatus.Spawning => Params.Spawning == 1,
            CharacterStatus.Ghost => Params.Ghost == 1,
            CharacterStatus.Dead => Params.Dead == 1,
            CharacterStatus.Respawning => Params.Respawning == 1,
            CharacterStatus.Incapacitated => Params.Incapacitated == 1,
            CharacterStatus.Traumatized => Params.Traumatized == 1,
            CharacterStatus.Living => Params.Living == 1,
            _ => false,
        };

        if (cmdResult)
        {
            result.SetPass();
        }
        else
        {
            result.SetFail();
        }

        return;
    }

    public override void Reset(Context context)
    {
        return;
    }
}