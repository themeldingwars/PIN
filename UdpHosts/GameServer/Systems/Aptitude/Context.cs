using System;
using System.Collections.Generic;
using System.Numerics;
using BepuUtilities;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Enums;
using GameServer.Systems.Aptitude.NamedVars;

namespace GameServer.Systems.Aptitude;

public class Context
{
    public const float DefaultRegister = -1f;

    public Context(IShard shard, IAptitudeTarget initiator, IAptitudeTarget self = null)
    {
        Shard = shard;
        Initiator = initiator;
        Self = self ?? initiator;
        Abilities = shard.Abilities;
        ContextNamedVars = new NamedVar("context");
        ConstantNamedVars = shard.Abilities.ConstantNamedVars;
        Targets = new AptitudeTargets();
        FormerTargets = new AptitudeTargets();
        CurrentTime = shard.CurrentTime;
        InitPosition = initiator.Position;
        SnapshotInitPose();
        ExecutionId = Guid.NewGuid();
    }

    public uint ChainId { get; set; }
    public uint AbilityId { get; set; }
    public uint SourceAbilityId { get; set; }

    /// <summary>The item the player used to start the ability, 0 when it wasn't an item.</summary>
    public uint ItemSdbId { get; set; }
    public bool Success { get; set; }
    public IShard Shard { get; set; }
    public AbilitySystem Abilities { get; set; }
    public IAptitudeTarget Self { get; set; }
    public IAptitudeTarget Initiator { get; set; }
    public AptitudeTargets Targets { get; set; }
    public AptitudeTargets FormerTargets { get; set; }
    public Stack<AptitudeTargets> TargetStack { get; set; } = new();
    public float Register { get; set; } = DefaultRegister;
    public Stack<float> RegisterStack { get; } = new();
    public int Bonus { get; set; }

    public NamedVar ContextNamedVars { get; }
    public NamedVar ExternalNamedVars => (Initiator as BaseAptitudeEntity)?.NamedVars;
    public NamedVar ConstantNamedVars { get; }

    /// <summary>
    ///     tfSetWeaponDamageCommand recomputes it from the weapon's damage curve
    ///     apt::StatusEffect_Apply fills it from the damage that came with the effect application request.
    /// </summary>
    public int DamagePoints { get; set; }

    /// <summary>
    ///     Maybe set for weapon abilities
    /// </summary>
    public byte DamageType { get; set; }

    /// <summary>
    ///     A size multiplier the commands that flag it scale their volumes by. Client apt_context +0x82c, zeroed
    ///     apt::StatusEffect_Apply fills it from the application request, where
    ///     the request's default is 1.0.
    /// </summary>
    public float ScaleMultiplier { get; set; }

    public bool Critical { get; set; }

    public AbilityTriggerArgs? Trigger { get; set; }

    public uint HitMaterial { get; set; }

    public bool Activated { get; set; }

    public ulong HitEntityId { get; set; }

    /// <summary>
    /// The time the context got initiated at, which durations are measured from.
    /// Not set until an initiation command ran or the context got applied as an effect.
    /// </summary>
    public uint? InitTime { get; set; }

    public uint? ReplenishedTime { get; set; }

    public bool HasEnergyConsumedTime { get; set; }

    public uint EnergyConsumedTime { get; set; }

    /// <summary>
    /// The time the running chain executes at, e.g. the activation time sent by the client or the tick an effect gets updated in.
    /// </summary>
    public uint CurrentTime { get; set; }

    public Vector3 InitPosition { get; set; }

    public Vector3 InitBodyPosition { get; set; }
    public Vector3 InitAimOrigin { get; set; }
    public Vector3 InitAimDirection { get; set; }

    public Vector3? TargetOffset { get; set; }

    public ExecutionHint ExecutionHint { get; set; }
    public Guid ExecutionId { get; set; }
    public CommandResult PreviousResult { get; set; }

    public Dictionary<uint, object> CommandState { get; } = [];

    public byte? PreviousWeaponIndex { get; set; }

    public ResetFlags ResetFlags { get; set; }
    public uint? ProcessBase { get; set; }
    public uint NextProcessTime { get; set; }
    public bool IsUpdate { get; set; }
    public bool IsEffectContext { get; set; }
    public List<int> YieldStack { get; } = [];

    /// <summary>
    /// Ids of commands that already ran once inside this context, used by fire once commands such as
    /// UpdateWaitAndFireOnceCommand. Lives on the context because command instances are shared by every context.
    /// </summary>
    public HashSet<uint> FiredOnceCommandIds { get; } = [];

    public Dictionary<AptitudeStat, ActiveStatModifier> StatChangelist { get; } = new();

    public Dictionary<ushort, (uint SourceId, float Value)> ItemAttributeChangelist { get; } = new();

    public static Context CopyContext(Context original)
    {
        return new Context(original.Shard, original.Initiator, original.Self)
        {
            ChainId = original.ChainId,
            AbilityId = original.AbilityId,
            SourceAbilityId = original.SourceAbilityId,
            ItemSdbId = original.ItemSdbId,
            Success = original.Success,
            Shard = original.Shard,
            Abilities = original.Abilities,
            Initiator = original.Initiator,
            Targets = original.Targets,
            FormerTargets = original.FormerTargets,
            TargetStack = original.TargetStack,
            Register = original.Register,
            Bonus = original.Bonus,
            DamagePoints = original.DamagePoints,
            DamageType = original.DamageType,
            ScaleMultiplier = original.ScaleMultiplier,
            Critical = original.Critical,
            Trigger = original.Trigger,
            HitMaterial = original.HitMaterial,
            HitEntityId = original.HitEntityId,
            InitTime = original.InitTime,
            ReplenishedTime = original.ReplenishedTime,
            HasEnergyConsumedTime = original.HasEnergyConsumedTime,
            EnergyConsumedTime = original.EnergyConsumedTime,
            CurrentTime = original.CurrentTime,
            InitPosition = original.InitPosition,
            InitBodyPosition = original.InitBodyPosition,
            InitAimOrigin = original.InitAimOrigin,
            InitAimDirection = original.InitAimDirection,
            TargetOffset = original.TargetOffset,
            ExecutionHint = original.ExecutionHint,
            ExecutionId = original.ExecutionId,
        };
    }

    public bool TryGetNamedVarStore(byte srctype, bool allowGlobal, out NamedVar store)
    {
        store = srctype switch
        {
            0 => ContextNamedVars,
            1 => ExternalNamedVars,
            2 => allowGlobal ? ConstantNamedVars : null,
            _ => null,
        };

        return store != null;
    }

    /// <summary>
    ///     Takes the pose snapshot the client's <c>apt_context_SetInitPos</c> takes when a context is initiated: the
    ///     body position, the aim/eye position and the aim direction, all read from <see cref="Self"/>, at the context's current time.
    /// </summary>
    public void SnapshotInitPose()
    {
        if (Self is CharacterEntity character)
        {
            character.TryGetInterpolatedPose(CurrentTime, null, out var bodyPosition, out _, out _);
            InitBodyPosition = bodyPosition;
            InitAimDirection = character.TryGetAimSample(CurrentTime, out var sampledAim) ? sampledAim : character.AimDirection;
            InitAimOrigin = character.GetProjectileOrigin(CurrentTime, InitAimDirection);
            return;
        }

        // Deployables, turrets and tiny objects have no pose buffer of their own, so their live transform is
        // both pose slots and their facing stands in for an aim direction.
        InitBodyPosition = Self.Position;
        InitAimOrigin = Self.Position;
        InitAimDirection = Self is BaseEntity entity
            ? QuaternionEx.Transform(Vector3.UnitY, QuaternionEx.Inverse(entity.Orientation))
            : Vector3.UnitY;
    }
}