using GameServer.Entities.Character;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Other;

public class SlotAmmoCommand : Command, ICommand
{
    private SlotAmmoCommandDef Params;

    public SlotAmmoCommand(SlotAmmoCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.Self is not CharacterEntity character || Params.AmmoType == 0 || Params.TargetWeaponSlot == 0)
        {
            result.SetPass();
            return;
        }

        Reset(context);
        var ammoOverride = new CharacterEntity.AmmoOverride(
            (byte)(Params.TargetWeaponSlot - 1),
            Params.AltWeapon,
            (ushort)Params.AmmoType,
            (ushort)Params.ReplaceAmmoType,
            Params.WeaponDamageMult,
            Params.WeaponDamageAdd);
        character.AddAmmoOverride(ammoOverride);
        context.CommandState[Id] = (character, ammoOverride);
        result.SetPass();
    }

    public override void Reset(Context context)
    {
        if (context.CommandState.Remove(Id, out var state) && state is (CharacterEntity character, CharacterEntity.AmmoOverride ammoOverride))
        {
            character.RemoveAmmoOverride(ammoOverride);
        }
    }
}
