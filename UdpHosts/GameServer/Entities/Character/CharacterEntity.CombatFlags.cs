using System.Collections.Generic;
using AeroMessages.GSS.Character;
using GameServer.Systems.Aptitude;
using CharacterCombatFlags = AeroMessages.GSS.Character.CombatFlagsData.CharacterCombatFlags;

namespace GameServer.Entities.Character;

public sealed partial class CharacterEntity
{
    private readonly Dictionary<(Context Source, uint CommandId), CharacterCombatFlags> _combatFlagLayers = [];

    public CharacterCombatFlags ActiveCombatFlags { get; private set; }

    public bool HasCombatFlag(CharacterCombatFlags flag)
    {
        return (ActiveCombatFlags & flag) != 0;
    }

    public void AddCombatFlags(Context source, uint commandId, CharacterCombatFlags flags)
    {
        _combatFlagLayers[(source, commandId)] = flags;
        RefreshCombatFlags();
    }

    public void RemoveCombatFlags(Context source, uint commandId)
    {
        if (_combatFlagLayers.Remove((source, commandId)))
        {
            RefreshCombatFlags();
        }
    }

    public void ClearCombatFlags()
    {
        _combatFlagLayers.Clear();
        RefreshCombatFlags();
    }

    private void RefreshCombatFlags()
    {
        CharacterCombatFlags combined = 0;
        foreach (var flags in _combatFlagLayers.Values)
        {
            combined |= flags;
        }

        var previous = ActiveCombatFlags;
        if (combined == previous)
        {
            return;
        }

        ActiveCombatFlags = combined;
        SetCombatFlags(new CombatFlagsData { Value = combined, Time = Shard.CurrentTime });

        if (((previous ^ combined) & CombatFlag.RemoveHitboxes) != 0)
        {
            Shard.Physics?.SetHitboxesRemoved(EntityId, (combined & CombatFlag.RemoveHitboxes) != 0);
        }

        if ((previous & CombatFlag.ImmuneDeath) != 0 && (combined & CombatFlag.ImmuneDeath) == 0)
        {
            Shard.CharacterLifecycle?.OnDeathImmunityEnded(this);
        }
    }
}
