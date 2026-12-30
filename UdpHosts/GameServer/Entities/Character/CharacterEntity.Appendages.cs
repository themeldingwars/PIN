using System;
using AeroMessages.GSS;
using GameServer.StaticDB;
using GameServer.Systems.Aptitude;

namespace GameServer.Entities.Character;

public sealed partial class CharacterEntity
{
    public const int MaxAppendagePools = 10;

    private readonly AppendagePool[] _appendagePools = new AppendagePool[MaxAppendagePools];

    public bool HasAppendagePools => Array.Exists(_appendagePools, pool => pool != null);

    public AppendagePool GetAppendagePool(int index) => index is >= 0 and < MaxAppendagePools ? _appendagePools[index] : null;

    public void AddAppendagePool(AppendagePool pool)
    {
        var index = pool.PoolId != 0 ? Array.FindIndex(_appendagePools, existing => existing?.PoolId == pool.PoolId) : -1;
        if (index < 0)
        {
            index = Array.FindIndex(_appendagePools, existing => existing == null);
        }

        if (index < 0)
        {
            Logger.Warning("{Entity} has no free appendage slot for pool {CommandId}", this, pool.CommandId);
            return;
        }

        _appendagePools[index] = pool;
        SyncAppendagePool(index);
        Logger.Debug("{Entity} appendage {Index} {Hardpoint} from command {CommandId}: {Health} health, damage response {DamageResponse}", this, index, pool.Hardpoint, pool.CommandId, pool.MaxHealth, pool.DamageResponse);
    }

    public void RemoveAppendagePool(uint commandId)
    {
        for (var i = 0; i < MaxAppendagePools; i++)
        {
            if (_appendagePools[i]?.CommandId == commandId)
            {
                _appendagePools[i] = null;
                SyncAppendagePool(i);
            }
        }
    }

    public bool HasIntactArmor(uint hitMaterial)
    {
        return hitMaterial != 0 && HasAppendagePools && Array.Exists(_appendagePools, pool => pool is { IsArmor: true, Health: > 0 } && pool.HitMaterial == hitMaterial);
    }

    public int AbsorbAppendageDamage(int amount, byte damageType, uint hitMaterial)
    {
        if (amount <= 0 || !HasAppendagePools)
        {
            return amount;
        }

        var index = hitMaterial == 0 ? -1 : Array.FindIndex(_appendagePools, pool => pool is { IsArmor: true, Health: > 0 } && pool.HitMaterial == hitMaterial);
        if (index >= 0)
        {
            var pool = _appendagePools[index];
            var damage = (int)MathF.Round(amount * AppendageMultiplier(pool.DamageResponse, damageType));
            pool.Health = Math.Max(0, pool.Health - damage);
            SyncAppendagePool(index);
            if (pool.Health == 0)
            {
                DepleteAppendagePool(pool);
            }

            return 0;
        }

        // The body takes nothing while the shield holds, the hit that breaks it doesn't carry over either. The 1.6
        // replay only shows the boss's health standing still until the pool is at 0, what happened to the excess isn't
        // recorded.
        index = Array.FindIndex(_appendagePools, pool => pool is { IsShield: true, Health: > 0 });
        if (index >= 0)
        {
            var pool = _appendagePools[index];
            var damage = (int)MathF.Round(amount * AppendageMultiplier(pool.DamageResponse, damageType));
            pool.Health = Math.Max(0, pool.Health - damage);
            SyncAppendagePool(index);
            if (pool.Health == 0)
            {
                DepleteAppendagePool(pool);
            }

            return 0;
        }

        var body = Array.Find(_appendagePools, pool => pool is { MaxHealth: 0 } && pool.Hardpoint.Length == 0);
        return body == null ? amount : (int)MathF.Round(amount * AppendageMultiplier(body.DamageResponse, damageType));
    }

    private static float AppendageMultiplier(byte damageResponse, byte damageType)
    {
        return SDBInterface.GetDamageResponseDamageType(damageResponse, damageType)
               ?? SDBInterface.GetDamageResponse(damageResponse)?.DefaultMultiplier
               ?? 1f;
    }

    private void DepleteAppendagePool(AppendagePool pool)
    {
        if (pool.Source is not { } source || !AbilitySystem.IsActive(source))
        {
            return;
        }

        Logger.Debug("{Entity} appendage {Hardpoint} broke, applying {DepletedEffect} and removing {SourceEffect}", this, pool.Hardpoint, pool.DepletedEffect, source.Effect.Id);
        if (pool.DepletedEffect is { } depleted)
        {
            Shard.Abilities.DoApplyEffect(depleted, this, source.Context);
        }

        Shard.Abilities.DoRemoveEffect(source, Shard.CurrentTime);
    }

    private void SyncAppendagePool(int index)
    {
        if (Character_CombatView == null)
        {
            return;
        }

        var pool = _appendagePools[index];
        AppendageHealthPoolData? data = pool == null
            ? null
            : new AppendageHealthPoolData
            {
                Unk1 = (uint)pool.MaxHealth,
                Unk2 = pool.PoolId,
                Hardpoint = pool.Hardpoint,
                Unk4 = pool.DamageResponse,
            };
        byte pct = pool == null ? (byte)0 : pool.MaxHealth > 0 ? (byte)Math.Clamp((int)MathF.Ceiling(pool.Health * 100f / pool.MaxHealth), 0, 100) : (byte)100;
        typeof(AeroMessages.GSS.Character.View.CombatView).GetProperty($"AppendageHealthPools_{index}Prop")?.SetValue(Character_CombatView, data);
        typeof(AeroMessages.GSS.Character.View.CombatView).GetProperty($"AppendageHealthPct_{index}Prop")?.SetValue(Character_CombatView, pct);
    }
}
