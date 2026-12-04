using CharacterCombatFlags = AeroMessages.GSS.Character.CombatFlagsData.CharacterCombatFlags;

namespace GameServer.Entities.Character;

public static class CombatFlag
{
    public const CharacterCombatFlags RestrictMovement = CharacterCombatFlags.restrict_movement;
    public const CharacterCombatFlags RestrictWeapon = CharacterCombatFlags.restrict_weapon;
    public const CharacterCombatFlags RemoveHitboxes = CharacterCombatFlags.remove_hitboxes;
    public const CharacterCombatFlags RestrictAbilities = CharacterCombatFlags.restrict_abilities;
    public const CharacterCombatFlags ImmuneDeath = CharacterCombatFlags.immune_death;
    public const CharacterCombatFlags ImmuneFalldamage = CharacterCombatFlags.immune_falldamage;
    public const CharacterCombatFlags RestrictSprint = CharacterCombatFlags.restrict_sprint;
    public const CharacterCombatFlags RestrictMelee = CharacterCombatFlags.restrict_melee;
    public const CharacterCombatFlags RestrictInteraction = CharacterCombatFlags.restrict_interaction;
    public const CharacterCombatFlags KnockDown = CharacterCombatFlags.knock_down;
    public const CharacterCombatFlags ImmunePhysics = CharacterCombatFlags.immune_physics;
    public const CharacterCombatFlags MoveThroughObjects = CharacterCombatFlags.move_through_objects;
    public const CharacterCombatFlags ReversedControls = CharacterCombatFlags.reversed_controls;
    public const CharacterCombatFlags RestrictStumble = CharacterCombatFlags.restrict_stumble;
}
