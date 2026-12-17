using System.Linq;
using GameServer.Entities;
using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.Effect;

public class RegisterEffectTagTriggerCommand : Command, ICommand
{
    private RegisterEffectTagTriggerCommandDef Params;

    public RegisterEffectTagTriggerCommand(RegisterEffectTagTriggerCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (Params?.TagId > 0 && context.Self is BaseAptitudeEntity entity && entity.EffectTagTriggers.All(t => t.Id != Params.Id))
        {
            entity.EffectTagTriggers.Add(Params);
        }

        result.SetPass();
    }
}