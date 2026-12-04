using GameServer.Entities.Character;
using GameServer.Enums;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Damage;

public class SetWeaponDamageTypeCommand : Command, ICommand
{
    private SetWeaponDamageTypeCommandDef Params;

    public SetWeaponDamageTypeCommand(SetWeaponDamageTypeCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.Self is CharacterEntity character && !context.CommandState.ContainsKey(Params.Id))
        {
            var bonus = AbilitySystem.RegistryOp(context.Register, Params.BonusAmt, (Operand)Params.BonusAmtRegop);
            var entry = new WeaponDamageType(Params.WeaponIndex, Params.DamageType, bonus);
            character.AddWeaponDamageType(entry);
            context.CommandState[Params.Id] = (character, entry);
        }

        result.SetPass();
    }

    public override void Reset(Context context)
    {
        if (context.CommandState.Remove(Params.Id, out var state) && state is (CharacterEntity character, WeaponDamageType entry))
        {
            character.RemoveWeaponDamageType(entry);
        }
    }
}
