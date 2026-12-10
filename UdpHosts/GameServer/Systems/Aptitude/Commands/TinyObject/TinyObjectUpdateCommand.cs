using GameServer.Entities.TinyObject;
using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.TinyObject;

public class TinyObjectUpdateCommand : Command, ICommand
{
    private TinyObjectUpdateCommandDef Params;

    public TinyObjectUpdateCommand(TinyObjectUpdateCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.Self is not TinyObjectEntity tinyObject)
        {
            Logger.Warning("{Command} {CommandId} was called with self {Self}, which is not a tiny object", nameof(TinyObjectUpdateCommand), Params.Id, context.Self);
            result.SetFail();
            return;
        }

        if (Params.Type == 0)
        {
            Logger.Warning("{Command} {CommandId} has no type", nameof(TinyObjectUpdateCommand), Params.Id);
            result.SetFail();
            return;
        }

        var shard = context.Shard;
        shard.Post(() =>
        {
            if (shard.Entities.ContainsKey(tinyObject.EntityId))
            {
                shard.EntityMan.ReplaceTinyObject(tinyObject, Params.Type, context);
            }
        });

        result.SetPass();
    }

    public override void Reset(Context context)
    {
        return;
    }
}
