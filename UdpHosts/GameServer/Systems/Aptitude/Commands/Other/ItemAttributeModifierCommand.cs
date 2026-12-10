using GameServer.Entities.Character;
using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.Other;

public class ItemAttributeModifierCommand : Command, ICommand
{
    private ItemAttributeModifierCommandDef Params;

    public ItemAttributeModifierCommand(ItemAttributeModifierCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (Params?.AttributeId is not { } attributeId || Params.Value is not { } value)
        {
            Logger.Warning("Don't know which item attribute to modify in {Command} {CommandId}", nameof(ItemAttributeModifierCommand), Params?.Id);
            result.SetPass();
            return;
        }

        context.ItemAttributeChangelist[attributeId] = (Params.Id, value);
        (context.Self as CharacterEntity)?.RefreshItemAttributeModifiers();
        result.SetPass();
    }

    public override void Reset(Context context)
    {
        if (Params?.AttributeId is { } attributeId && context.ItemAttributeChangelist.TryGetValue(attributeId, out var change) && change.SourceId == Params.Id)
        {
            context.ItemAttributeChangelist.Remove(attributeId);
            (context.Self as CharacterEntity)?.RefreshItemAttributeModifiers();
        }
    }
}
