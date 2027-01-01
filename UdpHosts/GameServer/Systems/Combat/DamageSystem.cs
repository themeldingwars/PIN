using System;
using System.Threading;
using AeroMessages.GSS.Character;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Entities.Deployable;
using GameServer.Entities.Thumper;
using GameServer.Enums;
using GameServer.StaticDB;
using GameServer.Systems.Aptitude;
using GameServer.Systems.Encounters.Encounters;
using GameServer.Systems.NpcDeath;
using GameServer.Systems.SystemEvents;
using Serilog;

namespace GameServer.Systems.Combat;

public class DamageSystem
{
    private static readonly ILogger _logger = Log.ForContext<DamageSystem>();

    private readonly IEventBus _eventBus;
    private readonly Shard _shard;
    private readonly INpcDeathRules _rules;

    public DamageSystem(IEventBus eventBus, Shard shard, INpcDeathRules rules)
    {
        _eventBus = eventBus;
        _shard = shard;
        _rules = rules;
    }

    public bool ApplyDamage(IEntity target, int amount, IEntity source = null, DamageInfo? damageInfo = null)
    {
        if (target == null || amount <= 0 || !CanTakeDamage(target))
        {
            return false;
        }

        DamageInfo info = damageInfo ?? new DamageInfo(amount, 0, false);

        if (target is CharacterEntity character)
        {
            ApplyDamageToCharacter(character, amount, source, info);
        }
        else if (target is DeployableEntity deployable)
        {
            ApplyDamageToDeployable(deployable, amount, source, info);
        }
        else if (target is ThumperEntity thumper)
        {
            ApplyDamageToThumper(thumper, amount, source);
        }
        else
        {
            _logger.Warning("ApplyDamage called on non-damageable entity {EntityId}, ignoring", target.EntityId);
            return false;
        }

        FireDamageTriggers(target, amount, source, info);
        _eventBus.Publish(new EntityDamagedEvent(target, amount, source));
        return true;
    }

    public int ApplyHeal(IEntity target, int amount, IEntity source = null)
    {
        var scale = 1f;
        if (source is BaseAptitudeEntity healer)
        {
            scale *= MathF.Max(0f, healer.GetCurrentStatModifierValue(AptitudeStat.HealingDealt));
        }

        if (target is BaseAptitudeEntity patient)
        {
            scale *= MathF.Max(0f, patient.GetCurrentStatModifierValue(AptitudeStat.HealingReceived));
        }

        amount = (int)MathF.Round(amount * scale);
        if (amount <= 0)
        {
            return 0;
        }

        int healed;
        if (target is CharacterEntity character)
        {
            healed = ApplyHealToCharacter(character, amount, source);
        }
        else if (target is DeployableEntity deployable)
        {
            healed = ApplyHealToDeployable(deployable, amount, source);
        }
        else if (target is ThumperEntity)
        {
            return 0;
        }
        else
        {
            _logger.Warning("ApplyHeal called on non-damageable entity {EntityId}, ignoring", target.EntityId);
            return 0;
        }

        if (source is CharacterEntity medic)
        {
            _shard.SuperCharge.OnHealDealt(medic, amount);
        }

        _shard.Abilities.FireAbilityTrigger(target.EntityId, AbilityTriggerEvent.HealingReceived, new AbilityTriggerArgs(source as IAptitudeTarget, amount));
        if (source != null && source.EntityId != target.EntityId)
        {
            _shard.Abilities.FireAbilityTrigger(source.EntityId, AbilityTriggerEvent.HealingDealt, new AbilityTriggerArgs(target as IAptitudeTarget, amount));
        }

        _eventBus.Publish(new EntityHealedEvent(target, amount, source));
        return healed;
    }

    public void Tick(double deltaTime, ulong currentTime, CancellationToken ct)
    {
    }

    private static bool CanTakeDamage(IEntity target)
    {
        return target switch
        {
            CharacterEntity character => character.CharacterState.State != CharacterStateData.CharacterStatus.Dead && character.CurrentHealth > 0,
            DeployableEntity deployable => !deployable.IsDead && deployable.CurrentHealth > 0,
            ThumperEntity thumper => thumper.CanTakeDamage,
            _ => false,
        };
    }

    private void FireDamageTriggers(IEntity target, int amount, IEntity source, DamageInfo info)
    {
        if (source is CharacterEntity { IsPlayerControlled: true } player && target is IAptitudeTarget victim && source.EntityId != target.EntityId)
        {
            _shard.Abilities.AcquireSin(player, victim);
        }

        var abilities = _shard.Abilities;
        abilities.FireAbilityTrigger(
            target.EntityId,
            AbilityTriggerEvent.DamageTaken,
            new AbilityTriggerArgs(source as IAptitudeTarget, amount, info.DamageType, info.Origin, info.Crit, info.HeadShot));
        if (source != null && source.EntityId != target.EntityId)
        {
            abilities.FireAbilityTrigger(
                source.EntityId,
                AbilityTriggerEvent.DamageDealt,
                new AbilityTriggerArgs(target as IAptitudeTarget, amount, info.DamageType, info.Origin, info.Crit, info.HeadShot));
        }
    }

    private void ApplyDamageToCharacter(CharacterEntity character, int amount, IEntity source, DamageInfo damageInfo)
    {
        int remaining = character.AbsorbAppendageDamage(amount, damageInfo.DamageType, damageInfo.HitMaterial);

        if (character.CurrentShields > 0)
        {
            int shieldAbsorb = int.Min(remaining, character.CurrentShields);
            character.SetCurrentShields(character.CurrentShields - shieldAbsorb);
            remaining -= shieldAbsorb;
        }

        if (remaining > 0)
        {
            var before = character.CurrentHealth;
            character.SetCurrentHealth(character.CurrentHealth - remaining);
            if (before > 0 && character.CurrentHealth <= 0)
            {
                _shard.Abilities.FireAbilityTrigger(character.EntityId, AbilityTriggerEvent.HealthAtZero, new AbilityTriggerArgs(source as IAptitudeTarget, remaining, damageInfo.DamageType, damageInfo.Origin, damageInfo.Crit, damageInfo.HeadShot));
            }
        }

        character.SetLastDamage(damageInfo);
    }

    private int ApplyHealToCharacter(CharacterEntity character, int amount, IEntity source)
    {
        var previous = character.CurrentHealth;
        character.SetCurrentHealth(character.CurrentHealth + amount);
        return character.CurrentHealth - previous;
    }

    private void ApplyDamageToDeployable(DeployableEntity deployable, int amount, IEntity source, DamageInfo damageInfo)
    {
        // Deployables without hit points (terminals, dropships, ...) can't be destroyed
        if (deployable.IsDead || deployable.MaxHealth <= 0)
        {
            return;
        }

        deployable.SetCurrentHealth(deployable.CurrentHealth - amount);
        RunHitAbility(deployable, source);

        // The hit ability may have destroyed or removed it already
        if (deployable.IsDead || !_shard.Entities.ContainsKey(deployable.EntityId))
        {
            return;
        }

        if (deployable.CurrentHealth > 0)
        {
            return;
        }

        deployable.MarkDead();
        _shard.EntityMan.DetachNpcGunner(deployable);
        _shard.EntityMan.EjectTurretPlayer(deployable.Turret);

        var deployableInfo = SDBInterface.GetDeployable(deployable.Type);
        uint gibsetId = deployableInfo?.GibsetId ?? 0;
        if (GibVisualsSelector.TrySelectGibVisualsId(gibsetId, damageInfo, deployable.MaxHealth, deployable.CurrentHealth, out uint gibVisualsId))
        {
            deployable.SetGibVisuals(gibVisualsId);
        }
        else
        {
            _logger.Debug("No gib visuals id available for {Name} gibset={GibsetId}, skipping gib visuals", deployable, gibsetId);
        }

        _logger.Information("{Name} destroyed", deployable);

        _eventBus.Publish(new DeployableDestroyedEvent(deployable, source));

        // The death ability carries what the SDB loot table doesn't, a surface deposit's crystite comes from its SpawnLoot
        if (deployableInfo?.DeathAbilityid is > 0 and var deathAbility)
        {
            var initiator = source as IAptitudeTarget ?? deployable;
            _shard.Abilities.HandleActivateAbility(_shard, initiator, deathAbility, _shard.CurrentTime, new AptitudeTargets(), self: deployable);
        }

        _shard.EntityMan.SetRemainingLifetime(deployable, (uint)_rules.DestroyedDeployableLingerMs);
    }

    private void ApplyDamageToThumper(ThumperEntity thumper, int amount, IEntity source)
    {
        thumper.SetCurrentHealth(thumper.CurrentHealth - Math.Min((uint)amount, thumper.CurrentHealth));

        if (thumper.CurrentHealth == 0 && thumper.Encounter?.Instance is Thumper encounter)
        {
            _logger.Information("{Name} destroyed by {Source}", thumper, source);
            encounter.OnDestroyed();
        }
    }

    // A deployable of the zone reacts to its first hit, e.g. a lair bursts open. Players' deployables are
    // left out until somebody looked at what their hit abilities do.
    private void RunHitAbility(DeployableEntity deployable, IEntity source)
    {
        if (deployable.WasHit || deployable.Owner != null || SDBInterface.GetDeployable(deployable.Type) is not { HitAbilityid: > 0 and var hitAbility })
        {
            return;
        }

        deployable.WasHit = true;
        deployable.FirstAttacker = source as CharacterEntity ?? (source as BaseAptitudeEntity)?.Owner;
        var targets = deployable.FirstAttacker is { } attacker ? new AptitudeTargets(attacker) : new AptitudeTargets();
        _shard.Abilities.HandleActivateAbility(_shard, deployable, hitAbility, _shard.CurrentTime, targets);
    }

    private int ApplyHealToDeployable(DeployableEntity deployable, int amount, IEntity source)
    {
        if (deployable.IsDead)
        {
            return 0;
        }

        var previous = deployable.CurrentHealth;
        deployable.SetCurrentHealth(deployable.CurrentHealth + amount);
        return deployable.CurrentHealth - previous;
    }
}
