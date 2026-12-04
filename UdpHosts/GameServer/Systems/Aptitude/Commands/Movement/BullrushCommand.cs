using System.Numerics;
using GameServer.Entities.Character;
using GameServer.Enums;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Movement;

public class BullrushCommand : Command, ICommand
{
    private readonly BullrushCommandDef Params;

    public BullrushCommand(BullrushCommandDef par)
        : base(par)
    {
        Params = par;
    }

    /// <summary>
    ///     The caster dashes forward at speed for duration ms. A player's client runs its own dash, so only NPCs are moved
    ///     here. The impact effect on whatever the caster runs into isn't applied yet.
    /// </summary>
    public override void Execute(Context context, ref CommandResult result)
    {
        float speed = AbilitySystem.RegistryOp(context.Register, Params.Speed, (Operand)Params.SpeedRegop);
        float duration = AbilitySystem.RegistryOp(context.Register, Params.Duration, (Operand)Params.DurationRegop);
        if (speed <= 0f || duration <= 0f || context.Self is not CharacterEntity { IsPlayerControlled: false } self)
        {
            result.SetPass();
            return;
        }

        var forward = QueryPose.BuildBasis(self).Forward;
        forward = Vector3.Normalize(new Vector3(forward.X, forward.Y, 0f));
        if (!context.Shard.Physics.ApplyPushVelocity(self, forward * speed, duration / 1000f))
        {
            Logger.Debug("{Command} {CommandId} cannot move {Entity}: it has no dynamic body", nameof(BullrushCommand), Params.Id, self.EntityId);
        }

        if (Params.ImpactEffect != 0)
        {
            Logger.Debug("{Command} {CommandId} doesn't apply its impact effect {Effect} yet", nameof(BullrushCommand), Params.Id, Params.ImpactEffect);
        }

        result.SetPass();
    }
}
