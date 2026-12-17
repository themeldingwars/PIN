using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using AeroMessages.GSS;
using AeroMessages.GSS.Character.Command;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Entities.Deployable;
using GameServer.Entities.TinyObject;
using GameServer.Entities.Vehicle;
using GameServer.Enums;
using GameServer.StaticDB;
using GameServer.StaticDB.Records.aptfs;
using GameServer.StaticDB.Records.customdata;
using GameServer.Systems.Aptitude.NamedVars;
using Serilog;

namespace GameServer.Systems.Aptitude;

public class AbilitySystem
{
    public const uint SinAcquireDurationMs = 4000;
    private const float _proximitySlack = 5f;
    private const uint _proximityRetrySlackMs = 100;
    private const int _proximityHitsKept = 1000;

    private static readonly ILogger _logger = Log.ForContext<AbilitySystem>();
    private readonly Shard _shard;
    private readonly ulong _updateIntervalMs = 20;
    private readonly Dictionary<ulong, VehicleCalldownRequest> _playerVehicleCalldownRequests;
    private readonly Dictionary<ulong, DeployableCalldownRequest> _playerDeployableCalldownRequests;
    private readonly Dictionary<ulong, ResourceNodeBeaconCalldownRequest> _playerThumperCalldownRequests;
    private readonly ConcurrentDictionary<(ulong Source, uint Command, ulong Target), uint> _proximityHits = new();
    private readonly Dictionary<ulong, List<AbilityTriggerRegistration>> _abilityTriggers = new();
    private readonly HashSet<AbilityTriggerRegistration> _firingAbilityTriggers = new();
    private ulong _lastUpdate;

    public AbilitySystem(Shard shard)
    {
        _shard = shard;
        Factory = new Factory(shard);
        ConstantNamedVars = LoadConstantNamedVars();
        _playerVehicleCalldownRequests = [];
        _playerDeployableCalldownRequests = [];
        _playerThumperCalldownRequests = [];
    }

    public Factory Factory { get; }
    public NamedVar ConstantNamedVars { get; }

    public static bool IsSinVulnerable(IAptitudeTarget target)
    {
        return target switch
        {
            CharacterEntity character => !character.IsHidden && character.IsAlive,
            DeployableEntity deployable => !deployable.IsDead,
            VehicleEntity => true,
            _ => false,
        };
    }

    public static float ConsumingRegistryOp(Context context, float value, Operand op)
    {
        var result = RegistryOp(context.Register, value, op);
        ConsumeRegister(context, op);
        return result;
    }

    public static void ConsumeRegister(Context context, Operand op)
    {
        if (op is Operand.ADD_ALT or Operand.MULTIPLY_ALT && context.RegisterStack.TryPop(out var popped))
        {
            context.Register = popped;
        }
    }

    public static float RegistryOp(float first, float second, Operand op)
    {
        if (float.IsNaN(first))
        {
            return second;
        }

        switch (op)
        {
            case Operand.ASSIGN:
                return second;
            case Operand.ADD:
            case Operand.ADD_ALT:
                return second + first;
            case Operand.MULTIPLY:
            case Operand.MULTIPLY_ALT:
                return second * first;
            case Operand.EXPONENTIATE:
                _logger.Debug("Uncertain RegistryOp {op}. {second} ^ {first} = {result}", op, second, first, (float)Math.Pow(second, first));
                return (float)Math.Pow(second, first);
            case Operand.SUBTRACT:
                return second - first;
            case Operand.DIVIDE:
                return second / first;
            case Operand.MINIMUM:
                return (first <= second) ? first : second;
            case Operand.MAXIMUM:
                return (first >= second) ? first : second;
            default:
                _logger.Warning("Unknown RegistryOp {op}", op);
                return second;
        }
    }

    public static bool IsActive(EffectState state)
    {
        var self = state?.Context?.Self;
        if (self == null)
        {
            return false;
        }

        var active = self.GetActiveEffects();
        return state.Index < active.Count && ReferenceEquals(active[state.Index], state);
    }

    public AbilityTriggerRegistration RegisterAbilityTrigger(ulong entityId, RegisterAbilityTriggerCommandDef def, Context context)
    {
        var registration = new AbilityTriggerRegistration(entityId, def, context);
        lock (_abilityTriggers)
        {
            if (!_abilityTriggers.TryGetValue(entityId, out var registrations))
            {
                _abilityTriggers[entityId] = registrations = [];
            }

            registrations.Add(registration);
        }

        return registration;
    }

    public void UnregisterAbilityTrigger(AbilityTriggerRegistration registration)
    {
        lock (_abilityTriggers)
        {
            if (_abilityTriggers.TryGetValue(registration.EntityId, out var registrations)
                && registrations.Remove(registration)
                && registrations.Count == 0)
            {
                _abilityTriggers.Remove(registration.EntityId);
            }
        }
    }

    public void ClearAbilityTriggers(ulong entityId)
    {
        lock (_abilityTriggers)
        {
            _abilityTriggers.Remove(entityId);
        }
    }

    public void FireAbilityTrigger(ulong entityId, AbilityTriggerEvent triggerEvent, AbilityTriggerArgs args = default)
    {
        List<AbilityTriggerRegistration> matching;
        lock (_abilityTriggers)
        {
            if (!_abilityTriggers.TryGetValue(entityId, out var registrations))
            {
                return;
            }

            matching = registrations.Where(r => r.Matches(triggerEvent, args) && !_firingAbilityTriggers.Contains(r)).ToList();
            foreach (var registration in matching)
            {
                _firingAbilityTriggers.Add(registration);
            }
        }

        foreach (var registration in matching)
        {
            try
            {
                RunAbilityTrigger(registration, triggerEvent, args);
            }
            finally
            {
                lock (_abilityTriggers)
                {
                    _firingAbilityTriggers.Remove(registration);
                }
            }
        }
    }

    public bool AcquireSin(IAptitudeTarget acquirer, IAptitudeTarget target, uint durationMs = SinAcquireDurationMs)
    {
        if (acquirer is not IEntity source || target is not BaseAptitudeEntity entity || !IsSinVulnerable(target))
        {
            return false;
        }

        var hostility = source.HostilityInfo;
        return entity.AcquireSin(hostility.FactionId, hostility.TeamId, _shard.CurrentTime + durationMs);
    }

    public void Tick(double deltaTime, ulong currentTime, CancellationToken ct)
    {
        if (currentTime > _lastUpdate + _updateIntervalMs)
        {
            _lastUpdate = currentTime;
            foreach (var entity in _shard.Entities.Values)
            {
                if (entity is IAptitudeTarget target)
                {
                    ProcessTarget(target, currentTime);
                }
            }
        }
    }

    public void ProcessTarget(IAptitudeTarget entity, ulong currentTime)
    {
        var now = unchecked((uint)currentTime);
        foreach (var activeEffect in entity.GetActiveEffects())
        {
            // Skips effects that an earlier effect of this pass removed
            if (activeEffect != null
                && (activeEffect.Effect.UpdateChain != null || activeEffect.Effect.DurationChain != null)
                && ReferenceEquals(entity.GetActiveEffects()[activeEffect.Index], activeEffect))
            {
                ProcessEffect(activeEffect, now);
            }
        }

        if (entity is CharacterEntity character)
        {
            character.RerunDefaultAbilities(now);
            character.TickHealthRegen(now);
        }

        if (entity is BaseAptitudeEntity aptitudeEntity)
        {
            aptitudeEntity.TickSin(now);
            aptitudeEntity.FlushUiNamedVariables();
            CancelRemovedEffects(aptitudeEntity);
        }
    }

    public EffectState DoApplyEffect(uint effectId, IAptitudeTarget target, Context context, bool inheritInitPose = false, float? sourceRegister = null)
    {
        if (effectId == 0)
        {
            return null;
        }

        var applyContext = Context.CopyContext(context);
        applyContext.Self = target;
        applyContext.InitTime = context.CurrentTime;
        applyContext.CurrentTime = context.CurrentTime;
        applyContext.SnapshotInitPose();
        if (inheritInitPose)
        {
            applyContext.InitBodyPosition = context.InitBodyPosition;
            applyContext.InitAimOrigin = context.InitAimOrigin;
        }

        applyContext.EnergyConsumedTime = context.CurrentTime;
        applyContext.HasEnergyConsumedTime = true;
        applyContext.ExecutionHint = ExecutionHint.ApplyEffect;
        applyContext.IsEffectContext = true;

        if (applyContext.ScaleMultiplier == 0f)
        {
            applyContext.ScaleMultiplier = 1.0f;
        }

        var effect = Factory.LoadEffect(effectId);

        // TODO: Decouple effect storage from fields so that hidden effects can be added without using a network field
        /*
        if (effect.Data.Hidden == 0)
        {

        }
        */
        var effectState = target.AddEffect(effect, applyContext, ApplyMoreData(applyContext, sourceRegister ?? context.Register, inheritInitPose));

        if (effectState.MaxStacksExceeded)
        {
            _logger.Debug(
                "Effect {EffectId} on {Target} is already at its {MaxStacks} stacks, so this application is dropped",
                effectId,
                target,
                effect.MaxStackCount);
            return null;
        }

        var applyResult = new CommandResult { Success = true };
        if (effect.ApplyChain != null)
        {
            effect.ApplyChain.Execute(applyContext, ref applyResult);
            applyContext.ResetFlags |= ResetFlags.Apply;
            applyContext.PreviousResult = applyResult;
        }

        FireEffectTagTriggers(target, effectId, false, applyContext);

        if (applyContext.StatChangelist.Count > 0 && effect.DurationChain == null)
        {
            _logger.Debug(
                "Effect {EffectId} on {Target} holds stat modifiers {Stats} and has no duration chain, so nothing expires it",
                effectId,
                target,
                string.Join(", ", applyContext.StatChangelist.Keys));
        }

        return effectState;
    }

    public void DoRemoveEffect(EffectState activeEffect, uint time)
    {
        if (!IsActive(activeEffect))
        {
            return;
        }

        activeEffect.Context.ExecutionHint = ExecutionHint.RemoveEffect;
        activeEffect.Context.CurrentTime = time;
        activeEffect.Context.Self.ClearEffect(activeEffect);
        var context = activeEffect.Context;
        var removeResult = new CommandResult { Success = true };

        if (activeEffect.Effect.RemoveChain != null)
        {
            activeEffect.Effect.RemoveChain.Execute(context, ref removeResult);
            context.ResetFlags |= ResetFlags.Remove;
        }

        if (activeEffect.Effect.ApplyChain != null)
        {
            activeEffect.Effect.ApplyChain.Reset(context);
            context.ResetFlags &= ~ResetFlags.Apply;
        }

        if (activeEffect.Effect.UpdateChain != null)
        {
            ResetUpdateChain(activeEffect);
            context.ResetFlags &= ~ResetFlags.Update;
        }

        (context.Self as BaseAptitudeEntity)?.RemovedEffects.Add(activeEffect);
        FireEffectTagTriggers(context.Self, activeEffect.Effect.Id, true, context);
    }

    public void DoRemoveEffect(IAptitudeTarget entity, uint effectId, uint time)
    {
        foreach (var activeEffect in entity.GetActiveEffects())
        {
            if (activeEffect?.Effect.Id == effectId)
            {
                DoRemoveEffect(activeEffect, time);
            }
        }
    }

    public void ResetAbility(Context context, uint chainId)
    {
        if (!context.ResetFlags.HasFlag(ResetFlags.Apply) || chainId == 0)
        {
            return;
        }

        context.Targets = new AptitudeTargets();
        context.FormerTargets = new AptitudeTargets();
        context.TargetStack = new();
        Factory.LoadChain(chainId).Reset(context);
        context.ResetFlags &= ~ResetFlags.Apply;
    }

    public void RemoveAllActiveEffects(IAptitudeTarget target)
    {
        if (target is CharacterEntity { InteractionTarget: not null, InteractionExecutionId: not null } character)
        {
            HandleDeactivateAbility(character, character.InteractionExecutionId.Value);
        }

        var removed = 0;

        // GetActiveEffects hands out a copy of the slots, so effects can be removed while walking the list.
        foreach (var effectState in target.GetActiveEffects())
        {
            if (effectState != null)
            {
                DoRemoveEffect(effectState, _shard.CurrentTime);
                removed++;
            }
        }

        _logger.Debug("RemoveAllActiveEffects: removed {RemovedCount} active effects from {Target}", removed, target);
    }

    public VehicleCalldownRequest TryConsumeVehicleCalldownRequest(ulong entityId)
    {
        return _playerVehicleCalldownRequests.Remove(entityId, out var result) ? result : null;
    }

    public DeployableCalldownRequest TryConsumeDeployableCalldownRequest(ulong entityId)
    {
        return _playerDeployableCalldownRequests.Remove(entityId, out var result) ? result : null;
    }

    public ResourceNodeBeaconCalldownRequest TryConsumeResourceNodeBeaconCalldownRequest(ulong entityId)
    {
        return _playerThumperCalldownRequests.Remove(entityId, out var result) ? result : null;
    }

    public void HandleVehicleCalldownRequest(ulong entityId, VehicleCalldownRequest request)
    {
        if (_playerVehicleCalldownRequests.ContainsKey(entityId))
        {
            _logger.Information("Discarded an unconsumed vehicle calldown request for {entityId}", entityId);
            _playerVehicleCalldownRequests.Remove(entityId);
        }

        _playerVehicleCalldownRequests.Add(entityId, request);
    }

    public void HandleDeployableCalldownRequest(ulong entityId, DeployableCalldownRequest request)
    {
        if (_playerDeployableCalldownRequests.ContainsKey(entityId))
        {
            _logger.Information("Discarded an unconsumed deployable calldown request for {entityId}", entityId);
            _playerDeployableCalldownRequests.Remove(entityId);
        }

        _playerDeployableCalldownRequests.Add(entityId, request);
    }

    public void HandleResourceNodeBeaconCalldownRequest(ulong entityId, ResourceNodeBeaconCalldownRequest request)
    {
        if (_playerThumperCalldownRequests.ContainsKey(entityId))
        {
            _logger.Information("Discarded an unconsumed thumper calldown request for {entityId}", entityId);
            _playerThumperCalldownRequests.Remove(entityId);
        }

        _playerThumperCalldownRequests.Add(entityId, request);
    }

    public void HandleProximityAbilitySuccess(IShard shard, IAptitudeTarget source, uint commandId, uint time, IEnumerable<IAptitudeTarget> reported, bool local, Guid? executionId = null)
    {
        var execId = executionId ?? Guid.NewGuid();
        using var logContext = Serilog.Context.LogContext.PushProperty("ExecutionId", execId);

        var commandDef = SDBInterface.GetRegisterClientProximityCommandDef(commandId);
        if (source == null || commandDef == null)
        {
            _logger.Debug("Proximity hit of command {CommandId} from {Source} ignored, the source or the command is unknown", commandId, source);
            return;
        }

        var initiator = source;
        var reportedTargets = reported.ToList();
        if (source is CharacterEntity container
            && _shard.Entities.Values.OfType<TinyObjectEntity>()
                .Where(tiny => tiny.Container == container && tiny.ProximityCommands.Contains(commandId))
                .MinBy(tiny => reportedTargets.Count == 0 ? 0f : reportedTargets.Min(target => Vector3.DistanceSquared(tiny.Position, target.Position))) is { } tinyObject)
        {
            source = tinyObject;
        }

        var accepted = reportedTargets.Where(target => IsProximityHit(source, commandDef, target)).ToList();
        if (commandDef.MaxTargets > 0)
        {
            accepted = accepted.Take((int)commandDef.MaxTargets).ToList();
        }

        _logger.Information(
            "Proximity hit ({Kind}) Source {Source}, Command {CommandId}, Time {Time}, {Accepted} of the reported targets accepted",
            local ? "local" : "remote",
            source,
            commandId,
            time,
            accepted.Count);
        if (accepted.Count == 0)
        {
            return;
        }

        foreach (var target in accepted)
        {
            _proximityHits[(source.EntityId, commandId, target.EntityId)] = _shard.CurrentTime;
        }

        var targets = new AptitudeTargets(accepted.ToArray());

        if (commandDef.AbilityId != 0)
        {
            if (ReferenceEquals(source, initiator))
            {
                HandleActivateAbility(shard, source, commandDef.AbilityId, time, targets, execId);
            }
            else
            {
                HandleActivateAbility(shard, initiator, commandDef.AbilityId, time, targets, execId, source.Position, source);
            }
        }

        if (commandDef.Chain != 0)
        {
            var chain = Factory.LoadChain(commandDef.Chain);
            var localProxResult = new CommandResult { Success = true };
            var context = new Context(shard, initiator, source)
            {
                InitPosition = source.Position,
                ExecutionId = execId,
                ChainId = commandDef.Chain,
                Targets = targets,
                InitTime = time,
                CurrentTime = time,
                ExecutionHint = ExecutionHint.Proximity
            };

            context.SnapshotInitPose();
            chain.Execute(context, ref localProxResult);
        }
    }

    public Context HandleActivateAbility(IShard shard, IAptitudeTarget initiator, uint abilityId, uint activationTime, AptitudeTargets targets, Guid? executionId = null, Vector3? initPosition = null, IAptitudeTarget self = null, Action<Context> initiate = null)
    {
        var execId = executionId ?? Guid.NewGuid();
        using var logContext = Serilog.Context.LogContext.PushProperty("ExecutionId", execId);
        var abilityData = SDBInterface.GetAbilityData(abilityId);
        if (abilityData == null)
        {
            _logger.Warning("HandleActivateAbility: Ability {AbilityId} has no AbilityData, skipping", abilityId);
            return null;
        }

        var chainId = abilityData.Chain;
        if (chainId == 0)
        {
            return null;
        }

        _logger.Information("HandleActivateAbility: Ability {AbilityId} starting Chain {ChainId}", abilityId, chainId);

        var context = new Context(shard, initiator, self)
        {
            ExecutionId = execId,
            ChainId = chainId,
            AbilityId = abilityId,
            SourceAbilityId = abilityId,
            Targets = targets,
            CurrentTime = activationTime,
            ExecutionHint = ExecutionHint.Ability
        };
        if (initPosition.HasValue)
        {
            context.InitPosition = initPosition.Value;
        }

        if (!ReferenceEquals(context.Self, initiator))
        {
            context.SnapshotInitPose();
        }

        initiate?.Invoke(context);

        RunAbility(context);
        return context;
    }

    public void RunAbility(Context context)
    {
        var abilityResult = new CommandResult { Success = true };
        Factory.LoadChain(context.ChainId).Execute(context, ref abilityResult);
        if (!abilityResult.Yield)
        {
            context.ResetFlags |= ResetFlags.Apply;
        }

        context.PreviousResult = abilityResult;
    }

    public void RerunAbility(Context context, uint now)
    {
        if (!context.PreviousResult.Yield || ShardTime.Before(now, context.NextProcessTime))
        {
            return;
        }

        using var logContext = Serilog.Context.LogContext.PushProperty("ExecutionId", context.ExecutionId);
        context.CurrentTime = now;
        RunAbility(context);
    }

    public Context HandleActivateAbility(IShard shard, IAptitudeTarget initiator, uint abilityId)
    {
        return HandleActivateAbility(shard, initiator, abilityId, _shard.CurrentTime, new AptitudeTargets());
    }

    public void HandleTargetAbility()
    {
        throw new NotImplementedException();
    }

    public void HandleDeactivateAbility(IAptitudeTarget target, Guid executionId)
    {
        // Tear down a held interaction when its activation input is released. Tap / buff abilities are left
        // alone: the effects they applied keep their own duration and must not be stripped on key release.
        if (target is CharacterEntity { InteractionTarget: not null } character && character.InteractionExecutionId == executionId)
        {
            _logger.Information("HandleDeactivateAbility: ending interaction execution {ExecutionId} for {Target}", executionId, target);

            // Effects applied during the interaction chain share its ExecutionId (ImpactApplyEffectCommand /
            // Context.CopyContext preserve it), so removing them by id cleanly tears down the interaction.
            foreach (var effectState in target.GetActiveEffects())
            {
                if (effectState?.Context != null && effectState.Context.ExecutionId == executionId)
                {
                    DoRemoveEffect(effectState, _shard.CurrentTime);
                }
            }

            character.SetInteractionTarget(null);
        }
    }

    public void HandleActivateConsumable()
    {
        throw new NotImplementedException();
    }

    private static StatusEffectMoreData? ApplyMoreData(Context applied, float register, bool inheritInitPose)
    {
        if (applied.Targets.Count == 0 && applied.DamagePoints == 0 && register == Context.DefaultRegister && !inheritInitPose)
        {
            return null;
        }

        return new StatusEffectMoreData
        {
            Entities = applied.Targets.Select(target => target.AeroEntityId).ToArray(),
            Unk1 = (sbyte)(inheritInitPose ? 1 : 0),
            Unk2 = inheritInitPose ? applied.InitBodyPosition : Vector3.Zero,
            Unk3 = inheritInitPose ? applied.InitAimOrigin : Vector3.Zero,
            Unk4 = applied.DamagePoints,
            Float1 = 1f,
            Float2 = register
        };
    }

    private static NamedVar LoadConstantNamedVars()
    {
        var store = new Dictionary<uint, float>();
        foreach (var constant in SDBInterface.GetNamedVarConstants())
        {
            var key = NamedVarKey.FromTypeId(constant.NamedvarType);
            if (store.ContainsKey(key.ToStoreKey()))
            {
                _logger.Warning("Constant named var {Type} has more than one row, keeping {Value}", constant.NamedvarType, store[key.ToStoreKey()]);
                continue;
            }

            store[key.ToStoreKey()] = constant.NamedvarValue;
        }

        return NamedVar.ReadOnly("apt::NamedVarConstants", store);
    }

    private static uint FirstProcessBase(Context context, Effect effect, uint initTime, uint now)
    {
        var frequency = effect.UpdateFrequency;
        var self = context.Self.AeroEntityId.Backing;
        var seed = (uint)(self >> 32) ^ effect.Id ^ (uint)self;
        var processBase = unchecked(initTime + (PRNG.PRNG.UInt(seed) % frequency) - frequency);
        context.NextProcessTime = unchecked(now - ((now - processBase) % frequency) + frequency);
        return processBase;
    }

    private void RunAbilityTrigger(AbilityTriggerRegistration registration, AbilityTriggerEvent triggerEvent, AbilityTriggerArgs args)
    {
        var owner = registration.Context.Self;
        var def = registration.Def;
        _logger.Debug(
            "Ability trigger {Event} on {EntityId}: command {CommandId} runs {Target}",
            triggerEvent,
            registration.EntityId,
            def.Id,
            def.Ability is { } id ? $"ability {id}" : $"chain {def.Chain}");

        if (def.Chain is { } chainId && Factory.LoadChain(chainId) is { } chain)
        {
            registration.Context.CurrentTime = _shard.CurrentTime;
            registration.Context.Trigger = args;
            var previousTargets = registration.Context.Targets;
            if (args.Other != null)
            {
                registration.Context.Targets = new AptitudeTargets(args.Other);
            }

            var chainResult = new CommandResult { Success = true };
            chain.Execute(registration.Context, ref chainResult);
            registration.Context.Targets = previousTargets;
        }

        if (def.Ability is { } abilityId)
        {
            var targets = args.Other != null ? new AptitudeTargets(args.Other) : new AptitudeTargets();
            HandleActivateAbility(
                _shard,
                owner,
                abilityId,
                _shard.CurrentTime,
                targets,
                self: owner,
                initiate: context =>
                {
                    context.Register = args.Amount;
                    context.Trigger = args;
                    context.DamagePoints = (int)args.Amount;
                    context.DamageType = args.DamageType;
                    context.Critical = args.Critical;
                });
        }
    }

    private bool IsProximityHit(IAptitudeTarget source, RegisterClientProximityCommandDef commandDef, IAptitudeTarget target)
    {
        // With a radius regop the radius comes from a register this report doesn't carry
        if (commandDef.RadiusRegop == 0 && Vector3.Distance(source.Position, target.Position) > commandDef.Radius + _proximitySlack)
        {
            return false;
        }

        if (_proximityHits.Count > _proximityHitsKept)
        {
            foreach (var (key, hitAt) in _proximityHits)
            {
                if (ShardTime.Since(_shard.CurrentTime, hitAt) > 60_000)
                {
                    _proximityHits.TryRemove(key, out _);
                }
            }
        }

        return commandDef.RetryInterval <= _proximityRetrySlackMs
               || !_proximityHits.TryGetValue((source.EntityId, commandDef.Id, target.EntityId), out var lastHit)
               || ShardTime.Since(_shard.CurrentTime, lastHit) >= commandDef.RetryInterval - _proximityRetrySlackMs;
    }

    private void CancelRemovedEffects(BaseAptitudeEntity entity)
    {
        if (entity.RemovedEffects.Count == 0)
        {
            return;
        }

        List<EffectState> removedEffects = [.. entity.RemovedEffects];
        entity.RemovedEffects.Clear();

        foreach (var removed in removedEffects)
        {
            var context = removed.Context;
            if (removed.Effect.ApplyChain != null && context.ResetFlags.HasFlag(ResetFlags.Apply))
            {
                removed.Effect.ApplyChain.Reset(context);
                context.ResetFlags &= ~ResetFlags.Apply;
            }

            if (removed.Effect.UpdateChain != null && context.ResetFlags.HasFlag(ResetFlags.Update))
            {
                ResetUpdateChain(removed);
            }

            if (removed.Effect.RemoveChain != null && context.ResetFlags.HasFlag(ResetFlags.Remove))
            {
                removed.Effect.RemoveChain.Reset(context);
                context.ResetFlags &= ~ResetFlags.Remove;
            }
        }
    }

    private void FireEffectTagTriggers(IAptitudeTarget target, uint effectId, bool removed, Context context)
    {
        if (target is not BaseAptitudeEntity { EffectTagTriggers.Count: > 0 } entity)
        {
            return;
        }

        foreach (var trigger in entity.EffectTagTriggers.ToList())
        {
            if (trigger.OnRemoved != removed || SDBInterface.GetStatusEffectTag(trigger.TagId)?.Contains(effectId) != true)
            {
                continue;
            }

            if (trigger.RemoveEffectId is { } remove)
            {
                DoRemoveEffect(target, remove, context.CurrentTime);
            }

            // A health station gets its pickup back from its cooldown effect too, and the replays show it only once
            if (trigger.ApplyEffectId is { } apply && !target.GetActiveEffects().Any(active => active?.Effect.Id == apply))
            {
                DoApplyEffect(apply, target, context);
            }
        }
    }

    private void ResetUpdateChain(EffectState state)
    {
        var wasUpdate = state.Context.IsUpdate;
        state.Context.IsUpdate = true;
        state.Effect.UpdateChain.Reset(state.Context);
        state.Context.IsUpdate = wasUpdate;
    }

    private void ProcessEffect(EffectState state, uint now)
    {
        var effect = state.Effect;
        var context = state.Context;
        var initTime = context.InitTime ?? now;

        var time = now;
        var frequency = effect.UpdateFrequency;
        if (frequency != 0)
        {
            context.ProcessBase ??= FirstProcessBase(context, effect, initTime, now);
            if (ShardTime.Before(now, context.NextProcessTime))
            {
                return;
            }

            time = now - ((now - context.ProcessBase.Value) % frequency);
            context.NextProcessTime = time + frequency;
        }

        context.CurrentTime = time;
        if (ShardTime.Before(time, initTime))
        {
            return;
        }

        if (effect.UpdateChain != null)
        {
            context.ExecutionHint = ExecutionHint.UpdateEffect;
            var updateResult = new CommandResult { Success = true };
            var wasUpdate = context.IsUpdate;
            context.IsUpdate = true;
            effect.UpdateChain.Execute(context, ref updateResult);
            context.ResetFlags |= ResetFlags.Update;
            if (!updateResult.Yield)
            {
                context.FormerTargets = new AptitudeTargets(context.Targets);
            }

            context.PreviousResult = updateResult;
            context.IsUpdate = wasUpdate;
        }

        var remove = context.PreviousResult.Halt;
        if (!remove && effect.DurationChain != null && !context.PreviousResult.Yield)
        {
            context.ExecutionHint = ExecutionHint.DurationEffect;
            var durationResult = new CommandResult { Success = true };
            effect.DurationChain.Execute(context, ref durationResult);
            context.PreviousResult = durationResult;
            remove = !durationResult.Success;
        }

        if (remove)
        {
            DoRemoveEffect(state, context.CurrentTime);
        }
    }
}