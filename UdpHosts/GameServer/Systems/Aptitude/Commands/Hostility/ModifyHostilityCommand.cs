using System.Collections.Generic;
using GameServer.Entities.Character;
using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.Hostility;

public class ModifyHostilityCommand : Command, ICommand
{
    private const uint _defaultDurationMs = 2000;

    private ModifyHostilityCommandDef Params;

    public ModifyHostilityCommand(ModifyHostilityCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (Params?.TargetSelf != true)
        {
            return;
        }

        if (context.Self is not CharacterEntity self)
        {
            result.SetPass();
            return;
        }

        var until = context.Shard.CurrentTimeLong + (Params.DurationMs ?? _defaultDurationMs);
        var forced = context.CommandState.TryGetValue(Id, out var state) && state is List<CharacterEntity> list ? list : new List<CharacterEntity>();
        foreach (var target in context.Targets)
        {
            if (target is CharacterEntity { IsNpc: true, NpcMovement: { } movement } npc && npc != self)
            {
                movement.ForceTarget(self.EntityId, until);
                if (!forced.Contains(npc))
                {
                    forced.Add(npc);
                }
            }
        }

        context.CommandState[Id] = forced;
        result.SetPass();
    }

    public override void Reset(Context context)
    {
        if (!context.CommandState.Remove(Id, out var state) || state is not List<CharacterEntity> forced || context.Self is not { } self)
        {
            return;
        }

        foreach (var npc in forced)
        {
            npc.NpcMovement?.ClearForcedTarget(self.EntityId);
        }
    }
}
