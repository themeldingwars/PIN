using System;
using System.Linq;
using System.Numerics;
using GameServer.Entities.Character;
using GameServer.Systems.Ai;
using Shared.Content.Zones.Encounters;

namespace GameServer.Systems.Encounters.Encounters.CrashDownStages;

/// <summary>
///     The squad holds off the creatures while the charge arms. The creatures come a few at a time from the wave gates
///     and go for the wreck.
/// </summary>
public sealed class DefendStage : CrashDownStage
{
    private const uint TextDefend = 748403;     // Defend Oilspill's Dropship
    private const uint WreckSinCard = 320;      // OBJECTIVE_CARD on the wreck while defended in the 1.6 replay
    private const uint LinePraise = 20219;      // Rivers: you tore those bugs up!
    private const uint LineWave = 20223;        // Aero: another wave moving in
    private const uint LineAlmost = 20196;      // Aero: almost there...
    private const ulong FirstWaveMs = 20_000;

    // He was gone 25 to 35 s after planting in the replay
    private const ulong SlingshotLeavesMs = 20_000;

    private int _wave;
    private bool _praised;
    private bool _almostSaid;
    private bool _lost;
    private ulong _nextWave;
    private NamedPose _gate;
    private ulong _gateUntil;

    public DefendStage()
        : base("defend")
    {
    }

    public override void Enter()
    {
        // From the plant the HUD shows the wreck's health and the countdown after a moment, after a lost wreck at once
        var mission = CrashDown;
        var healthBarMs = _lost ? 0UL : 8_000;
        var countdownMs = _lost ? 0UL : 12_000;
        _lost = false;
        _wave = 0;
        _praised = false;
        _almostSaid = false;
        _nextWave = mission.Now + FirstWaveMs;
        _gate = null;

        var detonation = mission.Now + (mission.Settings.DefendSeconds * 1000UL);
        mission.Later(healthBarMs, () => mission.Arc.Set(v =>
        {
            v.healthbar_1Prop = CrashDown.HealthBar(mission.Wreck);
            v.healthbar_1_visibleProp = 1;
        }));
        mission.Later(countdownMs, () =>
        {
            mission.Arc.Set(v =>
            {
                v.obj_2_visibleProp = 0;
                v.obj_2_strikethruProp = 0;
                v.activity_stringProp = TextDefend;
                v.activity_visibleProp = 1;
                v.objective_timerProp = CrashDown.CountDown(detonation);
                v.timer_visibleProp = 1;
            });
            mission.PhaseOneTimer.Set(v => v.hudtimer_timerProp = CrashDown.CountDown(detonation));
            mission.PhaseOneUntil = ulong.MaxValue;
            CrashDown.SetSinCard(mission.Wreck, WreckSinCard);
        });

        if (mission.Slingshot is { Leaving: false })
        {
            mission.Later(SlingshotLeavesMs, mission.FlyOut);
        }
    }

    public override void Tick()
    {
        var defendMs = CrashDown.Settings.DefendSeconds * 1000UL;
        Waves();
        if (DamageWreck())
        {
            return;
        }

        if (!_almostSaid && Mission.StageTime + 10_000 >= defendMs)
        {
            _almostSaid = true;
            Mission.Say(LineAlmost);
        }

        if (Mission.StageTime >= defendMs)
        {
            Mission.GoTo<MeetStage>();
        }
    }

    public override bool Skip()
    {
        Mission.GoTo<MeetStage>();
        return true;
    }

    public override string Describe()
    {
        var wreck = CrashDown.Wreck;
        return $"wave {_wave}, wreck {(wreck?.MaxHealth > 0 ? 100f * wreck.CurrentHealth / wreck.MaxHealth : 0f):0} %";
    }

    public void WaveNow()
    {
        _nextWave = Mission.Now;
    }

    private void Waves()
    {
        var mission = CrashDown;
        var settings = mission.Settings;
        var alive = mission.Entities.Count("bugs");
        if (!_praised && _wave > 1 && alive == 0)
        {
            // This server's trigger, the replay has the line once while the charge arms
            _praised = true;
            mission.Say(LinePraise);
        }

        if (mission.Now < _nextWave || Content.WaveGates.Count == 0 || mission.Monsters.Wave.Count == 0 || settings.WaveSeconds == 0)
        {
            return;
        }

        _nextWave = mission.Now + (settings.WaveSeconds * 1000UL);
        var maxAlive = (int)(settings.MaxAlive + (settings.ExtraAlivePerPlayer * (mission.Squad - 1)));
        var count = Math.Min((int)settings.WaveSize * mission.Squad, Math.Max(0, maxAlive - alive));

        // With the most creatures alive no wave comes, and none is pinged or counted
        if (count == 0)
        {
            return;
        }

        if (_wave > 0 && alive == 0)
        {
            mission.Say(LineWave);
        }

        _wave++;
        if (_gate == null || mission.Now >= _gateUntil)
        {
            _gate = Content.WaveGates[mission.Random.Next(Content.WaveGates.Count)];
            _gateUntil = mission.Now + (settings.GateSeconds * 1000UL);
            if (Content.WavePings.Count > 0)
            {
                mission.Ping(Content.WavePings.MinBy(p => Vector3.DistanceSquared(p, _gate.Position)));
            }
        }

        var gate = _gate;

        for (var i = 0; i < count; i++)
        {
            var monster = gate.Monster != 0 ? gate.Monster : mission.Monsters.Wave[mission.Random.Next(mission.Monsters.Wave.Count)];
            var radius = BodySize.ForMonster(monster).Radius;
            var goal = mission.ApproachPoint(gate.Position, radius);
            var start = mission.SpawnSpot(gate.Position, 0f, 4f, (float)(mission.Random.NextDouble() * Math.PI * 2), radius, goal);
            var npc = mission.SpawnEnemy("bugs", monster, start);
            if (npc == null)
            {
                continue;
            }

            // Not from the replays: each comes its own way, from one gate they would walk in a line
            var via = mission.ViaPoint(start, goal);
            mission.Shard.AI.MoveTo(npc, via ?? goal);
            mission.Shard.AI.Attack(npc, mission.PickTarget(), goal, via);
        }
    }

    // The creatures' own hits wear the wreck down. Not in the replays: at nothing the defence starts over from a
    // patched up hull.
    private bool DamageWreck()
    {
        var mission = CrashDown;
        foreach (var npc in mission.Entities.Get<CharacterEntity>("bugs").Where(npc => CombatTarget.Find(mission.Shard, npc.NpcMovement?.ObjectiveTargetId ?? 0) == null))
        {
            mission.Shard.AI.Attack(npc, mission.PickTarget());
        }

        // Without a wreck in the content there is nothing to lose
        if (mission.Wreck == null || CombatTarget.IsAlive(mission.Wreck))
        {
            return false;
        }

        mission.Entities.Remove("bugs");
        mission.Schedule.Clear();
        mission.RemoveWreck();
        mission.SpawnWreck();
        _lost = true;
        mission.GoTo(this);
        return true;
    }
}
