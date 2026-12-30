using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Aero.Gen;
using AeroMessages.GSS.Character.Event;
using AeroMessages.GSS.Generic;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Entities.Deployable;
using GameServer.Protocol;
using GameServer.Systems.Dialog;

namespace GameServer.Systems.Encounters;

/// <summary>
///     An encounter that runs as a mission for its participants, one stage after the other. It starts once a
///     participant is alive in the world and starts over once all of them left. By default everyone in the instance
///     takes part, the voice lines, sounds and HUD only go to them.
/// </summary>
public abstract class Mission : BaseEncounter, IInteractionHandler, IDebuggableEncounter
{
    private readonly List<MissionStage> _stages = [];

    // The client plays dialogs one after the other, so lines sent before a jump would keep it talking for minutes
    private readonly HashSet<uint> _spoken = [];
    private MissionStage _jumpingTo;
    private bool _jumpFromMidway;

    protected Mission(IShard shard, ulong entityId)
        : base(shard, entityId, [])
    {
        Entities = new EncounterEntities(shard);
    }

    public abstract string Name { get; }

    public IReadOnlyList<string> Steps => _stages.Select(s => s.Name).ToList();

    /// <summary>Null before the start and once it's over.</summary>
    public MissionStage Stage { get; private set; }

    public bool Running => Stage != null;

    public bool Finished { get; private set; }

    /// <summary>A stage a jump passes through, it doesn't play its lines and sounds.</summary>
    private bool Skipped => _jumpingTo != null && Stage != _jumpingTo;

    /// <summary>A jump from a later stage than the first, the players are already in the world and stay where they are.</summary>
    public bool JumpingFromMidway => _jumpingTo != null && _jumpFromMidway;

    public ulong Now => Schedule.Now;

    public ulong StageTime => Now - StageStart;

    public EncounterSchedule Schedule { get; } = new();

    public EncounterEntities Entities { get; }

    public IEnumerable<CharacterEntity> Characters => Participants.Select(p => p.CharacterEntity);

    /// <summary>At least one, for scaling by the number of participants.</summary>
    public int Squad => Math.Max(1, Participants.Count);

    /// <summary>The messages <see cref="Send" /> takes.</summary>
    protected virtual IEnumerable<string> Messages => [];

    private ulong StageStart { get; set; }

    public sealed override void OnUpdate(ulong currentTime)
    {
        UpdateParticipants();
        Schedule.Run(currentTime);

        // Everyone left, the next ones start from the beginning
        if ((Running || Finished) && Participants.Count == 0)
        {
            Restart();
        }
        else if (!Running && !Finished && Participants.Any(p => p.CharacterEntity.Alive))
        {
            Start();
        }

        Stage?.Tick();
        OnTick();
    }

    public void OnInteraction(BaseEntity actingEntity, BaseEntity target)
    {
        if (actingEntity is CharacterEntity { IsPlayerControlled: true } player)
        {
            Stage?.OnInteraction(player, target);
        }
    }

    public void GoTo(MissionStage stage)
    {
        Shard.Logger.Information("{Mission} in instance {Instance}: {From} -> {To}", Name, Shard.InstanceId, Stage?.Name ?? "start", stage.Name);
        Stage?.Exit();
        Stage = stage;
        StageStart = Now;
        Schedule.NextStage();
        stage.Enter();
    }

    public void GoTo<T>()
        where T : MissionStage => GoTo(_stages.OfType<T>().First());

    /// <summary>Stops the stages, the participants stay until they leave the instance.</summary>
    public void Finish()
    {
        Shard.Logger.Information("{Mission} in instance {Instance} is over after {Stage}", Name, Shard.InstanceId, Stage?.Name);
        Stage?.Exit();
        Stage = null;
        Finished = true;
    }

    public string Restart()
    {
        foreach (var dialogId in _spoken)
        {
            DialogLines.StopAll(Shard, Participants, dialogId);
        }

        _spoken.Clear();
        Stage = null;
        Finished = false;
        Schedule.Clear();
        OnReset();
        Entities.Clear();
        return $"{Name} starts over.";
    }

    public string JumpTo(string step)
    {
        var target = _stages.FirstOrDefault(s => s.Name == step);
        if (target == null)
        {
            return $"Steps: {string.Join(", ", Steps)}";
        }

        // The skipped stages' delayed steps are dropped as it goes, and they say nothing
        _jumpFromMidway = Stage != null && Stage != _stages[0];
        Restart();
        _jumpingTo = target;
        try
        {
            Start();
            while (Stage != target)
            {
                var skipped = Stage;
                if (skipped == null || !skipped.Skip() || Stage == skipped)
                {
                    return $"{Name} can't skip {skipped?.Name ?? "past its end"}, it stands at {Stage?.Name ?? "the end"}.";
                }
            }
        }
        finally
        {
            _jumpingTo = null;
        }

        return $"{Name} jumped to {step}.";
    }

    public string Describe()
    {
        var at = Stage?.Name ?? (Finished ? "over" : "waiting");
        var detail = string.Join(", ", new[] { Stage?.Describe(), Details() }.Where(d => !string.IsNullOrEmpty(d)));
        return $"{Name}: {at}{(detail.Length > 0 ? $", {detail}" : string.Empty)}, {Participants.Count} taking part";
    }

    public string Send(string message, IReadOnlyList<string> arguments)
    {
        return OnMessage(message, arguments) ?? $"{Name} knows no message {message}, it takes: {string.Join(", ", Messages)}";
    }

    public void Later(ulong delayMs, Action action, bool acrossStages = false) => Schedule.Later(delayMs, action, acrossStages);

    public void Say(uint dialogId, ulong delayMs = 0)
    {
        if (delayMs > 0)
        {
            Later(delayMs, () => Say(dialogId));
            return;
        }

        if (Skipped)
        {
            return;
        }

        _spoken.Add(dialogId);
        DialogLines.PlayAll(Shard, Participants, dialogId);
    }

    /// <summary>A PlaySoundId, negative ids are raw audio events.</summary>
    public void Sound(long soundId, ulong delayMs = 0)
    {
        if (delayMs > 0)
        {
            Later(delayMs, () => Sound(soundId));
            return;
        }

        if (Skipped)
        {
            return;
        }

        SendAll(new PlaySoundId { SoundId = soundId, SourceEntity = 0 });
    }

    public void Notify(uint textId)
    {
        SendAll(new DisplayUiNotification { LocalizedTextId = textId, Duration = 0, Arguments = [], Banner = 0 });
    }

    public void Ping(Vector3 at)
    {
        SendAll(new PingMap { Position = at, Type = PingMap.PingMapType.Normal });
    }

    /// <summary>Lets the deployable's interaction reach the current stage.</summary>
    public void WatchInteraction(DeployableEntity deployable)
    {
        if (deployable != null)
        {
            deployable.Encounter = new EncounterComponent { EncounterId = EntityId, Instance = this, Events = EncounterComponent.Event.Interaction };
        }
    }

    /// <summary>A deployable in <see cref="Entities" />, null without a type or position or when the SDB has no such deployable.</summary>
    public DeployableEntity SpawnDeployable(string group, uint type, Vector3? position, Quaternion? orientation = null)
    {
        if (type == 0 || position == null)
        {
            return null;
        }

        try
        {
            return Entities.Add(group, Shard.EntityMan.SpawnDeployable(type, position.Value, orientation ?? Quaternion.Identity));
        }
        catch (Exception ex)
        {
            Shard.Logger.Warning(ex, "{Mission}: could not spawn deployable {Type}", Name, type);
            return null;
        }
    }

    /// <summary>Sends the message to everyone taking part.</summary>
    public void SendAll<T>(T message)
        where T : class, IAero
    {
        foreach (var player in Participants)
        {
            player.NetChannels[ChannelType.ReliableGss].SendMessage(message, Shard.InstanceId);
        }
    }

    protected T AddStage<T>(T stage)
        where T : MissionStage
    {
        stage.Attach(this);
        _stages.Add(stage);
        return stage;
    }

    /// <summary>Sets up the world before the first stage.</summary>
    protected virtual void OnStart()
    {
    }

    /// <summary>
    ///     Takes back what isn't in <see cref="Entities" /> and resets the HUD. The entities are removed right after.
    /// </summary>
    protected virtual void OnReset()
    {
    }

    /// <summary>Runs every tick after the stage, e.g. to sync the HUD.</summary>
    protected virtual void OnTick()
    {
    }

    /// <summary>What the mission adds to <see cref="Describe" />.</summary>
    protected virtual string Details() => string.Empty;

    /// <summary>The answer to a message, null for an unknown one.</summary>
    protected virtual string OnMessage(string message, IReadOnlyList<string> arguments) => null;

    protected virtual bool TakesPart(INetworkPlayer player) => player.CharacterEntity != null && player.CanReceiveGSS;

    private void Start()
    {
        if (_stages.Count == 0)
        {
            return;
        }

        Shard.Logger.Information("{Mission} starts in instance {Instance}", Name, Shard.InstanceId);
        OnStart();
        GoTo(_stages[0]);
    }

    private void UpdateParticipants()
    {
        Participants.RemoveWhere(p => !Shard.Clients.Values.Contains(p) || !TakesPart(p));
        foreach (var player in Shard.Clients.Values.Where(TakesPart))
        {
            Participants.Add(player);
        }
    }
}
