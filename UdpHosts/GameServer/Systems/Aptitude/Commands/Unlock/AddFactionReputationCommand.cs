using GameServer.Entities.Character;
using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.Unlock;

/// <summary>
///     The reputation items, e.g. the Kisuton Commendation: uses the item up and adds standing with its faction.
/// </summary>
public class AddFactionReputationCommand : Command, ICommand
{
    private AddFactionReputationCommandDef Params;

    public AddFactionReputationCommand(AddFactionReputationCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (Params.FactionId == 0 || Params.Amount == 0 || context.Self is not CharacterEntity { IsPlayerControlled: true, Player: { } player })
        {
            result.SetPass();
            return;
        }

        // The client names the item it uses, so it has to be in the bag
        if (context.ItemSdbId == 0 || !player.Inventory.ConsumeItem(context.ItemSdbId))
        {
            result.SetFail();
            return;
        }

        context.Shard.Reputation.Add(player, Params.FactionId, (int)Params.Amount);
        result.SetPass();
    }

    public override void Reset(Context context)
    {
    }
}
