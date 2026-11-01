using System.Collections.Generic;
using GameServer.Entities;
using GameServer.Entities.Thumper;
using GameServer.Enums;
using GameServer.Systems.Thumping;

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
                Shard.Abilities.HandleActivateAbility(Shard, _thumper, OutroAbility);
                _thumper.TransitionToState(ThumperState.LEAVING);
                break;
            case ThumperState.CLOSING:
                _thumper.TransitionToState(ThumperState.COMPLETED);
                break;
            case ThumperState.COMPLETED:
                Shard.Abilities.HandleActivateAbility(Shard, _thumper, OutroAbility);
                _thumper.TransitionToState(ThumperState.LEAVING);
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
