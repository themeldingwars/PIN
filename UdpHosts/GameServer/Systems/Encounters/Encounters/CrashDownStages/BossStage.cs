using System.Linq;
using System.Numerics;
using AeroMessages.GSS;
using AeroMessages.GSS.Character;
using GameServer.Entities.Character;
using GameServer.Systems.Ai;

namespace GameServer.Systems.Encounters.Encounters.CrashDownStages;

/// <summary>The ship runs again and the Ultra Culex comes out of the swamp, with a last Chosen squad.</summary>
public sealed class BossStage : CrashDownStage
{
    private const uint TextBoss = 748410;       // Defeat the Melded Ultra Culex
    private const uint BossSinCard = 602;
    private const uint BossCardText = 258159;
    private const long SoundBoss = -393129745;
    private const long SoundBossSecond = -87809504;
    private const ulong ChosenAfterMs = 11_000;
    private const ulong BossAfterMs = 15_000;

    // Applies the shield 12564. The 1.6 replay has the shield on the boss 0.1 s after it spawned, and this ability isn't
    // in any of its slots, so the server must have started it.
    private const uint ShieldAbility = 40298;

    private CharacterEntity _boss;

    public BossStage()
        : base("boss")
    {
    }

    public override void Enter()
    {
        var mission = CrashDown;
        _boss = null;
        mission.Markers.Clear();
        mission.Entities.Remove(mission.DropZone);
        mission.DropZone = null;
        mission.Later(2_000, () => mission.Arc.Set(v => v.obj_2_strikethruProp = 1));
        mission.Later(5_000, () => mission.Arc.Set(v =>
        {
            v.obj_2_visibleProp = 0;
            v.obj_2_strikethruProp = 0;
        }));
        var last = mission.PartGroups.LastOrDefault();
        var wave = last?.BossWave.Count > 0 ? last.BossWave : last?.Chosen ?? [];
        mission.Later(ChosenAfterMs, () =>
        {
            foreach (var spot in wave)
            {
                mission.SpawnChosen(spot);
            }
        });
        mission.Later(BossAfterMs, SpawnBoss);
    }

    public override void Tick()
    {
        if (Mission.Now >= CrashDown.DarkslipAt)
        {
            CrashDown.Fail();
        }
        else if (_boss != null && !CombatTarget.IsAlive(_boss))
        {
            _boss.Character_ObserverView.SinCardTypeProp = 0;
            Mission.GoTo<EscapeStage>();
        }
    }

    public override bool Skip()
    {
        Mission.GoTo<EscapeStage>();
        return true;
    }

    public override string Describe() => _boss == null ? "Ultra Culex not out yet" : $"Ultra Culex at {(_boss.MaxHealth.Value > 0 ? 100f * _boss.CurrentHealth / _boss.MaxHealth.Value : 0f):0} %";

    private void SpawnBoss()
    {
        var mission = CrashDown;
        var at = Content.Boss?.Position ?? mission.Ship?.Vehicle.Position ?? Vector3.Zero;
        var target = mission.Ship?.Vehicle.Position ?? at;
        _boss = mission.SpawnEnemy("boss", mission.Monsters.Boss, at);
        if (_boss == null)
        {
            // Nothing to fight, the escape starts right away
            mission.GoTo<EscapeStage>();
            return;
        }

        mission.Shard.Abilities.HandleActivateAbility(mission.Shard, _boss, ShieldAbility);
        CrashDownRewards.Objective(mission);
        mission.Shard.AI.MoveTo(_boss, mission.ApproachPoint(at, CrashDown.MoveRadius(mission.Monsters.Boss), target));
        mission.Sound(SoundBoss);
        mission.Sound(SoundBossSecond, 300);
        var boss = _boss;
        mission.Later(2_000, () =>
        {
            mission.Arc.Set(v =>
            {
                v.obj_1_appendProp = TextBoss;
                v.obj_1_visibleProp = 1;
                v.healthbar_1Prop = CrashDown.HealthBar(boss);
                v.healthbar_1_visibleProp = 1;
            });
            if (boss.IsAlive)
            {
                boss.Character_ObserverView.SinCardFields_5Prop = new SinCardFieldData { Type = SinCardFieldData.SincardFieldDataType.LocalizationId, LocalizationId = BossCardText };
                boss.Character_ObserverView.SinCardFields_8Prop = new SinCardFieldData { Type = SinCardFieldData.SincardFieldDataType.BoolToggle };
                boss.Character_ObserverView.SinCardTypeProp = BossSinCard;
            }
        });
    }
}
