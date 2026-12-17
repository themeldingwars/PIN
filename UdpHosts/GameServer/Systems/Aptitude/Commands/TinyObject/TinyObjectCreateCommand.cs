using System;
using System.Linq;
using System.Numerics;
using GameServer.Entities.Character;
using GameServer.Entities.TinyObject;
using GameServer.StaticDB;
using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.TinyObject;

public class TinyObjectCreateCommand : Command, ICommand
{
    private TinyObjectCreateCommandDef Params;

    public TinyObjectCreateCommand(TinyObjectCreateCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        CharacterEntity container;
        Vector3 position;
        var type = Params.Type;
        var group = Params.MaxFromRegister ? Params.Id : 0;
        if (context.Self is CharacterEntity character)
        {
            container = character;
            position = context.ExecutionHint is ExecutionHint.UpdateEffect or ExecutionHint.RemoveEffect ? character.Position : context.InitPosition;
        }
        else if (context.Self is TinyObjectEntity { Container: CharacterEntity owner } creator)
        {
            container = owner;
            position = creator.Position;
            group = creator.LimitGroup;
            if (Params.TypeByCreator != null && Params.TypeByCreator.TryGetValue(creator.Info.Id, out var mapped))
            {
                type = mapped;
            }
        }
        else
        {
            Logger.Warning("{Command} {CommandId} was called but self is not a character or a character's tiny object ({Self})", nameof(TinyObjectCreateCommand), Params.Id, context.Self);
            result.SetPass();
            return;
        }

        if (type == 0)
        {
            Logger.Warning("Don't know which TinyObject to spawn in {Command} {CommandId}.", nameof(TinyObjectCreateCommand), Params.Id);
            result.SetPass();
            return;
        }

        if (SDBInterface.GetTinyObject(type) == null)
        {
            Logger.Warning("Invalid TinyObject type {Type} in {Command} {CommandId}.", type, nameof(TinyObjectCreateCommand), Params.Id);
            result.SetPass();
            return;
        }

        if (Params.MaxFromRegister && context.Register > 0f)
        {
            var max = Math.Max(1, (int)MathF.Round(context.Register));
            var mines = context.Shard.Entities.Values.OfType<TinyObjectEntity>().Where(tiny => tiny.Container == container && tiny.LimitGroup == group).OrderBy(tiny => ShardTime.Diff(tiny.SpawnTime, context.Shard.CurrentTime)).ToList();
            for (var i = 0; i <= mines.Count - max; i++)
            {
                Logger.Debug("{Command} {CommandId} replaces {Tiny}, {Container} has {Count} of {Max}", nameof(TinyObjectCreateCommand), Params.Id, mines[i], container, mines.Count, max);
                context.Shard.EntityMan.Remove(mines[i].EntityId);
            }
        }

        var spawned = context.Shard.EntityMan.SpawnTinyObject(type, position, container, context);
        spawned.LimitGroup = group;
        spawned.SpawnTime = context.Shard.CurrentTime;
        result.SetPass();
    }

    public override void Reset(Context context)
    {
        return;
    }
}