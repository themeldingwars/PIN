using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.Other;

public class RegisterTimedTriggerCommand : Command, ICommand
{
    private RegisterTimedTriggerCommandDef Params;

    public RegisterTimedTriggerCommand(RegisterTimedTriggerCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (Params?.Chain is not { } chainId)
        {
            return;
        }

        var pending = new PendingTrigger();
        context.CommandState[Id] = pending;
        context.Shard.Post(
            () =>
            {
                if (pending.Cancelled)
                {
                    return;
                }

                pending.Cancelled = true;
                if (context.CommandState.TryGetValue(Id, out var state) && ReferenceEquals(state, pending))
                {
                    context.CommandState.Remove(Id);
                }

                if (context.Abilities.Factory.LoadChain(chainId) is not { } chain)
                {
                    return;
                }

                context.CurrentTime = context.Shard.CurrentTime;
                var chainResult = new CommandResult { Success = true };
                chain.Execute(context, ref chainResult);
            },
            Params.DelayMs ?? 0);
    }

    public override void Reset(Context context)
    {
        if (context.CommandState.Remove(Id, out var state) && state is PendingTrigger pending)
        {
            pending.Cancelled = true;
        }
    }

    private sealed class PendingTrigger
    {
        public bool Cancelled { get; set; }
    }
}
