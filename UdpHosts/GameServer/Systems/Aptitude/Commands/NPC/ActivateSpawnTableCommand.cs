using System.Linq;
using GameServer.Entities.Character;
using GameServer.Entities.Deployable;
using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.NPC;

public class ActivateSpawnTableCommand : Command, ICommand
{
    private readonly ActivateSpawnTableCommandDef Params;

    public ActivateSpawnTableCommand(ActivateSpawnTableCommandDef par)
        : base(par)
    {
        Params = par;
    }

    /// <summary>
    ///     Spawns one group of the content spawn table this command activates next to the caster, they join its group and
    ///     become the targets. A lair has no group to join, its creatures come out as a group of their own. Which table a
    ///     command spawned was server data, the content says it with activated_by.
    /// </summary>
    public override void Execute(Context context, ref CommandResult result)
    {
        var table = context.Shard.SpawnTables.Values.FirstOrDefault(t => t.ActivatedBy?.Contains(Params.Id) == true);
        if (table == null || context.Self is not (CharacterEntity or DeployableEntity))
        {
            Logger.Debug("{Command} {CommandId} has no spawn table in the content, nothing spawns", nameof(ActivateSpawnTableCommand), Params.Id);
            result.SetPass();
            return;
        }

        var population = context.Shard.Population;
        foreach (var npc in context.Self is DeployableEntity lair ? population.SpawnFrom(table, lair) : population.SpawnFor(table, (CharacterEntity)context.Self))
        {
            context.Targets.Push(npc);
        }

        result.SetPass();
    }
}
