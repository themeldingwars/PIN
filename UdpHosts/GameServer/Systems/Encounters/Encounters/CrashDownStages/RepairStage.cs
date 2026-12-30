using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using AeroMessages.GSS.Character.Event;
using GameServer.Entities.Carryable;
using GameServer.Protocol;
using Shared.Content.Zones.Encounters;

namespace GameServer.Systems.Encounters.Encounters.CrashDownStages;

/// <summary>
///     The squad brings Oilspill the harvester parts before the Darkslip arrives. A part group lies out at a time,
///     its Chosen come a moment later.
/// </summary>
public sealed class RepairStage : CrashDownStage
{
    private const uint DeliveredPartType = 1593;    // _Harvester Part, lying next to Oilspill once delivered
    private const uint PfxDropZone = 246507;
    private const uint TextDarkslip = 748405;       // Darkslip Arrival Time
    private const uint TextFetchPart = 748407;      // Pick up Part from Harvester
    private const uint TextTakePart = 748408;       // Take Part to Oilspill's Location
    private const uint NotifyCheckpoint = 218663;   // Respawn: Checkpoint
    private const uint PartSinCard = 334;           // OBJECTIVE_CARD titled Harvester Part, on every part until picked up in the 1.6 replay
    private const uint LineFirstPart = 20216;       // Oilspill: exactly what I needed
    private const uint LineAnotherPart = 20213;     // Oilspill: keep it up, I need another one
    private const uint LineStripped = 20797;        // Oilspill: we've stripped that harvester
    private const uint LineLastPart = 20217;        // Oilspill: we just need one last part
    private const uint LineRepaired = 38378;        // Oilspill: let's get this ship running. Aero: what the hell is that?
    private const long SoundRepaired = -1100731831;
    private const long SoundRepairedSecond = -4248210615;

    // dbtutorials::TutorialChain, Carryable Items. A 1.6 video shows its card before the first part is picked up.
    // Nothing in the captures sends one, the message only matches the client's unpacking, the value is a guess.
    private const uint TutorialCarryable = 160;
    // In the solo 1.6 replay the first Chosen of a group came 8.4 s after its parts, the ones between at 11.4 s, the
    // last at 21.7 s
    private const ulong FirstChosenMs = 8_400;
    private const ulong MiddleChosenMs = 11_400;
    private const ulong LastChosenMs = 21_700;

    private readonly List<(CarryableEntity Part, NamedPose Spot)> _parts = [];

    private int _group;
    private int _delivered;
    private bool _carrying;

    public RepairStage()
        : base("repair")
    {
    }

    public override void Enter()
    {
        var mission = CrashDown;
        mission.DarkslipAt = mission.Now + (mission.Settings.DarkslipSeconds * 1000UL);
        _parts.Clear();
        _group = -1;
        _delivered = 0;
        _carrying = false;
        mission.Notify(NotifyCheckpoint);
        foreach (var player in mission.Participants)
        {
            player.NetChannels[ChannelType.ReliableGss].SendMessage(new TutorialStateUpdateEvt { TutorialChainId = TutorialCarryable, EncounterId = mission.EntityId, Unk3 = 0 }, player.CharacterEntity.EntityId);
        }

        mission.DropZone ??= mission.SpawnEffect(PfxDropZone, new Vector3(-14.15f, -80.17297f, 88.09f), 1346, 34542, 51617, 26710);
        var darkslipAt = mission.DarkslipAt;
        mission.PhaseTwoTimer.Set(v => v.hudtimer_timerProp = CrashDown.CountDown(darkslipAt));
        mission.PhaseTwoUntil = ulong.MaxValue;
        mission.Arc.Set(v =>
        {
            v.obj_2_counterProp = 0;
            v.obj_2_goalProp = (short)mission.PartsNeeded;
            v.obj_2_appendProp = CrashDown.TextPartsCollected;
            v.obj_2_visibleProp = 1;
            v.activity_stringProp = TextDarkslip;
            v.activity_visibleProp = 1;
            v.obj_1_appendProp = TextFetchPart;
            v.obj_1_visibleProp = 1;
            v.obj_1_strikethruProp = 0;
            v.objective_timerProp = CrashDown.CountDown(darkslipAt);
            v.timer_visibleProp = 1;
        });
        NextPartGroup();
    }

    public override void Tick()
    {
        var mission = CrashDown;
        if (mission.Now >= mission.DarkslipAt)
        {
            mission.Fail();
            return;
        }

        // A part that vanished other than by delivery comes back at its spot
        foreach (var lost in _parts.Where(p => !mission.Shard.Entities.ContainsKey(p.Part.EntityId)).ToList())
        {
            _parts.Remove(lost);
            SpawnPart(lost.Spot);
        }

        var carrying = AnyoneCarries();
        if (carrying != _carrying)
        {
            _carrying = carrying;
            if (carrying)
            {
                mission.Arc.Set(v =>
                {
                    v.obj_3_counterProp = 0;
                    v.obj_3_goalProp = -1;
                    v.obj_3_appendProp = TextTakePart;
                    v.obj_3_visibleProp = 1;
                    v.obj_1_strikethruProp = 1;
                });
                mission.Later(3_000, () => HideLine(1), acrossStages: true);
            }
        }

        // Each tick, a second carrier or a dropped part changes the cards without changing whether anyone carries
        UpdatePartMarkers();
        Deliveries();
    }

    public override bool Skip()
    {
        foreach (var (part, _) in _parts)
        {
            Mission.Entities.Remove(part);
        }

        _parts.Clear();
        _delivered = CrashDown.PartsNeeded;
        Mission.GoTo<BossStage>();
        return true;
    }

    public override string Describe()
    {
        var left = CrashDown.DarkslipAt > Mission.Now ? (CrashDown.DarkslipAt - Mission.Now) / 1000 : 0;
        return $"parts {_delivered}/{CrashDown.PartsNeeded}, Darkslip in {left} s";
    }

    private void NextPartGroup()
    {
        _group++;
        if (_group >= CrashDown.PartGroups.Count)
        {
            return;
        }

        var mission = CrashDown;
        var group = CrashDown.PartGroups[_group];
        foreach (var spot in group.Parts)
        {
            SpawnPart(spot);
        }

        if (group.Ping is { } ping)
        {
            mission.Ping(ping);
        }

        for (var i = 0; i < group.Chosen.Count; i++)
        {
            var spot = group.Chosen[i];
            var after = i == 0 ? FirstChosenMs : i == group.Chosen.Count - 1 ? LastChosenMs : MiddleChosenMs;
            mission.Later(after, () => mission.SpawnChosen(spot));
        }
        UpdatePartMarkers();
    }

    private void SpawnPart(NamedPose spot)
    {
        if (Mission.Entities.Add("parts", Mission.Shard.EntityMan.SpawnCarryable(CrashDown.PartType, spot.Position)) is { } part)
        {
            _parts.Add((part, spot));
        }
    }

    private bool AnyoneCarries() => Mission.Characters.Any(c => Mission.Shard.Carryables.CarriedBy(c)?.Type == CrashDown.PartType);

    private void Deliveries()
    {
        var mission = CrashDown;
        foreach (var character in mission.Characters.ToList())
        {
            var carried = mission.Shard.Carryables.CarriedBy(character);
            if (carried?.Type != CrashDown.PartType || Vector3.Distance(character.Position, mission.OilspillPosition) > CrashDown.DeliverRadius)
            {
                continue;
            }

            mission.Shard.Carryables.Drop(character);
            _parts.RemoveAll(p => p.Part == carried);
            mission.Entities.Remove(carried);
            if (Content.DeliveredParts.Count > 0)
            {
                var spot = Content.DeliveredParts[_delivered % Content.DeliveredParts.Count];
                mission.SpawnDeployable("delivered", DeliveredPartType, spot.Position, spot.Orientation);
            }

            _delivered++;
            var groupDone = _parts.Count == 0;
            var count = (short)_delivered;
            var needed = mission.PartsNeeded;
            if (_delivered >= needed)
            {
                mission.Say(LineRepaired);
                mission.Sound(SoundRepaired);
                mission.Sound(SoundRepairedSecond, 400);
            }
            else if (_delivered == needed - 1)
            {
                mission.Say(LineLastPart);
            }
            else if (groupDone)
            {
                mission.Say(LineAnotherPart);
                mission.Say(LineStripped);
            }
            else
            {
                mission.Say(LineFirstPart);
            }

            mission.Arc.Set(v =>
            {
                v.obj_1_visibleProp = (ushort)(count >= needed ? 0 : 1);
                v.obj_2_counterProp = count;
                v.obj_3_strikethruProp = 1;
            });
            mission.Later(3_000, () => HideLine(3), acrossStages: true);

            if (_delivered >= needed)
            {
                mission.GoTo<BossStage>();
                return;
            }

            if (groupDone)
            {
                NextPartGroup();
            }

            _carrying = AnyoneCarries();
            UpdatePartMarkers();
        }
    }

    // The struck through line fades out even when the next stage comes first
    private void HideLine(int line) => CrashDown.Arc.Set(v =>
    {
        if (line == 1)
        {
            v.obj_1_visibleProp = 0;
            v.obj_1_strikethruProp = 0;
        }
        else
        {
            v.obj_3_visibleProp = 0;
            v.obj_3_strikethruProp = 0;
        }
    });

    private void UpdatePartMarkers()
    {
        foreach (var (part, _) in _parts)
        {
            var card = part.Carrier == null ? PartSinCard : 0u;
            if (part.CarryableObject_ObserverView.SinCardTypeProp != card)
            {
                part.CarryableObject_ObserverView.SinCardTypeProp = card;
            }
        }

        if (_carrying)
        {
            CrashDown.Markers.Set((CrashDown.MarkerOilspillShip, 0, CrashDown.OilspillPosition));
        }
        else
        {
            CrashDown.Markers.Clear();
        }
    }
}
