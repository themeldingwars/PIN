using System;
using System.Numerics;
using AeroMessages.Common;
using AeroMessages.GSS;
using AeroMessages.GSS.Deployable.View;
using GameServer.Entities.Character;
using GameServer.Entities.Turret;
using GameServer.Systems.Aptitude;

namespace GameServer.Entities.Deployable;

public sealed class DeployableEntity : BaseAptitudeEntity, IAptitudeTarget
{
    // TODO: Add Deployable Hardpoint support
    public DeployableEntity(IShard shard, ulong eid, uint type, uint abilitySrcId, byte damageResponse = 0, CharacterEntity owner = null)
        : base(shard, eid, owner)
    {
        AeroEntityId = new EntityId() { Backing = EntityId, ControllerId = Controller.Deployable };
        Type = type;
        AbilitySrcId = abilitySrcId;
        DamageResponse = damageResponse;
        InitFields();
        InitViews();
    }

    public ObserverView Deployable_ObserverView { get; set; }

    public INetworkPlayer Player { get; set; }
    public bool IsPlayerOwned => Player != null;
    public Vector3 AimPosition => Position;
    public Vector3 AimDirection { get; set; }
    public TurretEntity Turret { get; set; }

    public uint ConstructedTime { get; set; }
    public uint Type { get; set; }
    public uint AbilitySrcId { get; set; }
    public uint GibVisualsID { get; set; }
    public byte VisualInfoGroupIndex { get; private set; }
    public float Scale { get; set; }
    public byte Level { get; private set; }
    public byte ScalingLevel { get; private set; }
    public float TurretDamageMultiplier { get; set; } = 1f;
    public int MaxHealth { get; private set; }
    public int CurrentHealth { get; private set; }
    public bool IsDead { get; private set; }

    /// <summary>Whether its hit ability ran, only the first hit does that.</summary>
    public bool WasHit { get; set; }

    /// <summary>The character behind the first hit, the creatures of a lair go for it.</summary>
    public CharacterEntity FirstAttacker { get; set; }

    public uint PoweredOnAbility { get; set; }
    public uint PoweredOffAbility { get; set; }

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
        return $"Deployable {Type} ({EntityId:X8})";
    }

    public override void SetStatusEffect(byte index, ushort time, StatusEffectData data)
    {
        Logger.Debug("{Entity} SetStatusEffect Index {index}, Time {time}, Id {id}", this, index, time, data.Id);

        // Member
        GetType().GetProperty($"StatusEffectsChangeTime_{index}").SetValue(this, time, null);
        GetType().GetProperty($"StatusEffects_{index}").SetValue(this, data, null);

        // ObserverView
        Deployable_ObserverView.GetType().GetProperty($"StatusEffectsChangeTime_{index}Prop").SetValue(Deployable_ObserverView, time, null);
        Deployable_ObserverView.GetType().GetProperty($"StatusEffects_{index}Prop").SetValue(Deployable_ObserverView, data, null);
    }

    public override void ClearStatusEffect(byte index, ushort time, uint debugEffectId)
    {
        Logger.Debug("{Entity} ClearStatusEffect Index {index}, Time {time}, Id {debugEffectId}", this, index, time, debugEffectId);

        // Member
        GetType().GetProperty($"StatusEffectsChangeTime_{index}").SetValue(this, time, null);
        GetType().GetProperty($"StatusEffects_{index}").SetValue(this, null, null);

        // ObserverView
        Deployable_ObserverView.GetType().GetProperty($"StatusEffectsChangeTime_{index}Prop").SetValue(Deployable_ObserverView, time, null);
        Deployable_ObserverView.GetType().GetProperty($"StatusEffects_{index}Prop").SetValue(Deployable_ObserverView, null, null);
    }

    public void SetPosition(Vector3 newPosition)
    {
        Position = newPosition;
        Deployable_ObserverView.PositionProp = Position;
    }

    public void SetOrientation(Quaternion newOrientation)
    {
        Orientation = newOrientation;
        Deployable_ObserverView.OrientationProp = Orientation;
    }

    public void SetAimDirection(Vector3 newDirection)
    {
        AimDirection = newDirection;
        Deployable_ObserverView.AimDirectionProp = AimDirection;
    }

    public void SetVisualInfoGroupIndex(byte newValue)
    {
        VisualInfoGroupIndex = newValue;
        Deployable_ObserverView.VisualInfoGroupIndexProp = VisualInfoGroupIndex;
    }

    public void SetHostilityInfo(HostilityInfoData newValue)
    {
        HostilityInfo = newValue;
        Deployable_ObserverView.HostilityInfoProp = HostilityInfo;
    }

    public void SetMaxHealth(int newValue)
    {
        MaxHealth = newValue;
        Deployable_ObserverView.MaxHealthProp = MaxHealth;
        SetCurrentHealth(CurrentHealth);
    }

    public void SetLevel(byte level, byte scalingLevel)
    {
        Level = level;
        ScalingLevel = scalingLevel;
        Deployable_ObserverView.LevelProp = level;
        Deployable_ObserverView.ScalingLevelProp = scalingLevel;
    }

    public void SetCurrentHealth(int newValue)
    {
        CurrentHealth = Math.Min(Math.Max(0, newValue), MaxHealth);
        Deployable_ObserverView.CurrentHealthPctProp = HealthPercent(CurrentHealth, MaxHealth);
    }

    public void SetGibVisuals(uint gibVisualsId)
    {
        GibVisualsID = gibVisualsId;
        Deployable_ObserverView.GibVisualsIDProp = GibVisualsID;
    }

    public void MarkDead()
    {
        IsDead = true;
    }

    public override bool IsInteractable()
    {
        if (Encounter != null && !Encounter.Handles(EncounterComponent.Event.Interaction))
        {
            return false;
        }

        return Interaction != null && Interaction.Type != 0;
    }

    public override bool CanBeInteractedBy(IEntity other)
    {
        return IsInteractable();
    }

    protected override void SetSinAcquiredBy(SinFactionsAcquiredByData? factions, SinTeamsAcquiredByData? teams)
    {
        Deployable_ObserverView.SinFactionsAcquiredByProp = factions;
        Deployable_ObserverView.SinTeamsAcquiredByProp = teams;
    }

    private void InitFields()
    {
        Position = new Vector3();
        Orientation = Quaternion.Identity;
        AimDirection = new Vector3(0.70707911253f, 0.707134246826f, 1f);
        HostilityInfo = new HostilityInfoData { Flags = 0 | HostilityInfoData.HostilityFlags.Faction, FactionId = 1 };
        ConstructedTime = Shard.CurrentTime;
    }

    /// <summary>
    /// The deployable's four RGB565 warpaint colors, snapshotted from the owner's chassis warpaint at
    /// build time. Observed on 1962/V74 replays: slots 0-2 are the high 16 bits of the chassis
    /// Visuals.Colors entries 0-2 (palette colors 1-3) and slot 3 is entry 5 (palette color 6).
    /// </summary>
    /// <param name="owner">The character that built the deployable; its chassis warpaint supplies the colors.</param>
    /// <returns>The four RGB565 warpaint colors (slots 0-3).</returns>
    private ushort[] BuildWarpaintColors(CharacterEntity owner)
    {
        var colors = owner?.CurrentLoadout?.ChassisWarpaint?.Colors;
        if (colors is null || colors.Length < 6)
        {
            return [];
        }

        return
        [
            (ushort)(colors[0] >> 16),
            (ushort)(colors[1] >> 16),
            (ushort)(colors[2] >> 16),
            (ushort)(colors[5] >> 16),
        ];
    }

    private void InitViews()
    {
        Deployable_ObserverView = new ObserverView
        {
            TypeProp = Type,
            OwningEntityProp = Owner?.AeroEntityId ?? new EntityId { Backing = 0 },
            AbilitySrcIdProp = AbilitySrcId,
            PositionProp = Position,
            OrientationProp = Orientation,
            AimPositionProp = AimPosition,
            AimDirectionProp = AimDirection,
            ConstructedTimeProp = ConstructedTime,
            CurrentHealthPctProp = HealthPercent(CurrentHealth, MaxHealth),
            MaxHealthProp = MaxHealth,
            LevelProp = Level,
            ScalingLevelProp = ScalingLevel,
            GibVisualsIDProp = GibVisualsID,
            HostilityInfoProp = HostilityInfo,
            AttachedToProp = new EntityId { Backing = 0 },
            CharacterStatsProp = new CharacterStatsData
            {
                ItemAttributes = [],
                Unk1 = 0,
                WeaponA = [],
                Unk2 = 0,
                WeaponB = [],
                Unk3 = 0,
                AttributeCategories1 = [],
                AttributeCategories2 = []
            },
            WarpaintColorsProp = BuildWarpaintColors(Owner),
            VisualInfoGroupIndexProp = VisualInfoGroupIndex,
            PersonalFactionStanceProp = null,
            SinFlagsProp = 0,
            SinFactionsAcquiredByProp = null,
            SinTeamsAcquiredByProp = null,
            SinCardTypeProp = 0,
            SinCardFields_0Prop = null,
            SinCardFields_1Prop = null,
            SinCardFields_2Prop = null,
            SinCardFields_3Prop = null,
            SinCardFields_4Prop = null,
            SinCardFields_5Prop = null,
            SinCardFields_6Prop = null,
            SinCardFields_7Prop = null,
            SinCardFields_8Prop = null,
            SinCardFields_9Prop = null,
            SinCardFields_10Prop = null,
            SinCardFields_11Prop = null,
            SinCardFields_12Prop = null,
            SinCardFields_13Prop = null,
            SinCardFields_14Prop = null,
            SinCardFields_15Prop = null,
            SinCardFields_16Prop = null,
            SinCardFields_17Prop = null,
            SinCardFields_18Prop = null,
            SinCardFields_19Prop = null,
        };
    }
}