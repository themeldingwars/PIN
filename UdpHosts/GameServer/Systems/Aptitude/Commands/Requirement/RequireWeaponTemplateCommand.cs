using GameServer.Entities.Character;
using GameServer.StaticDB;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Requirement;

public class RequireWeaponTemplateCommand : Command, ICommand
{
    private RequireWeaponTemplateCommandDef Params;

    public RequireWeaponTemplateCommand(RequireWeaponTemplateCommandDef par)
        : base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.InitTime is null || context.Self is not CharacterEntity character)
        {
            result.SetFail();
            return;
        }

        uint weaponId = character.GetWeaponDetails(0)?.WeaponId ?? 0;
        uint templateId = weaponId == 0 ? 0 : SDBInterface.GetWeapon(weaponId)?.WeaponTypeId ?? 0;

        if ((templateId == Params.WeaponTemplateId) != (Params.Negate != 0))
        {
            result.SetPass();
        }
        else
        {
            result.SetFail();
        }
    }

    public override void Reset(Context context)
    {
        return;
    }
}
