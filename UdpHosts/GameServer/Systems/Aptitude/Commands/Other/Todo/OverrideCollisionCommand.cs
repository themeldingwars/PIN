using GameServer.Entities;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Other;

public class OverrideCollisionCommand : Command, ICommand
{
    private OverrideCollisionCommandDef Params;

    public OverrideCollisionCommand(OverrideCollisionCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.Self is not BaseEntity { Collision: CharacterCollisionComponent collision })
        {
            return;
        }

        if (!context.CommandState.ContainsKey(Id))
        {
            context.CommandState[Id] = (collision.HitboxCollisionId, collision.RagdollCollisionId);
        }

        if (Params.CollisionId != 0)
        {
            collision.HitboxCollisionId = Params.CollisionId;
        }

        if (Params.RagdollId != 0)
        {
            collision.RagdollCollisionId = Params.RagdollId;
        }
    }

    public override void Reset(Context context)
    {
        if (context.CommandState.Remove(Id, out var saved)
            && saved is (uint hitbox, uint ragdoll)
            && context.Self is BaseEntity { Collision: CharacterCollisionComponent collision })
        {
            collision.HitboxCollisionId = hitbox;
            collision.RagdollCollisionId = ragdoll;
        }
    }
}
