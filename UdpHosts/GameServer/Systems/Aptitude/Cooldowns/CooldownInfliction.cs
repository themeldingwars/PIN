using System;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Enums;
using Serilog;

namespace GameServer.Systems.Aptitude.Cooldowns;

public static class CooldownInfliction
{
    private static readonly ILogger _logger = Log.ForContext(typeof(CooldownInfliction));

    public static BaseAptitudeEntity Owner(Context context) => (context.Self ?? context.Initiator) as BaseAptitudeEntity;

    public static void Inflict(Context context, in Spec spec, string source, bool consumeRegisters = false)
    {
        if (Owner(context) is not { } owner)
        {
            return;
        }

        var now = context.CurrentTime;
        var abilityId = context.SourceAbilityId != 0 ? context.SourceAbilityId : context.AbilityId;
        var local = Scaled(context, spec.LocalCooldown, spec.DurationRegop);
        var category = Scaled(context, spec.CategoryCooldown, spec.DurationRegop);
        if (consumeRegisters)
        {
            AbilitySystem.ConsumeRegister(context, (Operand)spec.DurationRegop);
        }

        var localPrecool = (int)Scaled(context, spec.LocalPrecool, spec.PrecoolRegop);
        if (consumeRegisters)
        {
            AbilitySystem.ConsumeRegister(context, (Operand)spec.PrecoolRegop);
        }

        var categoryPrecool = (int)Scaled(context, spec.CategoryPrecool, spec.CategoryPrecoolRegop);
        if (consumeRegisters)
        {
            AbilitySystem.ConsumeRegister(context, (Operand)spec.CategoryPrecoolRegop);
        }

        var mainSlot = owner is CharacterEntity character ? character.MainAbilitySlotOf(abilityId) : -1;
        var flags = (byte)((spec.PreventReset ? CooldownFlags.PreventReset : 0) | (spec.MainSlot || mainSlot >= 0 ? CooldownFlags.MainSlot : 0));
        var scale = owner.CooldownScale;

        if (spec.LocalCooldown != 0)
        {
            owner.Cooldowns.InflictLocal(abilityId, now, local, localPrecool, flags, scale);
        }

        if (spec.CategoryCooldown != 0 && spec.Category != 0)
        {
            owner.Cooldowns.InflictCategory(spec.Category, now, category, categoryPrecool, flags, scale);
        }

        if (spec.GlobalCooldown != 0)
        {
            owner.Cooldowns.InflictGlobal(now, spec.GlobalCooldown);
        }

        if (mainSlot >= 0 && owner is CharacterEntity slotted)
        {
            var ready = Math.Max(owner.Cooldowns.LocalReady(abilityId), spec.Category != 0 ? owner.Cooldowns.CategoryReady(spec.Category) : 0);
            slotted.SetAbilitySlotCooldownEnd(mainSlot, ready);
        }

        if (owner is CharacterEntity { IsPlayerControlled: true })
        {
            _logger.Debug(
                "[Cooldown] {Entity} {Source} ability {AbilityId} slot {Slot}: local {Local}ms precool {LocalPrecool}, category {Category} {CategoryMs}ms precool {CategoryPrecool}, global {Global}ms, flags {Flags}, scale {Scale}, charges left {Charges}; now {State}",
                owner,
                source,
                abilityId,
                mainSlot,
                local,
                localPrecool,
                spec.Category,
                category,
                categoryPrecool,
                spec.GlobalCooldown,
                flags,
                scale,
                owner.Cooldowns.Charges(abilityId, now, localPrecool),
                owner.Cooldowns.Describe(now));
        }
    }

    private static uint Scaled(Context context, uint value, byte regop)
    {
        if (value == 0)
        {
            return 0;
        }

        var result = AbilitySystem.RegistryOp(context.Register, value, (Operand)regop);
        return result > 0 ? (uint)MathF.Round(result) : 0;
    }

    public readonly record struct Spec(
        uint LocalCooldown,
        uint LocalPrecool,
        uint CategoryCooldown,
        uint CategoryPrecool,
        uint Category,
        uint GlobalCooldown,
        byte DurationRegop,
        byte PrecoolRegop,
        byte CategoryPrecoolRegop,
        bool PreventReset,
        bool MainSlot);
}
