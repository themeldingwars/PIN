using System;
using System.Collections.Generic;
using System.Linq;
using AeroMessages.GSS;
using AeroMessages.GSS.Character.Event;
using GameServer.Entities;
using GameServer.Entities.Thumper;
using GameServer.Enums;
using GameServer.Protocol;
using GameServer.Systems.Thumping;
using Serilog;

namespace GameServer.Systems.Encounters.Encounters;

public class Thumper : BaseEncounter, IInteractionHandler
{
    private const uint WarmupAbility = 34579;
    private const uint CloseAbility = 34215;
    private const uint OutroAbility = 34216;

    // How long the waves stay after the thumper closed or blew up, the replays end before that. A guess, as in Arcfield
    private const uint _wavesLingerMs = 30_000;

    // The recorded progress updates came every 2 s, in steps of 0.0067
    private const uint _updateFrequency = 2000;

    // The Crystite share outside every vein, where node type 20 has none: 1.6 players got 68 and 86 Crystite "and lots of
    // dirt" from bad spots (forums, 2016), 30 % of a Stock Personal's 250 is 75. A guess, as in Arcfield
    private const float _crystiteOutsideVeins = 30f;

    private static readonly ILogger _logger = Log.ForContext<Thumper>();
    private readonly ThumperEntity _thumper;
    private ulong _lastUpdate;
    private bool _recalled;
    private bool _landed;
    private bool _ended;
    private ulong _wavesEndAt;
    private ThumperWaveRunner _waves;

    public Thumper(IShard shard, ulong entityId, HashSet<INetworkPlayer> participants, ThumperEntity thumperEntity)
        : base(shard, entityId, participants)
    {
        _thumper = thumperEntity;

        Shard.EncounterMan.StartUpdatingEncounter(this);
    }

    public ThumperEntity Entity => _thumper;

    private ThumperState State => (ThumperState)_thumper.StateInfo.State;

    public void OnInteraction(BaseEntity actingEntity, BaseEntity target)
    {
        switch (State)
        {
            // A recall closes the thumper and leaves without COMPLETED, 4 -> 5 -> 7 in the replays
            case ThumperState.THUMPING:
                _recalled = true;
                UpdateProgress();
                Close();
                break;
            case ThumperState.COMPLETED:
                _thumper.StateInfo = _thumper.StateInfo with { CountdownTime = Shard.CurrentTime };
                break;
        }
    }

    public override void OnUpdate(ulong currentTime)
    {
        if (_wavesEndAt != 0 && Shard.CurrentTimeLong >= _wavesEndAt)
        {
            var left = _waves?.End(keepFighters: State != ThumperState.DESTROYED) ?? false;
            if (_ended && !left)
            {
                Shard.EncounterMan.StopUpdatingEncounter(this);
            }
        }

        if (_ended)
        {
            return;
        }

        if (State == ThumperState.AWAITING_CLEARANCE)
        {
            if (ShardTime.AtOrAfter(Shard.CurrentTime, _thumper.StateInfo.Time + ThumperState.AWAITING_CLEARANCE.CountdownTime()))
            {
                _thumper.TransitionToState(ThumperState.LANDING);
            }

            return;
        }

        if (State == ThumperState.LANDING && !_landed && ShardTime.AtOrAfter(Shard.CurrentTime, _thumper.StateInfo.Time + _thumper.TouchdownMs))
        {
            Land();
        }

        if (ShardTime.Before(Shard.CurrentTime, _thumper.StateInfo.CountdownTime))
        {
            if (State == ThumperState.THUMPING)
            {
                _waves?.Update((Shard.CurrentTime - _thumper.StateInfo.Time) / 1000f);
            }

            if (State == ThumperState.THUMPING && currentTime >= _lastUpdate + _updateFrequency)
            {
                UpdateProgress();
                _lastUpdate = currentTime;
            }

            return;
        }

        switch (State)
        {
            case ThumperState.LANDING:
                if (!_landed)
                {
                    Land();
                }

                _thumper.TransitionToState(ThumperState.WARMINGUP);
                break;
            case ThumperState.WARMINGUP:
                Shard.Abilities.HandleActivateAbility(Shard, _thumper, WarmupAbility);
                _thumper.TransitionToState(ThumperState.THUMPING);
                _waves = ThumperWaveRunner.Create(Shard, _thumper);
                break;
            case ThumperState.THUMPING:
                _thumper.SetProgress(1);
                Close();
                break;
            case ThumperState.CLOSING when _recalled:
                Leave();
                break;
            case ThumperState.CLOSING:
                _thumper.TransitionToState(ThumperState.COMPLETED);
                break;
            case ThumperState.COMPLETED:
                Leave();
                break;
            case ThumperState.LEAVING:
                // The spot stays reserved for 30 s after the thumper is gone, its body goes with it
                _thumper.TransitionToState(ThumperState.RESERVED);
                Shard.Physics.RemoveEntity(_thumper);
                break;
            case ThumperState.RESERVED:
                OnSuccess();
                break;
            case ThumperState.DESTROYED:
                OnFailure();
                break;
        }
    }

    private void Close()
    {
        Shard.Abilities.HandleActivateAbility(Shard, _thumper, CloseAbility);
        _thumper.TransitionToState(ThumperState.CLOSING);
        _wavesEndAt = Shard.CurrentTimeLong + _wavesLingerMs;
    }

    private void Leave()
    {
        Shard.Abilities.HandleActivateAbility(Shard, _thumper, OutroAbility);
        _thumper.TransitionToState(ThumperState.LEAVING);
        Pay();
    }

    /// <summary>
    ///     Pays the owner what the thumper brought up, Crystite only as in 1.7: its capacity times the spot's Crystite
    ///     share times the progress. Nothing recorded has a payout, the rule is Arcfield's. PIN has no squads, so the
    ///     owner gets it all.
    /// </summary>
    private void Pay()
    {
        var now = Shard.CurrentTimeLong;
        var areas = Shard.ResourceAreas;
        var share = areas.Deposit(_thumper.Position, now).Shares.FirstOrDefault(s => s.ItemId == ResourceAreas.Crystite);
        var percent = share.ItemId == ResourceAreas.Crystite ? share.Percent : _crystiteOutsideVeins;
        var progress = Math.Clamp(_thumper.Progress, 0, 1);
        var quantity = (uint)MathF.Floor(ThumperRules.Capacity(_thumper.BeaconType) * percent / 100 * progress);
        if (areas.At(_thumper.Position) is { } area && progress > 0)
        {
            areas.Deplete(area, now, progress);
        }

        var player = _thumper.Owner?.Player;
        if (player?.Inventory == null || player.Status != IPlayer.PlayerStatus.Playing)
        {
            return;
        }

        if (quantity > 0)
        {
            player.Inventory.AddResource(ResourceAreas.Crystite, quantity);
        }

        _logger.Information("{Thumper} paid {Owner} {Quantity} Crystite at {Progress:P0}", _thumper, _thumper.Owner, quantity, progress);
        SendCompleted(player, quantity, share.Quality, destroyed: false);
    }

    /// <summary>
    ///     Tells the owner the thumper is done: the client takes down the report of the scan it used (ResourceScans.lua),
    ///     no 1962 Lua reads the rest. No recording has one, the quantity and composition are Arcfield's reading.
    /// </summary>
    private void SendCompleted(INetworkPlayer player, uint quantity, ushort quality, bool destroyed)
    {
        var message = new ResourceNodeCompletedEvent
        {
            ResourceNodeId = _thumper.AeroEntityId,
            ThumpingCharacterInfo = _thumper.ThumpingCharacterInfo,
            Completion = _thumper.Progress,
            Destroyed = destroyed ? (byte)1 : (byte)0,
            ScanId = Shard.ResourceAreas.TakeScan(player.CharacterEntity.EntityId, _thumper.Position),
            Quantity = quantity,
            Composition = quantity == 0 ? [] : [new ResourceCompositionData { ItemTypeId = ResourceAreas.Crystite, ResourceQuality = quality, Percent = 100 }],
        };

        player.NetChannels[ChannelType.ReliableGss].SendMessage(message, player.CharacterEntity.EntityId);
    }

    private void UpdateProgress()
    {
        _thumper.SetProgress((float)(Shard.CurrentTime - _thumper.StateInfo.Time)
                             / (_thumper.StateInfo.CountdownTime - _thumper.StateInfo.Time));
    }

    private void Land()
    {
        _landed = true;

        // A body so NPC weapons and abilities can hit it, not before it's down
        _thumper.OnGround = true;
        Shard.Physics.CreateKineticEntity(_thumper);
        Shard.Physics.UpdateEntity(_thumper);
        Shard.Abilities.HandleActivateAbility(Shard, _thumper, _thumper.LandedAbility);
    }

    /// <summary>Blows the thumper up, a destroyed thumper pays nothing.</summary>
    public void OnDestroyed()
    {
        if (State == ThumperState.DESTROYED)
        {
            return;
        }

        _thumper.TransitionToState(ThumperState.DESTROYED);
        _wavesEndAt = Shard.CurrentTimeLong + _wavesLingerMs;
        if (_thumper.Owner?.Player is { Status: IPlayer.PlayerStatus.Playing } player)
        {
            SendCompleted(player, 0, 0, destroyed: true);
        }

        if (_thumper.DeathAbility != 0)
        {
            Shard.Abilities.HandleActivateAbility(Shard, _thumper, _thumper.DeathAbility);
        }
    }

    public override void OnFailure()
    {
        Finish();
        base.OnFailure();
    }

    public override void OnSuccess()
    {
        Finish();
        base.OnSuccess();
    }

    // The thumper goes, the encounter keeps ticking until its last monster left
    private void Finish()
    {
        _ended = true;
        Shard.EntityMan.Remove(_thumper);
        if (_waves == null || !_waves.End(keepFighters: State != ThumperState.DESTROYED))
        {
            Shard.EncounterMan.StopUpdatingEncounter(this);
        }
        else
        {
            _wavesEndAt = Shard.CurrentTimeLong;
        }
    }
}
