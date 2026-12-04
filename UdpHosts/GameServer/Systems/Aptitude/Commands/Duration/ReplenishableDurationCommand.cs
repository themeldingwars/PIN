using System.Collections.Generic;
using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.Duration;

public class ReplenishableDurationCommand : Command, ICommand
{
    private static readonly HashSet<uint> _warnedMissingDuration = [];
    private ReplenishableDurationCommandDef Params;

    public ReplenishableDurationCommand(ReplenishableDurationCommandDef par)
        : base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (Params?.DurationMs is not { } duration)
        {
            bool firstWarning;
            lock (_warnedMissingDuration)
            {
                firstWarning = _warnedMissingDuration.Add(Id);
            }

            if (firstWarning)
            {
                Logger.Warning("{Command} {CommandId} has no duration data, failing so the effect on {Self} expires", nameof(ReplenishableDurationCommand), Id, context.Self);
            }

            result.SetFail();
            return;
        }

        var limit = AbilitySystem.RegistryOp(context.Register, duration, (Enums.Operand)Params.DurationRegop);
        var replenished = context.ReplenishedTime ?? context.InitTime ?? context.CurrentTime;
        if (unchecked((int)(context.CurrentTime - replenished)) <= limit)
        {
            result.SetPass();
        }
        else
        {
            result.SetFail();
        }
    }
}