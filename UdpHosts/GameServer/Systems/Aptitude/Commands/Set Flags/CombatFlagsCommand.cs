using GameServer.Entities.Character;
using GameServer.StaticDB.Records.aptfs;
using CharacterCombatFlags = AeroMessages.GSS.Character.CombatFlagsData.CharacterCombatFlags;

namespace GameServer.Systems.Aptitude.Commands.SetFlags;

public class CombatFlagsCommand : Command, ICommand
{
    private CombatFlagsCommandDef Params;

    public CombatFlagsCommand(CombatFlagsCommandDef par)
: base(par)
    {
        Params = par;
        Flags = BuildFlags(par);
    }

    public CharacterCombatFlags Flags { get; }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.Self is CharacterEntity character)
        {
            context.CommandState[Id] = null;
            character.AddCombatFlags(context, Id, Flags);
        }
        else
        {
            Logger.Debug("{Command} {CommandId} has no character self ({Self}), flags {Flags} not applied", nameof(CombatFlagsCommand), Params.Id, context.Self, Flags);
        }

        result.SetPass();
    }

    public override void Reset(Context context)
    {
        if (context.CommandState.Remove(Id) && context.Self is CharacterEntity character)
        {
            character.RemoveCombatFlags(context, Id);
        }
    }

    private static CharacterCombatFlags BuildFlags(CombatFlagsCommandDef def)
    {
        CharacterCombatFlags flags = 0;
        Add(ref flags, def.RestrictWeapon, CombatFlag.RestrictWeapon);
        Add(ref flags, def.RestrictMelee, CombatFlag.RestrictMelee);
        Add(ref flags, def.RestrictAbilities, CombatFlag.RestrictAbilities);
        Add(ref flags, def.RestrictMovement, CombatFlag.RestrictMovement);
        Add(ref flags, def.RestrictSprint, CombatFlag.RestrictSprint);
        Add(ref flags, def.RestrictStumble, CombatFlag.RestrictStumble);
        Add(ref flags, def.ImmuneDeath, CombatFlag.ImmuneDeath);
        Add(ref flags, def.ImmuneFalldamage, CombatFlag.ImmuneFalldamage);
        Add(ref flags, def.RestrictInteraction, CombatFlag.RestrictInteraction);
        Add(ref flags, def.KnockDown, CombatFlag.KnockDown);
        Add(ref flags, def.ImmunePhysics, CombatFlag.ImmunePhysics);
        Add(ref flags, def.MoveThroughObjects, CombatFlag.MoveThroughObjects);
        Add(ref flags, def.RemoveHitboxes, CombatFlag.RemoveHitboxes);
        Add(ref flags, def.ReversedControls, CombatFlag.ReversedControls);
        return flags;
    }

    private static void Add(ref CharacterCombatFlags flags, byte param, CharacterCombatFlags flag)
    {
        if (param == 1)
        {
            flags |= flag;
        }
    }
}
