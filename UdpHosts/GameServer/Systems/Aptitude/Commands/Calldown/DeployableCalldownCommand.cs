using System.Linq;
using GameServer.Entities.Character;
using GameServer.Entities.Deployable;
using GameServer.Enums;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Calldown;

public class DeployableCalldownCommand : Command, ICommand
{
    private DeployableCalldownCommandDef Params;

    public DeployableCalldownCommand(DeployableCalldownCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        var caller = context.Self;
        var request = context.Abilities.TryConsumeDeployableCalldownRequest(caller.EntityId);
        if (request != null)
        {
            var entityMan = context.Shard.EntityMan;
            var typeId = Params.DeployableType;
            var position = request.Position;
            var orientation = request.Rotation;
            if (caller is CharacterEntity owner)
            {
                RemoveOldestOfType(context, owner, typeId);
            }

            entityMan.SpawnDeployable(
                typeId,
                position,
                orientation,
                caller as CharacterEntity,
                useOwnerFaction: Params.UseOwnerFaction != 0,
                overrideFactionId: Params.OverrideFactionId,
                abilitySrcId: context.SourceAbilityId);

            result.SetPass();
            return;
        }
        else
        {
            result.SetFail();
            return;
        }
    }

    private void RemoveOldestOfType(Context context, CharacterEntity owner, uint typeId)
    {
        var max = (int)AbilitySystem.ConsumingRegistryOp(context, Params.MaxOfType, (Operand)Params.MaxOfTypeRegop);
        if (max <= 0)
        {
            return;
        }

        var owned = context.Shard.Entities.Values
            .OfType<DeployableEntity>()
            .Where(deployable => ReferenceEquals(deployable.Owner, owner) && deployable.Type == typeId)
            .OrderBy(deployable => deployable.EntityId)
            .ToList();

        foreach (var deployable in owned.Take(owned.Count - max + 1))
        {
            Logger.Debug("{Command} {CommandId} removes {Deployable}, {Owner} is at its max of {Max} for type {Type}", nameof(DeployableCalldownCommand), Params.Id, deployable, owner, max, typeId);
            context.Shard.EntityMan.Remove(deployable);
        }
    }
}
