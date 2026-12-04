using AeroMessages.GSS.Character.Event;
using GameServer.Protocol;
using GameServer.StaticDB;

namespace GameServer.Entities.Character;

public sealed partial class CharacterEntity
{
    public const int MainAbilitySlotCount = 4;

    public int MainAbilitySlotOf(uint abilityId)
    {
        if (abilityId == 0 || CurrentLoadout == null)
        {
            return -1;
        }

        for (byte slot = 0; slot < MainAbilitySlotCount; slot++)
        {
            var moduleId = CurrentLoadout.GetAbilityModuleIdBySlotIndex(slot);
            if (moduleId != 0 && SDBInterface.GetAbilityModule(moduleId)?.AbilityChainId == abilityId)
            {
                return slot;
            }
        }

        return -1;
    }

    public bool IsMainSlotAbility(uint abilityId) => MainAbilitySlotOf(abilityId) >= 0;

    public void SetAbilitySlotCooldownEnd(int slot, uint end)
    {
        if (Character_CombatView == null)
        {
            return;
        }

        switch (slot)
        {
            case 0:
                Character_CombatView.AbilityCooldownEndMs_0Prop = end;
                break;
            case 1:
                Character_CombatView.AbilityCooldownEndMs_1Prop = end;
                break;
            case 2:
                Character_CombatView.AbilityCooldownEndMs_2Prop = end;
                break;
            case 3:
                Character_CombatView.AbilityCooldownEndMs_3Prop = end;
                break;
        }
    }

    public void RefreshAbilitySlotCooldownEnds()
    {
        for (byte slot = 0; slot < MainAbilitySlotCount; slot++)
        {
            var moduleId = CurrentLoadout?.GetAbilityModuleIdBySlotIndex(slot) ?? 0;
            var abilityId = moduleId == 0 ? 0 : SDBInterface.GetAbilityModule(moduleId)?.AbilityChainId ?? 0;
            SetAbilitySlotCooldownEnd(slot, abilityId == 0 ? Shard.CurrentTime : System.Math.Max(Shard.CurrentTime, Cooldowns.LocalReady(abilityId)));
        }
    }

    public void SendAbilityActivated(uint abilityId, uint time)
    {
        if (!IsPlayerControlled)
        {
            return;
        }

        Logger.Debug("[Cooldown] AbilityActivated {AbilityId} at {Time} for {Entity}, sent {State}", abilityId, time, this, Cooldowns.Describe(Shard.CurrentTime));
        Player.NetChannels[ChannelType.ReliableGss].SendMessage(
            new AbilityActivated
            {
                ActivatedAbilityId = abilityId,
                ActivatedTime = time,
                AbilityCooldownsData = Cooldowns.Snapshot(Shard.CurrentTime),
            },
            EntityId);
    }

    public void SendAbilityFailed(uint abilityId, uint errorCode)
    {
        if (!IsPlayerControlled)
        {
            return;
        }

        Logger.Debug("[Cooldown] AbilityFailed {AbilityId} ({ErrorCode}) for {Entity}, sent {State}", abilityId, errorCode, this, Cooldowns.Describe(Shard.CurrentTime));
        Player.NetChannels[ChannelType.ReliableGss].SendMessage(
            new AbilityFailed
            {
                FailedAbilityId = abilityId,
                ErrorCode = errorCode,
                AbilityCooldownsData = Cooldowns.Snapshot(Shard.CurrentTime),
            },
            EntityId);
    }

    public void SendAbilityCooldowns()
    {
        if (!IsPlayerControlled)
        {
            return;
        }

        Logger.Debug("[Cooldown] AbilityCooldowns for {Entity}, sent {State}", this, Cooldowns.Describe(Shard.CurrentTime));
        Player.NetChannels[ChannelType.ReliableGss].SendMessage(new AbilityCooldowns { Data = Cooldowns.Snapshot(Shard.CurrentTime) }, EntityId);
    }
}
