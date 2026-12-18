using GameServer.Entities.Character;
using GameServer.StaticDB.Records.customdata;
using GameServer.Systems.Ai;

namespace GameServer.Systems.Aptitude.Commands.NPC;

public class NPCSpawnCommand : Command, ICommand
{
    private NPCSpawnCommandDef Params;

    public NPCSpawnCommand(NPCSpawnCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (Params.MonsterId == 0)
        {
            result.SetPass();
            return;
        }

        var owner = Params.SetOwner ? context.Self as CharacterEntity : null;
        var level = Params.Level != 0 ? Params.Level : context.Self is Entities.Deployable.DeployableEntity { Level: > 0 } deployable ? deployable.Level : CharacterEntity.DefaultLevel;

        // A pet appears at its spot beside its owner rather than inside them.
        var isPet = owner != null && !Params.Hidden && PetService.IsPetMonster(Params.MonsterId);
        var position = isPet
            ? NpcMovementSystem.PetSlot(owner, PetFollowSettings.Default.SlotDistance, 1, context.Shard.Navigation.Default.Mesh)
            : context.InitPosition;

        var spawned = context.Shard.EntityMan.SpawnCharacter(Params.MonsterId, position, owner, level: level, hidden: Params.Hidden);
        if (spawned == null)
        {
            Logger.Warning("{Command} {CommandId} failed to spawn monster {MonsterId}", nameof(NPCSpawnCommand), Params.Id, Params.MonsterId);
            result.SetFail();
            return;
        }

        if (isPet)
        {
            context.Shard.AI.Pets.Register(spawned, owner, PetService.FindSourceEffect(owner, context));
        }

        context.Targets.Push(spawned);
        result.SetPass();
        return;
    }
}
