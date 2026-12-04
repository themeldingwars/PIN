using System.Linq;
using GameServer.Entities;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Target;

public class TargetFromStatusEffectCommand : Command, ICommand
{
    private TargetFromStatusEffectCommandDef Params;

    public TargetFromStatusEffectCommand(TargetFromStatusEffectCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        var state = context.Self?.FirstEffect(Params.StatusfxId)
                    ?? (context.Self as BaseAptitudeEntity)?.RemovedEffects.LastOrDefault(removed => removed?.Effect.Id == Params.StatusfxId);

        if (state?.Context == null)
        {
            Logger.Debug("{Command} {CommandId}: {Self} has no effect {EffectId}", nameof(TargetFromStatusEffectCommand), Params.Id, context.Self, Params.StatusfxId);
            result.SetPass();
            return;
        }

        foreach (var target in state.Context.Targets.ToList())
        {
            AddTarget(context, target);
        }

        if (Params.AlsoInitiator == 1)
        {
            AddTarget(context, state.Context.Initiator);
        }

        Logger.Debug("{Command} {CommandId}: effect {EffectId} on {Self} gave {Targets}", nameof(TargetFromStatusEffectCommand), Params.Id, Params.StatusfxId, context.Self, string.Join(", ", context.Targets));
        result.SetPass();
    }

    public override void Reset(Context context)
    {
    }

    private static void AddTarget(Context context, IAptitudeTarget target)
    {
        if (target != null && !context.Targets.Contains(target))
        {
            context.Targets.Push(target);
        }
    }
}
