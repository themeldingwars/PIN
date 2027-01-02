using GameServer.StaticDB.Records.apt;

namespace GameServer.Systems.Aptitude.Commands.Impact;

public class ImpactToggleEffectCommand : Command, ICommand
{
    private ImpactToggleEffectCommandDef Params;

    public ImpactToggleEffectCommand(ImpactToggleEffectCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        Context effectContext = new Context(context.Shard, context.Initiator, context.Self)
        {
            ExecutionId = context.ExecutionId,
            SourceAbilityId = context.SourceAbilityId,
            ItemSdbId = context.ItemSdbId,
            CurrentTime = context.CurrentTime,
        };

        // The constructor took the pose at the shard's time, but the effect starts at the parent's time
        effectContext.SnapshotInitPose();

        if (Params.PassRegister == 1)
        {
            effectContext.Register = context.Register;
        }

        if (Params.PassBonus == 1)
        {
            effectContext.Bonus = context.Bonus;
        }

        foreach (IAptitudeTarget target in context.Targets)
        {
            bool targetHasEffect = false;
            foreach (EffectState active in target.GetActiveEffects())
            {
                if (active == null)
                {
                    continue;
                }

                if (active.Effect.Id == Params.EffectId)
                {
                    targetHasEffect = true;
                    effectContext.ExecutionHint = ExecutionHint.RemoveEffect;
                    effectContext.Abilities.DoRemoveEffect(active, effectContext.CurrentTime);
                    break;
                }
            }

            if (targetHasEffect)
            {
                continue;
            }

            if (Params.PreApplyChain != 0)
            {
                var chain = effectContext.Abilities.Factory.LoadChain(Params.PreApplyChain);
                var preApplyResult = new CommandResult { Success = true };
                chain.Execute(effectContext, ref preApplyResult);
            }

            effectContext.ExecutionHint = ExecutionHint.ApplyEffect;
            effectContext.Abilities.DoApplyEffect(Params.EffectId, target, effectContext, sourceRegister: context.Register);
        }

        result.SetPass();
        return;
    }
}