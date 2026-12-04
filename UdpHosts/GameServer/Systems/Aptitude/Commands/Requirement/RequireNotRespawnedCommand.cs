using GameServer.Entities.Character;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Requirement;

public class RequireNotRespawnedCommand : Command, ICommand
{
    private RequireNotRespawnedCommandDef Params;

    public RequireNotRespawnedCommand(RequireNotRespawnedCommandDef par)
        : base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.InitTime is not { } initTime)
        {
            result.SetFail();
            return;
        }

        if (context.Self is not CharacterEntity character)
        {
            result.SetPass();
            return;
        }

        uint spawnTime = character.Character_ObserverView.SpawnTimeProp;
        bool respawned = !RequirementTime.AtOrAfter(spawnTime, context.CurrentTime, 0) && RequirementTime.AtOrAfter(spawnTime, initTime, 0);

        if (respawned == (Params.Negate != 0))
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
