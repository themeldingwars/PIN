using System;
using GameServer.Entities.Character;
using GameServer.Enums;
using GameServer.StaticDB;
using GameServer.StaticDB.Records.apt;

namespace GameServer.Systems.Aptitude.Commands.Register;

public class LoadRegisterFromLevelCommand : Command, ICommand
{
    private LoadRegisterFromLevelCommandDef Params;

    public LoadRegisterFromLevelCommand(LoadRegisterFromLevelCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if ((Params.FromInitiator == 1 ? context.Initiator : context.Self) is not CharacterEntity character)
        {
            result.SetFail();
            return;
        }

        context.Register = AbilitySystem.RegistryOp(context.Register, Value(character), (Operand)Params.Regop);
        result.SetPass();
    }

    public override void Reset(Context context)
    {
    }

    // LevelData picks what's loaded, like the 1962 client's tfLoadRegisterFromLevelCommand (0xEBEF90, read by the revival
    // fork): 0 the level, 1 and 2 MonsterScaling's health and damage at the effective level, 3 the effective level, anything
    // else 1. A monster's attacks do SetRegister, this with 2, then InflictDamage, the raw level would make them tickle.
    private float Value(CharacterEntity character)
    {
        var effective = Math.Max((byte)1, character.EffectiveLevel);
        return Params.LevelData switch
        {
            0 => character.Level,
            1 => SDBInterface.GetMonsterScaling(effective)?.Health ?? 0f,
            2 => SDBInterface.GetMonsterScaling(effective)?.Damage ?? 0f,
            3 => effective,
            _ => 1f,
        };
    }
}