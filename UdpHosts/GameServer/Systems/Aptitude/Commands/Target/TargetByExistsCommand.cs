using System.Linq;
using GameServer.Entities;
using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.Target;

public class TargetByExistsCommand : Command, ICommand
{
    private TargetByExistsCommandDef Params;

    public TargetByExistsCommand(TargetByExistsCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        var existing = context.Targets
            .Where(target => target is IEntity entity && context.Shard.Entities.TryGetValue(entity.EntityId, out var live) && ReferenceEquals(live, entity))
            .ToList();

        if (existing.Count != context.Targets.Count)
        {
            context.Targets.Clear();
            foreach (var target in existing)
            {
                context.Targets.Push(target);
            }
        }

        result.SetPass();
    }

    public override void Reset(Context context)
    {
    }
}
