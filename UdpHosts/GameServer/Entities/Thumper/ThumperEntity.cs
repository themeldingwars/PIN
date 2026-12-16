using System;
using System.Numerics;
using AeroMessages.Common;
using AeroMessages.GSS;
using AeroMessages.GSS.ResourceNode.View;
using GameServer.Entities.Character;
using GameServer.Enums;
using GameServer.StaticDB.Records.aptfs;
using GameServer.Systems.Aptitude;

namespace GameServer.Entities.Thumper;

public sealed class ThumperEntity : BaseAptitudeEntity, IAptitudeTarget
{
    public ThumperEntity(
        IShard shard,
        ulong eid,
        uint nodeType,
        Vector3 position,
        CharacterEntity owner,
        ResourceNodeBeaconCalldownCommandDef commandDef,
        byte level,
        uint maxHealth)
        : base(shard, eid, owner)
    {
        AeroEntityId = new EntityId() { Backing = EntityId, ControllerId = Controller.ResourceNode };
        NodeType = nodeType;
        BeaconType = commandDef.ResourceNodeBeaconId;
        Scoping = new ScopingComponent() { Global = true };
        Position = position;
        LandedAbility = commandDef.LandedAbility;
        CompletedAbility = commandDef.CompletedAbility;
        DeathAbility = commandDef.DeathAbility;
        TouchdownMs = commandDef.CalldownTimeMs > 0 ? commandDef.CalldownTimeMs : 12_000;
        Level = level;
        MaxHealth = maxHealth;
        CurrentHealth = MaxHealth;
        // With no duration the client completes the hold the moment E is pressed. 2 s is a guess, neither the SDB nor
        // a recording has the duration.
        Interaction = new InteractionComponent()
        {
            Type = InteractionType.GenericHold,
            DurationMs = 2000,
        };
        InitFields();
        InitViews();
    }

    public ObserverView ResourceNode_ObserverView { get; set; }

    public INetworkPlayer Player { get; set; }
    public bool IsPlayerOwned => Player != null;

    public uint NodeType { get; set; }
    public uint BeaconType { get; set; }
    public float Progress { get; set; }
    public ThumpingCharacterInfoStruct ThumpingCharacterInfo { get; set; }
    public StateInfoStruct StateInfo { get; set; }
    public ScopeBubbleInfoData ScopeBubble { get; set; } = new ScopeBubbleInfoData()
    {
        Layer = 0,
        VisibilityMask = 1
    };
    public float Scale { get; set; }

    public uint LandedAbility { get; set; }
    public uint CompletedAbility { get; set; }
    public uint DeathAbility { get; }

    /// <summary>
    ///     When it hits the ground after the calldown, inside LANDING: the row's calldown_time_ms, 12 s for every player
    ///     thumper. That the recorded landed effects match it is Arcfield's reading, not checked here.
    /// </summary>
    public uint TouchdownMs { get; }
    public byte Level { get; }
    public uint MaxHealth { get; private set; }
    public uint CurrentHealth { get; private set; }

    /// <summary>Whether it touched down, it falls for the first 12 s of LANDING.</summary>
    public bool OnGround { get; set; }

    // Hit from touchdown until it starts to leave, nothing records one hit while it falls
    public bool CanTakeDamage => CurrentHealth > 0 && OnGround
                                 && StateInfo.State is >= (byte)ThumperState.LANDING and <= (byte)ThumperState.COMPLETED;

    public ushort StatusEffectsChangeTime_0 { get; set; }
    public ushort StatusEffectsChangeTime_1 { get; set; }
    public ushort StatusEffectsChangeTime_2 { get; set; }
    public ushort StatusEffectsChangeTime_3 { get; set; }
    public ushort StatusEffectsChangeTime_4 { get; set; }
    public ushort StatusEffectsChangeTime_5 { get; set; }
    public ushort StatusEffectsChangeTime_6 { get; set; }
    public ushort StatusEffectsChangeTime_7 { get; set; }
    public ushort StatusEffectsChangeTime_8 { get; set; }
    public ushort StatusEffectsChangeTime_9 { get; set; }
    public ushort StatusEffectsChangeTime_10 { get; set; }
    public ushort StatusEffectsChangeTime_11 { get; set; }
    public ushort StatusEffectsChangeTime_12 { get; set; }
    public ushort StatusEffectsChangeTime_13 { get; set; }
    public ushort StatusEffectsChangeTime_14 { get; set; }
    public ushort StatusEffectsChangeTime_15 { get; set; }
    public ushort StatusEffectsChangeTime_16 { get; set; }
    public ushort StatusEffectsChangeTime_17 { get; set; }
    public ushort StatusEffectsChangeTime_18 { get; set; }
    public ushort StatusEffectsChangeTime_19 { get; set; }
    public ushort StatusEffectsChangeTime_20 { get; set; }
    public ushort StatusEffectsChangeTime_21 { get; set; }
    public ushort StatusEffectsChangeTime_22 { get; set; }
    public ushort StatusEffectsChangeTime_23 { get; set; }
    public ushort StatusEffectsChangeTime_24 { get; set; }
    public ushort StatusEffectsChangeTime_25 { get; set; }
    public ushort StatusEffectsChangeTime_26 { get; set; }
    public ushort StatusEffectsChangeTime_27 { get; set; }
    public ushort StatusEffectsChangeTime_28 { get; set; }
    public ushort StatusEffectsChangeTime_29 { get; set; }
    public ushort StatusEffectsChangeTime_30 { get; set; }
    public ushort StatusEffectsChangeTime_31 { get; set; }
    public StatusEffectData? StatusEffects_0 { get; set; }
    public StatusEffectData? StatusEffects_1 { get; set; }
    public StatusEffectData? StatusEffects_2 { get; set; }
    public StatusEffectData? StatusEffects_3 { get; set; }
    public StatusEffectData? StatusEffects_4 { get; set; }
    public StatusEffectData? StatusEffects_5 { get; set; }
    public StatusEffectData? StatusEffects_6 { get; set; }
    public StatusEffectData? StatusEffects_7 { get; set; }
    public StatusEffectData? StatusEffects_8 { get; set; }
    public StatusEffectData? StatusEffects_9 { get; set; }
    public StatusEffectData? StatusEffects_10 { get; set; }
    public StatusEffectData? StatusEffects_11 { get; set; }
    public StatusEffectData? StatusEffects_12 { get; set; }
    public StatusEffectData? StatusEffects_13 { get; set; }
    public StatusEffectData? StatusEffects_14 { get; set; }
    public StatusEffectData? StatusEffects_15 { get; set; }
    public StatusEffectData? StatusEffects_16 { get; set; }
    public StatusEffectData? StatusEffects_17 { get; set; }
    public StatusEffectData? StatusEffects_18 { get; set; }
    public StatusEffectData? StatusEffects_19 { get; set; }
    public StatusEffectData? StatusEffects_20 { get; set; }
    public StatusEffectData? StatusEffects_21 { get; set; }
    public StatusEffectData? StatusEffects_22 { get; set; }
    public StatusEffectData? StatusEffects_23 { get; set; }
    public StatusEffectData? StatusEffects_24 { get; set; }
    public StatusEffectData? StatusEffects_25 { get; set; }
    public StatusEffectData? StatusEffects_26 { get; set; }
    public StatusEffectData? StatusEffects_27 { get; set; }
    public StatusEffectData? StatusEffects_28 { get; set; }
    public StatusEffectData? StatusEffects_29 { get; set; }
    public StatusEffectData? StatusEffects_30 { get; set; }
    public StatusEffectData? StatusEffects_31 { get; set; }

    public override string ToString()
    {
        return $"Thumper {BeaconType} ({EntityId:X8})";
    }

    public override void SetStatusEffect(byte index, ushort time, StatusEffectData data)
    {
        Logger.Debug("{Entity} SetStatusEffect Index {index}, Time {time}, Id {id}", this, index, time, data.Id);

        // Member
        GetType().GetProperty($"StatusEffectsChangeTime_{index}").SetValue(this, time, null);
        GetType().GetProperty($"StatusEffects_{index}").SetValue(this, data, null);

        // ObserverView
        ResourceNode_ObserverView.GetType().GetProperty($"StatusEffectsChangeTime_{index}Prop").SetValue(ResourceNode_ObserverView, time, null);
        ResourceNode_ObserverView.GetType().GetProperty($"StatusEffects_{index}Prop").SetValue(ResourceNode_ObserverView, data, null);
    }

    public override void ClearStatusEffect(byte index, ushort time, uint debugEffectId)
    {
        Logger.Debug("{Entity} ClearStatusEffect Index {index}, Time {time}, Id {debugEffectId}", this, index, time, debugEffectId);

        // Member
        GetType().GetProperty($"StatusEffectsChangeTime_{index}").SetValue(this, time, null);
        GetType().GetProperty($"StatusEffects_{index}").SetValue(this, null, null);

        // ObserverView
        ResourceNode_ObserverView.GetType().GetProperty($"StatusEffectsChangeTime_{index}Prop").SetValue(ResourceNode_ObserverView, time, null);
        ResourceNode_ObserverView.GetType().GetProperty($"StatusEffects_{index}Prop").SetValue(ResourceNode_ObserverView, null, null);
    }

    public void SetProgress(float newProgress)
    {
        Progress = newProgress;
        ResourceNode_ObserverView.ProgressProp = Progress;
    }

    public void SetHostilityInfo(HostilityInfoData newValue)
    {
        HostilityInfo = newValue;
        ResourceNode_ObserverView.HostilityInfoProp = HostilityInfo;
    }

    public void SetMaxHealth(uint newValue)
    {
        MaxHealth = newValue;
        ResourceNode_ObserverView.MaxHealthProp = MaxHealth;
        SetCurrentHealth(CurrentHealth);
    }

    public void SetCurrentHealth(uint newValue)
    {
        CurrentHealth = Math.Min(newValue, MaxHealth);
        ResourceNode_ObserverView.CurrentHealthPctProp = HealthPercent(CurrentHealth, MaxHealth);
    }

    public void TransitionToState(ThumperState newState)
    {
        StateInfo = new StateInfoStruct()
                    {
                        State = (byte)newState,
                        Time = Shard.CurrentTime,
                        CountdownTime = Shard.CurrentTime + newState.CountdownTime(),
                    };
        ResourceNode_ObserverView.StateInfoProp = StateInfo;
    }

    public override bool IsInteractable()
    {
        return StateInfo.State is (byte)ThumperState.THUMPING or (byte)ThumperState.COMPLETED;
    }

    // Its owner while it thumps, anyone once it's full (patch 0.7.1725, nothing in 1962 says otherwise)
    public override bool CanBeInteractedBy(IEntity other)
    {
        return IsInteractable()
               && other is CharacterEntity { IsPlayerControlled: true } character
               && (StateInfo.State == (byte)ThumperState.COMPLETED || Encounter.Instance.Participants.Contains(character.Player));
    }

    private void InitFields()
    {
        HostilityInfo = new HostilityInfoData { Flags = 0 | HostilityInfoData.HostilityFlags.Faction, FactionId = 1 };
        // OwnerId2 was 0 in the 1962 replay's keyframe of a fresh thumper
        ThumpingCharacterInfo = new ThumpingCharacterInfoStruct
        {
            OwnerId1 = Owner.AeroEntityId,
            OwnerId2 = new EntityId(),
            Owner = Owner.ToString(),
            Unk = 1f,
        };
        // A calldown starts in AWAITING_CLEARANCE with its countdown 1 ms before its time, as in the 1962 replay
        StateInfo = new StateInfoStruct
        {
            State = (byte)ThumperState.AWAITING_CLEARANCE,
            Time = Shard.CurrentTime,
            CountdownTime = Shard.CurrentTime - 1
        };
    }

    private void InitViews()
    {
        ResourceNode_ObserverView = new ObserverView
        {
            NodeTypeProp = NodeType,
            BeaconIdProp = BeaconType,
            PositionProp = Position,
            ThumpingCharacterInfoProp = ThumpingCharacterInfo,
            StateInfoProp = StateInfo,
            CurrentHealthPctProp = HealthPercent(CurrentHealth, MaxHealth),
            MaxHealthProp = MaxHealth,
            ProgressProp = Progress,
            HostilityInfoProp = HostilityInfo,
            PersonalFactionStanceProp = null,
            ScopeBubbleInfoProp = ScopeBubble
        };
    }
}