using AeroMessages.GSS;
using GameServer.Entities.Character;
using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.Hostility;

public class HostilityHackCommand : Command, ICommand
{
    private HostilityHackCommandDef Params;

    public HostilityHackCommand(HostilityHackCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.Self is not CharacterEntity character)
        {
            result.SetPass();
            return;
        }

        var info = character.HostilityInfo;
        if (!info.Flags.HasFlag(HostilityInfoData.HostilityFlags.Unk4) || (info.Unk4 & 1) == 0)
        {
            info.Flags |= HostilityInfoData.HostilityFlags.Unk4;
            info.Unk4 |= 1;
            character.SetHostilityInfo(info);
            context.CommandState[Id] = character;
        }

        result.SetPass();
    }

    public override void Reset(Context context)
    {
        if (!context.CommandState.Remove(Id, out var state) || state is not CharacterEntity character)
        {
            return;
        }

        var info = character.HostilityInfo;
        info.Unk4 = (byte)(info.Unk4 & ~1);
        if (info.Unk4 == 0)
        {
            info.Flags &= ~HostilityInfoData.HostilityFlags.Unk4;
        }

        character.SetHostilityInfo(info);
    }
}
