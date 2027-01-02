using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using AeroMessages.GSS.Character;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.StaticDB;
using GameServer.Systems.Aptitude;
using GameServer.Systems.SystemEvents;
using Serilog;

namespace GameServer.Systems.CharacterLifecycle;

public class CharacterLifecycleService
{
    private static readonly ILogger Logger = Log.ForContext<CharacterLifecycleService>();

    private readonly IShard _shard;
    private readonly IEventBus _eventBus;
    private readonly ICharacterLifecycleRules _rules;
    private readonly IDictionary<ulong, LifecycleTracker> _trackers = new ConcurrentDictionary<ulong, LifecycleTracker>();

    public CharacterLifecycleService(IShard shard, IEventBus eventBus, ICharacterLifecycleRules rules)
    {
        _shard = shard;
        _eventBus = eventBus;
        _rules = rules;

        _eventBus.Subscribe<EntityDamagedEvent>(OnEntityDamaged);
    }

    public void OnCharacterCreated(CharacterEntity character)
    {
        if (!_trackers.ContainsKey(character.EntityId))
        {
            _trackers[character.EntityId] = new LifecycleTracker
            {
                State = CharacterLifecycleState.Living,
                BleedoutStartTime = 0,
                DeadStartTime = 0,
            };
        }
    }

    public void OnCharacterRemoved(CharacterEntity character)
    {
        _trackers.Remove(character.EntityId);
    }

    public CharacterLifecycleState GetState(CharacterEntity character)
    {
        if (_trackers.TryGetValue(character.EntityId, out var tracker))
        {
            return tracker.State;
        }

        return CharacterLifecycleState.Living;
    }

    public void Reset(CharacterEntity character)
    {
        ClearReviveInteraction(character);

        if (_trackers.TryGetValue(character.EntityId, out var tracker))
        {
            tracker.State = CharacterLifecycleState.Living;
            tracker.BleedoutStartTime = 0;
            tracker.DeadStartTime = 0;
            tracker.LastBleedoutDamage = 0;
        }
    }

    public void ForceBleedout(CharacterEntity character)
    {
        character.SetCurrentHealth(0);
        TransitionToBleedout(character);
    }

    public void OnDeathImmunityEnded(CharacterEntity character)
    {
        CheckHealthAtZero(character);
    }

    public void ForceDeath(CharacterEntity character)
    {
        character.SetCurrentHealth(0);
        TransitionToDead(character);
    }

    public bool TryRevive(CharacterEntity target, IEntity reviver = null, bool fullHealth = false)
    {
        if (!_trackers.TryGetValue(target.EntityId, out var tracker))
        {
            Logger.Warning("Cannot revive {Name}: no lifecycle tracker", target);
            return false;
        }

        if (tracker.State != CharacterLifecycleState.Bleedout)
        {
            Logger.Warning("Cannot revive {Name}: not in bleedout state, current state is {State}", target, tracker.State);
            return false;
        }

        tracker.State = CharacterLifecycleState.Living;
        tracker.BleedoutStartTime = 0;
        tracker.DeadStartTime = 0;

        ClearReviveInteraction(target);
        target.SetCharacterState(CharacterStateData.CharacterStatus.Living, target.Shard.CurrentTime);
        if (fullHealth)
        {
            target.SetCurrentHealth(target.MaxHealth.Value);
        }
        else
        {
            var healthShare = SDBInterface.GetConsoleVariableFloat("Revive.HealthPercent", 0.5f);
            var shieldShare = SDBInterface.GetConsoleVariableFloat("Revive.ShieldPercent", 0f);
            target.SetCurrentHealth(int.Max(1, (int)(target.MaxHealth.Value * healthShare)));
            target.SetCurrentShields((int)(target.MaxShields.Value * shieldShare));
        }

        if (reviver != null)
        {
            Logger.Information("{Name} revived by {Reviver}", target, reviver.ToString());
        }
        else
        {
            Logger.Information("{Name} revived.", target);
        }

        _eventBus.Publish(new CharacterRevivedEvent(target, reviver));
        return true;
    }

    public void Tick(double deltaTime, ulong currentTime, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return;
        }

        foreach (var kvp in _trackers)
        {
            var tracker = kvp.Value;
            if (tracker.State != CharacterLifecycleState.Bleedout)
            {
                continue;
            }

            if (!_shard.Entities.TryGetValue(kvp.Key, out var entity) || entity is not CharacterEntity character)
            {
                _trackers.Remove(kvp.Key);
                continue;
            }

            HandleBleedoutTick(tracker, character);
        }
    }

    private static void ClearReviveInteraction(CharacterEntity character)
    {
        if (character.Interaction?.Type == InteractionType.Revive)
        {
            character.Interaction = null;
        }
    }

    private void OnEntityDamaged(EntityDamagedEvent evt)
    {
        if (evt.Target is not CharacterEntity character)
        {
            return;
        }

        CheckHealthAtZero(character, evt.Source);
    }

    private void CheckHealthAtZero(CharacterEntity character, IEntity source = null)
    {
        if (character.HasCombatFlag(CombatFlag.ImmuneDeath))
        {
            return;
        }

        if (character.CurrentHealth <= 0)
        {
            if (_rules.BleedoutEnabled && _rules.CanBleedout(character))
            {
                TransitionToBleedout(character);
            }
            else
            {
                TransitionToDead(character, source);
            }
        }
    }

    private void TransitionToBleedout(CharacterEntity character)
    {
        if (!_trackers.TryGetValue(character.EntityId, out var tracker))
        {
            return;
        }

        if (tracker.State == CharacterLifecycleState.Bleedout)
        {
            return;
        }

        tracker.State = CharacterLifecycleState.Bleedout;
        tracker.BleedoutStartTime = character.Shard.CurrentTimeLong;

        character.SetCharacterState(CharacterStateData.CharacterStatus.Incapacitated, character.Shard.CurrentTime);

        if (character.IsPlayerControlled)
        {
            // Lets other players hold the interact key on them to get them back up
            character.Interaction = new InteractionComponent
            {
                Type = InteractionType.Revive,
                DurationMs = (uint)SDBInterface.GetConsoleVariableFloat("tweak.InteractReviveMs", 5000f),
            };
        }

        Logger.Information("{Name} entered bleedout", character);
        _eventBus.Publish(new CharacterEnteredBleedoutEvent(character, tracker.BleedoutStartTime + (ulong)_rules.BleedoutDurationMs));
    }

    private void TransitionToDead(CharacterEntity character, IEntity source = null)
    {
        if (!_trackers.TryGetValue(character.EntityId, out var tracker))
        {
            return;
        }

        if (tracker.State == CharacterLifecycleState.Dead)
        {
            return;
        }

        tracker.State = CharacterLifecycleState.Dead;
        tracker.DeadStartTime = character.Shard.CurrentTimeLong;

        ClearReviveInteraction(character);
        character.SetCharacterState(CharacterStateData.CharacterStatus.Dead, character.Shard.CurrentTime);
        character.Alive = false;

        Logger.Information("{Name} died", character);
        if (source != null && source.EntityId != character.EntityId)
        {
            _shard.Abilities.FireAbilityTrigger(source.EntityId, AbilityTriggerEvent.Kill, new AbilityTriggerArgs(character));
        }

        _eventBus.Publish(new CharacterDiedEvent(character, source));
    }

    private void HandleBleedoutTick(LifecycleTracker tracker, CharacterEntity character)
    {
        if (tracker.BleedoutStartTime == 0)
        {
            return;
        }

        ulong elapsed = character.Shard.CurrentTimeLong - tracker.BleedoutStartTime;

        if (elapsed >= (ulong)_rules.BleedoutDurationMs)
        {
            TransitionToDead(character);
            return;
        }

        if (tracker.LastBleedoutDamage == 0 ||
            character.Shard.CurrentTimeLong - tracker.LastBleedoutDamage >= (ulong)_rules.BleedoutDamageRateMs)
        {
            tracker.LastBleedoutDamage = character.Shard.CurrentTimeLong;
            character.SetCurrentHealth(character.CurrentHealth - _rules.BleedoutDamageAmount);
        }
    }

    private sealed class LifecycleTracker
    {
        public CharacterLifecycleState State;
        public ulong BleedoutStartTime;
        public ulong DeadStartTime;
        public ulong LastBleedoutDamage;
    }
}
