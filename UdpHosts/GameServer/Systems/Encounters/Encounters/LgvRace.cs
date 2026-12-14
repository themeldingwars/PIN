using System.Collections.Generic;
using System.Threading;
using AeroMessages.Common;
using AeroMessages.GSS.AreaVisualData;
using AeroMessages.GSS.Character;
using AeroMessages.GSS.Character.Controller;
using AeroMessages.GSS.Character.Event;
using AeroMessages.GSS.Generic.Event.EncounterView;
using GameServer.Entities;
using GameServer.Entities.AreaVisualData;
using GameServer.Entities.Vehicle;
using GameServer.GRPC;
using GameServer.Protocol;
using GameServer.StaticDB.Records.customdata.Encounters;
using GrpcGameServerAPIClient;
using Command = GrpcGameServerAPIClient.Command;
using SinCardTimer = AeroMessages.GSS.Timer;

namespace GameServer.Systems.Encounters.Encounters;

public class LgvRace : BaseEncounter, IExitAttachmentHandler, IProximityHandler, ICanTimeout, IParticipantLeftHandler
{
    private const ushort _terromotoCobra = 48;
    private const uint _crystite = 10;
    private const uint _mustangDoubloon = 77324;
    private const uint _lgvRace = 183671;
    private const uint _pfxFinishLine = 212597;
    private const ushort _mapMarkerRace = 26;

    private readonly ulong _startTime;
    private readonly uint _leaderboardId;
    private readonly uint _bonusTimeMs;
    private readonly AreaVisualDataEntity _finishLine;
    private readonly VehicleEntity _vehicle;

    public LgvRace(IShard shard, ulong entityId, INetworkPlayer soloParticipant, LgvRaceDef data)
        : base(shard, entityId, soloParticipant)
    {
        _startTime = Shard.CurrentTimeLong;
        Shard.EncounterMan.SetRemainingLifetime(this, data.TimeLimitMs);

        _leaderboardId = data.LeaderboardId;

        _vehicle = Shard.EntityMan.SpawnVehicle(
            _terromotoCobra,
            data.Start.Position,
            data.Start.Orientation,
            SoloParticipant.CharacterEntity,
            true);
        _vehicle.Encounter = new EncounterComponent()
            {
                EncounterId = entityId, Instance = this, Events = EncounterComponent.Event.ExitAttachment
            };

        View = new HudTimerView()
               {
                   hudtimer_labelProp = data.Label,
                   hudtimer_timerProp = new SinCardTimer()
                   {
                       Micro = (_startTime + data.TimeLimitMs) * 1000,
                       State = SinCardTimer.TimerState.CountingDown,
                   },
               };

        PlayDialog(data.StartDialog);

        _bonusTimeMs = data.BonusTimeLimitMs;
        var bonusTimeDialog = (data.TimeLimitMs - data.BonusTimeLimitMs) switch
            {
                30_000 => 11155u,
                45_000 => 11060u,
                60_000 => 11133u,
                _  => 0u,
            };

        shard.Post(
            () =>
            {
                if (shard.Encounters.ContainsKey(EntityId))
                {
                    PlayDialog(bonusTimeDialog);
                }
            },
            30_000);

        _finishLine = Shard.EntityMan.SpawnAreaVisualData(data.Finish.Position, new ScopingComponent() { Range = 150 });
        _finishLine.SetPosition(data.Finish.Position);
        _finishLine.AddParticleEffect(new ParticleEffect()
        {
            PfxEntityId = AeroEntityId,
            PfxAssetId = _pfxFinishLine,
            Position = data.Finish.Position,
            Rotation = data.Finish.Orientation,
            Unk9 = 1,
            StartTime = 1,
            Scale = 0.7f,
            HaveUnk4 = 0,
            HaveScopeBubbleInfo = 0,
        });

        _finishLine.Encounter = new EncounterComponent()
            {
                EncounterId = entityId,
                Instance = this,
                Events = EncounterComponent.Event.Proximity,
                ProximityDistance = 3,
            };
        Shard.EncounterMan.AddCheckingOfProximity(_finishLine, this);

        SoloParticipant.CharacterEntity.AddMapMarker(
            EntityId,
            new PersonalMapMarkerData()
            {
                EncounterId = AeroEntityId,
                EncounterMarkerId =
                    new EntityId()
                    {
                        Backing = AeroEntityId.Backing,
                        ControllerId = Controller.Generic,
                    },
                TitleId = data.Label,
                HasDuration = 0,
                Position = data.Finish.Position,
                MarkerType = _mapMarkerRace,
            });
    }

    public override HudTimerView View { get; }

    public void OnExitAttachment(BaseEntity targetEntity, INetworkPlayer player)
    {
        RemoveVehicle(_vehicle);

        OnFailure();
    }

    public void OnProximity(BaseEntity sourceEntity, INetworkPlayer player)
    {
        if (player != SoloParticipant)
        {
            return;
        }

        OnSuccess();
    }

    public void OnTimeOut()
    {
        var dialogs = new uint[] { 11015, 11587, 19278 };
        PlayDialog(dialogs[Rng.Next(dialogs.Length)]);

        DismountAndRemoveVehicle(_vehicle);

        OnFailure();
    }

    public void OnParticipantLeft(INetworkPlayer player)
    {
        if (player != SoloParticipant)
        {
            return;
        }

        RemoveVehicleOfLeftParticipant(_vehicle);

        OnFailure();
    }

    public override void OnSuccess()
    {
        RemoveEntities();
        DismountAndRemoveVehicle(_vehicle);

        uint exp;

        var time = Shard.CurrentTimeLong - _startTime;
        var crystite = (uint)Rng.Next(70, 90);

        RewardWithResource(_crystite, crystite);

        List<RewardInfoData> rewards =
        [
            new RewardInfoData()
            {
                Unk = 0,
                Boosted = 0,
                SdbId = _crystite,
                Quantity = (ushort)crystite,
                Quality = 0,
                Module1 = 0,
                Module2 = 0,
            },
        ];

        // The doubloon is only earned by beating the bonus time, so it's only listed then.
        if (time < _bonusTimeMs)
        {
            exp = 5000;
            PlayDialog(11014);
            RewardWithResource(_mustangDoubloon, 1);
            rewards.Add(new RewardInfoData()
            {
                Boosted = 0,
                SdbId = _mustangDoubloon,
                Quantity = 1,
                Quality = 0,
                Unk = 0,
                Module1 = 0,
                Module2 = 0,
            });
        }
        else
        {
            exp = 3500;
            PlayDialog(11586);
        }

        var msg = new DisplayRewards()
                {
                    ResourceTargetId = new EntityId() { Backing = 0 },
                    Experience = exp,
                    Reputations = [],
                    Rewards1 = [.. rewards],
                    Rewards2 = [],
                    Stats =
                            [
                                new StatInfo()
                                {
                                    NameId = RewardStatNames.FinalTime, Type = StatInfo.StatType.Time, Value = time / 1000f, StringValue = string.Empty,
                                }
                            ],
                    EventId = 0,
                    IndexId = 1,
                    DisplayQuality = 0,
                    ScreenType = 0,
                    ResourceTargetType = 0,
                    TitleTextId = _lgvRace,
                };

        SoloParticipant.NetChannels[ChannelType.ReliableGss].SendMessage(msg, SoloParticipant.CharacterEntity.EntityId);

        _ = GRPCService.SendCommandAsync(new Command()
            {
                SaveLgvRaceFinish = new SaveLgvRaceFinish()
                    {
                        CharacterGuid = SoloParticipant.CharacterId + 0xFE,
                        LeaderboardId = _leaderboardId,
                        TimeMs = time,
                    }
            });

        base.OnSuccess();
    }

    public override void OnFailure()
    {
        RemoveEntities();

        base.OnFailure();
    }

    private void RemoveEntities()
    {
        // Taking the player off the vehicle here must not count as leaving the race.
        _vehicle.Encounter.StopHandling(EncounterComponent.Event.ExitAttachment);
        Shard.EntityMan.Remove(_finishLine);
        SoloParticipant.CharacterEntity.RemoveEncounterMapMarkers(EntityId);
    }
}